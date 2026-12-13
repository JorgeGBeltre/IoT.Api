using System.Security.Cryptography;
using System.Text.RegularExpressions;
using IoT.Application.Common.Interfaces;
using IoT.Domain.Common;
using IoT.Domain.Entities;
using IoT.Domain.Repositories;
using MediatR;
using Microsoft.Extensions.Logging;

namespace IoT.Application.Auth.Commands;

public sealed record GoogleLoginCommand(
    string IdToken,
    Guid? TenantId = null,
    string? OrganizationName = null,
    string? IpAddress = null,
    string? UserAgent = null) : IRequest<Result<AuthTokenResult>>;

public sealed class GoogleLoginCommandHandler : IRequestHandler<GoogleLoginCommand, Result<AuthTokenResult>>
{
    private readonly IGoogleTokenValidator _googleTokenValidator;
    private readonly ITenantRepository _tenantRepository;
    private readonly ICustomerRepository _customerRepository;
    private readonly IUserRepository _userRepository;
    private readonly IPasswordHasher _passwordHasher;
    private readonly IJwtTokenGenerator _jwtTokenGenerator;
    private readonly IAuditLogRepository _auditLogRepository;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ILogger<GoogleLoginCommandHandler> _logger;
    private readonly ITenantContext? _tenantContext;
    private readonly IPermissionService? _permissionService;

    public GoogleLoginCommandHandler(
        IGoogleTokenValidator googleTokenValidator,
        ITenantRepository tenantRepository,
        ICustomerRepository customerRepository,
        IUserRepository userRepository,
        IPasswordHasher passwordHasher,
        IJwtTokenGenerator jwtTokenGenerator,
        IAuditLogRepository auditLogRepository,
        IUnitOfWork unitOfWork,
        ILogger<GoogleLoginCommandHandler> logger,
        ITenantContext? tenantContext = null,
        IPermissionService? permissionService = null)
    {
        _googleTokenValidator = googleTokenValidator;
        _tenantRepository = tenantRepository;
        _customerRepository = customerRepository;
        _userRepository = userRepository;
        _passwordHasher = passwordHasher;
        _jwtTokenGenerator = jwtTokenGenerator;
        _auditLogRepository = auditLogRepository;
        _unitOfWork = unitOfWork;
        _logger = logger;
        _tenantContext = tenantContext;
        _permissionService = permissionService;
    }

    public async Task<Result<AuthTokenResult>> Handle(GoogleLoginCommand request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.IdToken))
        {
            return Result<AuthTokenResult>.Failure(new Error(
                "Auth.InvalidGoogleToken",
                "El token de identidad de Google es obligatorio."));
        }

        var payload = await _googleTokenValidator.ValidateAsync(request.IdToken.Trim(), cancellationToken);
        if (payload is null ||
            string.IsNullOrWhiteSpace(payload.Subject) ||
            string.IsNullOrWhiteSpace(payload.Email))
        {
            return Result<AuthTokenResult>.Failure(new Error(
                "Auth.InvalidGoogleToken",
                "No se pudo verificar el token de Google o la audiencia configurada no coincide."));
        }

        string googleSubject = payload.Subject.Trim();
        string normalizedEmail = payload.Email.Trim().ToLowerInvariant();
        if (!Regex.IsMatch(normalizedEmail, @"^[^@\s]+@[^@\s]+\.[^@\s]+$"))
        {
            return Result<AuthTokenResult>.Failure(new Error(
                "Auth.InvalidGoogleToken",
                "El correo verificado devuelto por Google no tiene un formato válido."));
        }

        // Lookup pre-sesión multi-tenant bajo RLS (ADR-003 D6).
        if (_tenantContext is not null)
        {
            _tenantContext.IsSystemOperation = true;
        }

        bool explicitTenantRequested = request.TenantId.HasValue && request.TenantId.Value != Guid.Empty;
        User? user = null;

        if (explicitTenantRequested)
        {
            Guid targetTenantId = request.TenantId!.Value;
            user = await _userRepository.GetByGoogleSubjectIdAsync(targetTenantId, googleSubject, cancellationToken)
                ?? await _userRepository.GetByEmailAsync(targetTenantId, normalizedEmail, cancellationToken);

            if (user is null)
            {
                _logger.LogWarning(
                    "Google login rejected: no account for {Email} inside explicitly requested Tenant {TenantId}",
                    normalizedEmail,
                    targetTenantId);
                return Result<AuthTokenResult>.Failure(new Error(
                    "Auth.InvalidCredentials",
                    "No existe una cuenta asociada a este correo en la organización seleccionada."));
            }
        }
        else
        {
            var bySubject = await _userRepository.FindCandidatesByGoogleSubjectIdGlobalAsync(googleSubject, 10, cancellationToken)
                ?? Array.Empty<User>();
            if (bySubject.Count > 0)
            {
                if (bySubject.Select(u => u.TenantId).Distinct().Count() > 1)
                {
                    return Result<AuthTokenResult>.Failure(new Error(
                        "Auth.TenantRequired",
                        "Existen múltiples organizaciones asociadas a esta cuenta de Google. Especifique el identificador de organización (TenantId)."));
                }

                user = bySubject[0];
            }
            else
            {
                var allByEmail = await _userRepository.FindAllByEmailGlobalAsync(normalizedEmail, 10, cancellationToken)
                    ?? Array.Empty<User>();
                IReadOnlyList<User> emailMatches = allByEmail;
                if (emailMatches.Count == 0)
                {
                    var fallbackCandidates = await _userRepository.FindCandidatesByUsernameOrEmailGlobalAsync(normalizedEmail, 10, cancellationToken)
                        ?? Array.Empty<User>();
                    emailMatches = fallbackCandidates
                        .Where(c => string.Equals(c.Email, normalizedEmail, StringComparison.OrdinalIgnoreCase))
                        .ToList();
                }

                if (emailMatches.Count > 0)
                {
                    var activeEmailMatches = emailMatches.Where(c => c.IsActive).ToList();
                    if (activeEmailMatches.Select(c => c.TenantId).Distinct().Count() > 1)
                    {
                        return Result<AuthTokenResult>.Failure(new Error(
                            "Auth.TenantRequired",
                            "Existen múltiples organizaciones asociadas a este correo. Especifique el identificador de organización (TenantId)."));
                    }

                    user = activeEmailMatches.FirstOrDefault() ?? emailMatches[0];
                }
            }
        }

        if (user is not null)
        {
            return await SignInExistingUserAsync(user, googleSubject, request.IpAddress, request.UserAgent, cancellationToken);
        }

        return await ProvisionAndSignInNewGoogleAccountAsync(
            googleSubject,
            normalizedEmail,
            payload.Name,
            request.OrganizationName,
            request.IpAddress,
            request.UserAgent,
            cancellationToken);
    }

    private async Task<Result<AuthTokenResult>> SignInExistingUserAsync(
        User user,
        string googleSubject,
        string? ipAddress,
        string? userAgent,
        CancellationToken cancellationToken)
    {
        if (!user.IsActive)
        {
            _logger.LogWarning("Google login rejected for inactive user {UserId}", user.Id);
            return Result<AuthTokenResult>.Failure(new Error(
                "Auth.InvalidCredentials",
                "La cuenta asociada a este correo se encuentra inactiva."));
        }

        var tenant = await _tenantRepository.GetByIdAsync(user.TenantId, cancellationToken);
        if (tenant is { IsActive: false })
        {
            _logger.LogWarning("Google login rejected for user {Username} because Tenant {TenantId} is inactive", user.Username, user.TenantId);
            return Result<AuthTokenResult>.Failure(new Error(
                "Auth.TenantInactive",
                "La organización asociada a esta cuenta se encuentra desactivada."));
        }

        if (user.IsLockedOut)
        {
            _logger.LogWarning("Google login rejected for locked-out user {Username}", user.Username);
            return Result<AuthTokenResult>.Failure(new Error(
                "Auth.LockedOut",
                "La cuenta está bloqueada temporalmente por intentos fallidos. Intente más tarde."));
        }

        bool wasPreviouslyUnlinked = string.IsNullOrEmpty(user.GoogleSubjectId);
        var linkResult = user.LinkGoogleIdentity(googleSubject);
        if (linkResult.IsFailure)
        {
            _logger.LogWarning(
                "Google login subject mismatch for user {UserId} ({Email})",
                user.Id,
                user.Email);
            return Result<AuthTokenResult>.Failure(linkResult.Error);
        }

        // Si el usuario tenía una invitación con clave temporal pendiente y acaba de demostrar
        // propiedad criptográfica del correo vía Google OIDC, invalidamos la clave temporal en claro
        // rotándola a un secreto aleatorio de alta entropía para que MustChangePassword no bloquee la sesión.
        if (wasPreviouslyUnlinked && user.MustChangePassword)
        {
            string randomSecret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            user.UpdatePassword(_passwordHasher.Hash(randomSecret));
        }

        string? customerPath = null;
        if (user.CustomerId.HasValue && user.CustomerId.Value != Guid.Empty)
        {
            var customer = await _customerRepository.GetByIdAsync(user.CustomerId.Value, cancellationToken);
            if (customer is { IsActive: false })
            {
                _logger.LogWarning("Google login rejected for user {Username} because Customer {CustomerId} is inactive", user.Username, user.CustomerId.Value);
                return Result<AuthTokenResult>.Failure(new Error(
                    "Auth.CustomerInactive",
                    "El nodo cliente asociado a esta cuenta se encuentra desactivado."));
            }

            customerPath = customer?.Path;
        }

        user.RecordSuccessfulLogin();
        _userRepository.Update(user);
        await _auditLogRepository.AddAsync(new AuditLog(
            Guid.NewGuid(),
            user.TenantId,
            user.Id,
            user.Username,
            wasPreviouslyUnlinked ? "GoogleAccountLinked" : "GoogleLoginSuccess",
            wasPreviouslyUnlinked
                ? "Cuenta vinculada e inicio de sesión con Google exitoso."
                : "Inicio de sesión con Google exitoso.",
            ipAddress,
            userAgent), cancellationToken);

        await _unitOfWork.SaveChangesAsync(cancellationToken);

        var permissions = _permissionService != null
            ? await _permissionService.GetEffectivePermissionsAsync(user.TenantId, user.Id, user.RoleName, user.RoleId, cancellationToken)
            : StandardPermissions.GetDefaultPermissionsForRole(user.RoleName);

        var tokenResult = _jwtTokenGenerator.GenerateToken(user, user.TenantId, user.CustomerId, customerPath, permissions);
        _logger.LogInformation("User {Username} authenticated via Google for Tenant {TenantId}", user.Username, user.TenantId);
        return Result<AuthTokenResult>.Success(tokenResult);
    }

    private async Task<Result<AuthTokenResult>> ProvisionAndSignInNewGoogleAccountAsync(
        string googleSubject,
        string normalizedEmail,
        string? googleDisplayName,
        string? requestedOrganizationName,
        string? ipAddress,
        string? userAgent,
        CancellationToken cancellationToken)
    {
        string resolvedFullName = !string.IsNullOrWhiteSpace(googleDisplayName)
            ? googleDisplayName.Trim()
            : normalizedEmail.Split('@')[0];

        string orgName = !string.IsNullOrWhiteSpace(requestedOrganizationName)
            ? requestedOrganizationName.Trim()
            : $"Hogar de {resolvedFullName}";

        string slug = Regex.Replace(orgName.ToUpperInvariant(), @"[^A-Z0-9]+", "-").Trim('-');
        if (slug.Length > 10) slug = slug[..10].TrimEnd('-');
        if (string.IsNullOrEmpty(slug)) slug = "ESPACIO";

        string tenantCode = $"{slug}-{RandomNumberGenerator.GetHexString(6)}";
        if (await _tenantRepository.GetByCodeAsync(tenantCode, cancellationToken) is not null)
        {
            tenantCode = $"{slug}-{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}";
        }

        var tenantResult = Tenant.Create(orgName, tenantCode);
        if (tenantResult.IsFailure)
        {
            return Result<AuthTokenResult>.Failure(tenantResult.Error);
        }

        var tenant = tenantResult.Value;
        var rootCustomerResult = Customer.Create(tenant.Id, orgName, parent: null, code: "ROOT");
        if (rootCustomerResult.IsFailure)
        {
            return Result<AuthTokenResult>.Failure(rootCustomerResult.Error);
        }

        var rootCustomer = rootCustomerResult.Value;
        string randomPasswordSecret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        string passwordHash = _passwordHasher.Hash(randomPasswordSecret);

        var userResult = User.Create(
            tenant.Id,
            normalizedEmail,
            normalizedEmail,
            passwordHash,
            resolvedFullName,
            roleName: "Admin",
            mustChangePassword: false);

        if (userResult.IsFailure)
        {
            return Result<AuthTokenResult>.Failure(userResult.Error);
        }

        var user = userResult.Value;
        user.AssignToCustomer(rootCustomer.Id);
        var linkRes = user.LinkGoogleIdentity(googleSubject);
        if (linkRes.IsFailure)
        {
            return Result<AuthTokenResult>.Failure(linkRes.Error);
        }

        await _tenantRepository.AddAsync(tenant, cancellationToken);
        await _customerRepository.AddAsync(rootCustomer, cancellationToken);
        await _userRepository.AddAsync(user, cancellationToken);
        await _auditLogRepository.AddAsync(new AuditLog(
            Guid.NewGuid(),
            tenant.Id,
            user.Id,
            user.Username,
            "GoogleAccountRegistered",
            $"Registro automático con Google y espacio '{orgName}'.",
            ipAddress,
            userAgent), cancellationToken);

        await _unitOfWork.SaveChangesAsync(cancellationToken);

        var permissions = _permissionService != null
            ? await _permissionService.GetEffectivePermissionsAsync(tenant.Id, user.Id, user.RoleName, user.RoleId, cancellationToken)
            : StandardPermissions.GetDefaultPermissionsForRole(user.RoleName);

        var tokenResult = _jwtTokenGenerator.GenerateToken(user, tenant.Id, rootCustomer.Id, rootCustomer.Path, permissions);
        _logger.LogInformation("Registered new Google account {UserId} under isolated Tenant {TenantId}", user.Id, tenant.Id);
        return Result<AuthTokenResult>.Success(tokenResult);
    }
}
