using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IoT.Application.Common.Interfaces;
using IoT.Domain.Common;
using IoT.Domain.Entities;
using IoT.Domain.Repositories;
using IoT.Infrastructure.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;

namespace IoT.Infrastructure.Services;

public sealed class SmartHomeOAuthService : ISmartHomeOAuthService
{
    public const string SmartHomeAudience = "IoT-SmartHome";
    public const string SmartHomeTokenUse = "smarthome_access";
    private const int AccessTokenLifetimeSeconds = 3600;

    private readonly ISmartHomeRepository _smartHomeRepository;
    private readonly IUserRepository _userRepository;
    private readonly ITenantRepository _tenantRepository;
    private readonly ICustomerRepository _customerRepository;
    private readonly IPermissionService? _permissionService;
    private readonly IAuditLogRepository _auditLogRepository;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ITenantContext? _tenantContext;
    private readonly IConfiguration _configuration;
    private readonly IHttpClientFactory? _httpClientFactory;
    private readonly ILogger<SmartHomeOAuthService> _logger;

    public SmartHomeOAuthService(
        ISmartHomeRepository smartHomeRepository,
        IUserRepository userRepository,
        ITenantRepository tenantRepository,
        ICustomerRepository customerRepository,
        IAuditLogRepository auditLogRepository,
        IUnitOfWork unitOfWork,
        IConfiguration configuration,
        ILogger<SmartHomeOAuthService> logger,
        ITenantContext? tenantContext = null,
        IPermissionService? permissionService = null,
        IHttpClientFactory? httpClientFactory = null)
    {
        _smartHomeRepository = smartHomeRepository;
        _userRepository = userRepository;
        _tenantRepository = tenantRepository;
        _customerRepository = customerRepository;
        _auditLogRepository = auditLogRepository;
        _unitOfWork = unitOfWork;
        _configuration = configuration;
        _logger = logger;
        _tenantContext = tenantContext;
        _permissionService = permissionService;
        _httpClientFactory = httpClientFactory;
    }

    private sealed record ConfiguredSmartHomeClient(
        string ClientId,
        string ClientSecret,
        SmartHomeProvider Provider,
        string DisplayName,
        IReadOnlySet<string> AllowedRedirectUris);

    public Result<SmartHomeValidatedClient> ValidateAuthorizeRequest(
        string? clientId,
        string? redirectUri,
        string? responseType,
        string? state,
        string? codeChallenge = null,
        string? codeChallengeMethod = null)
    {
        if (!string.Equals(responseType?.Trim(), "code", StringComparison.Ordinal))
        {
            return Result<SmartHomeValidatedClient>.Failure(new Error(
                "unsupported_response_type",
                "Solo se admite response_type=code (OAuth 2.0 Authorization Code)."));
        }

        if (string.IsNullOrWhiteSpace(state) || state.Trim().Length > 512)
        {
            return Result<SmartHomeValidatedClient>.Failure(new Error(
                "invalid_request",
                "El parámetro 'state' es obligatorio para prevenir CSRF en Account Linking."));
        }

        if (!string.IsNullOrWhiteSpace(codeChallengeMethod) &&
            !string.Equals(codeChallengeMethod.Trim(), "S256", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(codeChallengeMethod.Trim(), "plain", StringComparison.OrdinalIgnoreCase))
        {
            return Result<SmartHomeValidatedClient>.Failure(new Error(
                "invalid_request",
                "Método PKCE code_challenge_method no soportado."));
        }

        var client = ResolveClientById(clientId);
        if (client is null)
        {
            return Result<SmartHomeValidatedClient>.Failure(new Error(
                "unauthorized_client",
                "El client_id de integración domótica no está registrado o habilitado."));
        }

        string cleanRedirect = (redirectUri ?? string.Empty).Trim();
        if (!Uri.TryCreate(cleanRedirect, UriKind.Absolute, out var parsedUri) ||
            !string.Equals(parsedUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrEmpty(parsedUri.Fragment) ||
            !client.AllowedRedirectUris.Contains(cleanRedirect))
        {
            return Result<SmartHomeValidatedClient>.Failure(new Error(
                "invalid_redirect_uri",
                "La URL de redirección (redirect_uri) no está autorizada para este proveedor."));
        }

        return Result<SmartHomeValidatedClient>.Success(new SmartHomeValidatedClient(
            client.ClientId,
            client.Provider,
            client.DisplayName,
            cleanRedirect));
    }

    public async Task<Result<string>> ApproveAuthorizationAsync(
        Guid tenantId,
        Guid userId,
        Guid? customerId,
        string clientId,
        string redirectUri,
        string? scope,
        string? state,
        string? codeChallenge,
        string? codeChallengeMethod,
        CancellationToken cancellationToken = default)
    {
        var validClientRes = ValidateAuthorizeRequest(clientId, redirectUri, "code", state, codeChallenge, codeChallengeMethod);
        if (validClientRes.IsFailure)
        {
            return Result<string>.Failure(validClientRes.Error);
        }

        var validatedClient = validClientRes.Value;
        using var _ = TenantContextExtensions.BeginSystemOperationIfPresent(_tenantContext);

        var user = await _userRepository.GetByIdSystemAsync(tenantId, userId, cancellationToken);
        if (user is null || !user.IsActive || user.IsLockedOut)
        {
            return Result<string>.Failure(new Error("access_denied", "La sesión del usuario no es válida o está inactiva."));
        }

        if (!await UserHasDeviceCommandPermissionAsync(user, cancellationToken))
        {
            return Result<string>.Failure(new Error(
                "access_denied",
                "Tu perfil no cuenta con permisos de control de dispositivos (devices.command) para vincular asistentes de voz."));
        }

        Guid resolvedCustomerId = customerId ?? user.CustomerId ?? Guid.Empty;
        if (resolvedCustomerId == Guid.Empty)
        {
            return Result<string>.Failure(new Error("access_denied", "La cuenta no tiene un nodo raíz asignado."));
        }

        var existingLink = await _smartHomeRepository.GetLinkByUserAndProviderAsync(
            tenantId,
            userId,
            validatedClient.Provider,
            cancellationToken);

        SmartHomeAccountLink link;
        if (existingLink is null)
        {
            var created = SmartHomeAccountLink.Create(tenantId, userId, resolvedCustomerId, validatedClient.Provider);
            if (created.IsFailure)
            {
                return Result<string>.Failure(created.Error);
            }

            link = created.Value;
            await _smartHomeRepository.AddLinkAsync(link, cancellationToken);
        }
        else
        {
            link = existingLink;
            link.Reactivate(resolvedCustomerId);
            _smartHomeRepository.UpdateLink(link);
        }

        var (codeEntity, rawCode) = SmartHomeOAuthAuthorizationCode.Generate(
            tenantId,
            userId,
            link.Id,
            validatedClient.ClientId,
            validatedClient.RedirectUri,
            scope,
            codeChallenge,
            codeChallengeMethod);

        await _smartHomeRepository.AddAuthorizationCodeAsync(codeEntity, cancellationToken);
        await _auditLogRepository.AddAsync(new AuditLog(
            Guid.NewGuid(),
            tenantId,
            userId,
            user.Username,
            "SmartHomeAccountLinked",
            $"Autorización OAuth 2.0 aprobada para {validatedClient.ProviderDisplayName}.",
            ipAddress: null,
            userAgent: null), cancellationToken);

        await _unitOfWork.SaveChangesAsync(cancellationToken);

        string separator = validatedClient.RedirectUri.Contains('?', StringComparison.Ordinal) ? "&" : "?";
        string callbackUrl =
            $"{validatedClient.RedirectUri}{separator}code={Uri.EscapeDataString(rawCode)}&state={Uri.EscapeDataString(state!.Trim())}";
        return Result<string>.Success(callbackUrl);
    }

    public async Task<Result<SmartHomeOAuthTokenResponse>> ExchangeTokenAsync(
        SmartHomeTokenExchangeRequest request,
        CancellationToken cancellationToken = default)
    {
        var client = AuthenticateClient(request.ClientId, request.ClientSecret);
        if (client is null)
        {
            return Result<SmartHomeOAuthTokenResponse>.Failure(new Error(
                "invalid_client",
                "Credenciales de cliente OAuth inválidas."));
        }

        using var _ = TenantContextExtensions.BeginSystemOperationIfPresent(_tenantContext);

        if (string.Equals(request.GrantType?.Trim(), "authorization_code", StringComparison.Ordinal))
        {
            return await ExchangeAuthorizationCodeAsync(client, request, cancellationToken);
        }

        if (string.Equals(request.GrantType?.Trim(), "refresh_token", StringComparison.Ordinal))
        {
            return await ExchangeRefreshTokenAsync(client, request, cancellationToken);
        }

        return Result<SmartHomeOAuthTokenResponse>.Failure(new Error(
            "unsupported_grant_type",
            "Solo se admiten authorization_code y refresh_token."));
    }

    private async Task<Result<SmartHomeOAuthTokenResponse>> ExchangeAuthorizationCodeAsync(
        ConfiguredSmartHomeClient client,
        SmartHomeTokenExchangeRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Code) || string.IsNullOrWhiteSpace(request.RedirectUri))
        {
            return Result<SmartHomeOAuthTokenResponse>.Failure(new Error(
                "invalid_request",
                "code y redirect_uri son obligatorios."));
        }

        string codeHash = SmartHomeOAuthAuthorizationCode.ComputeSha256Hex(request.Code.Trim());
        var storedCode = await _smartHomeRepository.GetAuthorizationCodeByHashSystemAsync(codeHash, cancellationToken);
        if (storedCode is null)
        {
            return Result<SmartHomeOAuthTokenResponse>.Failure(new Error("invalid_grant", "Código de autorización inválido."));
        }

        if (storedCode.IsConsumed)
        {
            // Reuso de authorization_code (RFC 6749 §10.5): revocar tokens emitidos para el vínculo
            await _smartHomeRepository.RevokeTokensForLinkSystemAsync(storedCode.TenantId, storedCode.AccountLinkId, cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
            return Result<SmartHomeOAuthTokenResponse>.Failure(new Error("invalid_grant", "El código de autorización ya fue utilizado."));
        }

        if (!storedCode.TryConsume(request.Code, client.ClientId, request.RedirectUri, request.CodeVerifier))
        {
            return Result<SmartHomeOAuthTokenResponse>.Failure(new Error(
                "invalid_grant",
                "El código de autorización expiró o no coincide con redirect_uri/PKCE."));
        }

        _smartHomeRepository.UpdateAuthorizationCode(storedCode);

        var link = await _smartHomeRepository.GetLinkByIdSystemAsync(storedCode.AccountLinkId, cancellationToken);
        var validation = await ValidateLinkUserAndOrgAsync(link, expectedStamp: null, cancellationToken);
        if (validation.IsFailure)
        {
            await _unitOfWork.SaveChangesAsync(cancellationToken);
            return Result<SmartHomeOAuthTokenResponse>.Failure(validation.Error);
        }

        var (user, customerPath) = validation.Value;
        link!.TouchActivity();
        _smartHomeRepository.UpdateLink(link);

        var (refreshEntity, rawRefresh) = SmartHomeRefreshToken.Generate(
            link.TenantId,
            link.UserId,
            link.Id,
            client.ClientId,
            user.SecurityStamp);

        await _smartHomeRepository.AddRefreshTokenAsync(refreshEntity, cancellationToken);
        await _unitOfWork.SaveChangesAsync(cancellationToken);

        string accessToken = IssueSmartHomeJwt(user, link, customerPath);
        return Result<SmartHomeOAuthTokenResponse>.Success(new SmartHomeOAuthTokenResponse(
            AccessToken: accessToken,
            TokenType: "Bearer",
            ExpiresInSeconds: AccessTokenLifetimeSeconds,
            RefreshToken: rawRefresh));
    }

    private async Task<Result<SmartHomeOAuthTokenResponse>> ExchangeRefreshTokenAsync(
        ConfiguredSmartHomeClient client,
        SmartHomeTokenExchangeRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.RefreshToken))
        {
            return Result<SmartHomeOAuthTokenResponse>.Failure(new Error("invalid_request", "refresh_token es obligatorio."));
        }

        string tokenHash = SmartHomeOAuthAuthorizationCode.ComputeSha256Hex(request.RefreshToken.Trim());
        var storedToken = await _smartHomeRepository.GetRefreshTokenByHashSystemAsync(tokenHash, cancellationToken);
        if (storedToken is null || !string.Equals(storedToken.ClientId, client.ClientId, StringComparison.Ordinal))
        {
            return Result<SmartHomeOAuthTokenResponse>.Failure(new Error("invalid_grant", "Refresh token inválido."));
        }

        var link = await _smartHomeRepository.GetLinkByIdSystemAsync(storedToken.AccountLinkId, cancellationToken);

        // Detección de reuso de refresh token rotado (RFC 6819): revocar toda la familia del vínculo
        if (storedToken.ConsumedAtUtc.HasValue || storedToken.RevokedAtUtc.HasValue)
        {
            _logger.LogWarning(
                "Security Alert: Replay of consumed/revoked SmartHome refresh token for AccountLink {LinkId}. Revoking link family.",
                storedToken.AccountLinkId);
            await _smartHomeRepository.RevokeTokensForLinkSystemAsync(storedToken.TenantId, storedToken.AccountLinkId, cancellationToken);
            link?.Revoke();
            if (link is not null) _smartHomeRepository.UpdateLink(link);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
            return Result<SmartHomeOAuthTokenResponse>.Failure(new Error("invalid_grant", "La sesión domótica fue revocada."));
        }

        if (!storedToken.IsActive || !storedToken.MatchesHash(request.RefreshToken))
        {
            return Result<SmartHomeOAuthTokenResponse>.Failure(new Error("invalid_grant", "El refresh token ha expirado."));
        }

        var validation = await ValidateLinkUserAndOrgAsync(link, storedToken.SecurityStampSnapshot, cancellationToken);
        if (validation.IsFailure)
        {
            storedToken.Revoke();
            _smartHomeRepository.UpdateRefreshToken(storedToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
            return Result<SmartHomeOAuthTokenResponse>.Failure(validation.Error);
        }

        var (user, customerPath) = validation.Value;
        storedToken.MarkConsumedForRotation();
        _smartHomeRepository.UpdateRefreshToken(storedToken);

        link!.TouchActivity();
        _smartHomeRepository.UpdateLink(link);

        var (nextRefreshEntity, nextRawRefresh) = SmartHomeRefreshToken.Generate(
            link.TenantId,
            link.UserId,
            link.Id,
            client.ClientId,
            user.SecurityStamp);

        await _smartHomeRepository.AddRefreshTokenAsync(nextRefreshEntity, cancellationToken);
        await _unitOfWork.SaveChangesAsync(cancellationToken);

        string accessToken = IssueSmartHomeJwt(user, link, customerPath);
        return Result<SmartHomeOAuthTokenResponse>.Success(new SmartHomeOAuthTokenResponse(
            AccessToken: accessToken,
            TokenType: "Bearer",
            ExpiresInSeconds: AccessTokenLifetimeSeconds,
            RefreshToken: nextRawRefresh));
    }

    public async Task<SmartHomeAuthenticatedPrincipal?> ValidateSmartHomeAccessTokenAsync(
        string? accessToken,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(accessToken))
        {
            return null;
        }

        string secret = ResolveSigningSecret();
        if (secret.Length < 32)
        {
            return null;
        }

        string issuer = _configuration["Jwt:Issuer"] ?? "IoT-SaaS-Platform";
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret));
        var parameters = new TokenValidationParameters
        {
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = key,
            ValidateIssuer = true,
            ValidIssuer = issuer,
            ValidateAudience = true,
            ValidAudience = SmartHomeAudience,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromSeconds(30)
        };

        ClaimsPrincipal principal;
        try
        {
            var handler = new JwtSecurityTokenHandler();
            principal = handler.ValidateToken(accessToken.Trim(), parameters, out var validated);
            if (validated is not JwtSecurityToken jwt ||
                !string.Equals(jwt.Header.Alg, SecurityAlgorithms.HmacSha256, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
        }
        catch
        {
            return null;
        }

        if (!string.Equals(principal.FindFirst("token_use")?.Value, SmartHomeTokenUse, StringComparison.Ordinal))
        {
            return null;
        }

        string? subRaw = principal.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? principal.FindFirst(JwtRegisteredClaimNames.Sub)?.Value;
        string? tenantRaw = principal.FindFirst("tenant_id")?.Value;
        string? linkRaw = principal.FindFirst("sh_link_id")?.Value;
        string? sstClaim = principal.FindFirst("sst")?.Value;

        if (!Guid.TryParse(subRaw, out var userId) ||
            !Guid.TryParse(tenantRaw, out var tenantId) ||
            !Guid.TryParse(linkRaw, out var linkId) ||
            string.IsNullOrWhiteSpace(sstClaim))
        {
            return null;
        }

        using var _ = TenantContextExtensions.BeginSystemOperationIfPresent(_tenantContext);

        var link = await _smartHomeRepository.GetLinkByIdSystemAsync(linkId, cancellationToken);
        if (link is null || !link.IsActive || link.TenantId != tenantId || link.UserId != userId)
        {
            return null;
        }

        var validation = await ValidateLinkUserAndOrgAsync(link, sstClaim, cancellationToken);
        if (validation.IsFailure)
        {
            return null;
        }

        var (user, customerPath) = validation.Value;
        return new SmartHomeAuthenticatedPrincipal(
            TenantId: tenantId,
            UserId: userId,
            CustomerId: link.CustomerId,
            CustomerPath: customerPath,
            AccountLinkId: link.Id,
            Provider: link.Provider,
            ExternalAgentUserId: link.ExternalAgentUserId,
            Username: user.Username);
    }

    public async Task<Result> StoreAlexaProactiveGrantAsync(
        Guid accountLinkId,
        string grantCode,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(grantCode))
        {
            return Result.Failure(new Error("Alexa.InvalidGrant", "El código AcceptGrant de Alexa es obligatorio."));
        }

        using var _ = TenantContextExtensions.BeginSystemOperationIfPresent(_tenantContext);
        var link = await _smartHomeRepository.GetLinkByIdSystemAsync(accountLinkId, cancellationToken);
        if (link is null || !link.IsActive)
        {
            return Result.Failure(new Error("Alexa.LinkNotFound", "La vinculación de cuenta no está activa."));
        }

        string? lwaClientId = _configuration["SmartHome:Alexa:EventClientId"];
        string? lwaClientSecret = _configuration["SmartHome:Alexa:EventClientSecret"];
        string gatewayEndpoint = _configuration["SmartHome:Alexa:EventGatewayUrl"] ?? "https://api.amazonalexa.com/v3/events";

        if (!string.IsNullOrWhiteSpace(lwaClientId) &&
            !string.IsNullOrWhiteSpace(lwaClientSecret) &&
            _httpClientFactory is not null)
        {
            try
            {
                var http = _httpClientFactory.CreateClient("SmartHomeCloudClient");
                using var form = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "authorization_code",
                    ["code"] = grantCode.Trim(),
                    ["client_id"] = lwaClientId.Trim(),
                    ["client_secret"] = lwaClientSecret.Trim()
                });
                using var res = await http.PostAsync("https://api.amazon.com/auth/o2/token", form, cancellationToken);
                if (res.IsSuccessStatusCode)
                {
                    var tokenDoc = await res.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: cancellationToken);
                    string? accessTok = tokenDoc.TryGetProperty("access_token", out var at) ? at.GetString() : null;
                    string? refreshTok = tokenDoc.TryGetProperty("refresh_token", out var rt) ? rt.GetString() : null;
                    int expiresIn = tokenDoc.TryGetProperty("expires_in", out var ei) && ei.TryGetInt32(out int sec) ? sec : 3600;

                    if (!string.IsNullOrWhiteSpace(accessTok))
                    {
                        string master = ResolveSigningSecret();
                        link.StoreProactiveEventGrant(
                            SmartHomeTokenProtector.Protect(accessTok, master, link.Id),
                            !string.IsNullOrWhiteSpace(refreshTok) ? SmartHomeTokenProtector.Protect(refreshTok, master, link.Id) : null,
                            DateTime.UtcNow.AddSeconds(Math.Max(60, expiresIn - 60)),
                            gatewayEndpoint);
                        _smartHomeRepository.UpdateLink(link);
                        await _unitOfWork.SaveChangesAsync(cancellationToken);
                        return Result.Success();
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not exchange Alexa AcceptGrant code with LWA; continuing without proactive events.");
            }
        }

        link.TouchActivity();
        _smartHomeRepository.UpdateLink(link);
        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }

    public async Task<Result> StoreSmartThingsCallbackGrantAsync(
        Guid accountLinkId,
        string? callbackTokenUrl,
        string? stateCallbackUrl,
        string? grantCode,
        string? clientId,
        CancellationToken cancellationToken = default)
    {
        using var _ = TenantContextExtensions.BeginSystemOperationIfPresent(_tenantContext);
        var link = await _smartHomeRepository.GetLinkByIdSystemAsync(accountLinkId, cancellationToken);
        if (link is null || !link.IsActive)
        {
            return Result.Failure(new Error("SmartThings.LinkNotFound", "La vinculación de cuenta no está activa."));
        }

        if (!string.IsNullOrWhiteSpace(stateCallbackUrl) &&
            Uri.TryCreate(stateCallbackUrl, UriKind.Absolute, out var cbUri) &&
            string.Equals(cbUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
            cbUri.Host.EndsWith(".smartthings.com", StringComparison.OrdinalIgnoreCase))
        {
            string master = ResolveSigningSecret();
            string? protectedGrant = !string.IsNullOrWhiteSpace(grantCode)
                ? SmartHomeTokenProtector.Protect(grantCode.Trim(), master, link.Id)
                : null;
            link.StoreProactiveEventGrant(protectedGrant, null, null, stateCallbackUrl.Trim());
            _smartHomeRepository.UpdateLink(link);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }

        return Result.Success();
    }

    public async Task<Result> DisconnectProviderAsync(
        Guid tenantId,
        Guid userId,
        SmartHomeProvider provider,
        CancellationToken cancellationToken = default)
    {
        using var _ = TenantContextExtensions.BeginSystemOperationIfPresent(_tenantContext);
        var link = await _smartHomeRepository.GetLinkByUserAndProviderAsync(tenantId, userId, provider, cancellationToken);
        if (link is not null)
        {
            link.Revoke();
            _smartHomeRepository.UpdateLink(link);
            await _smartHomeRepository.RevokeTokensForLinkSystemAsync(tenantId, link.Id, cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }

        return Result.Success();
    }

    public async Task<IReadOnlyList<SmartHomeAccountLinkDto>> ListAccountLinksAsync(
        Guid tenantId,
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        var links = await _smartHomeRepository.ListLinksByUserAsync(tenantId, userId, cancellationToken);
        return links.Select(l => new SmartHomeAccountLinkDto(
            Id: l.Id,
            Provider: l.Provider.ToString(),
            ProviderDisplayName: FormatProviderDisplayName(l.Provider),
            ExternalAgentUserId: l.ExternalAgentUserId,
            IsActive: l.IsActive,
            ProactiveReportingActive: l.ReportStateEnabled,
            LinkedAtUtc: l.LinkedAtUtc,
            LastUsedAtUtc: l.LastUsedAtUtc)).ToList();
    }

    public async Task<Result> RevokeAccountLinkAsync(
        Guid tenantId,
        Guid userId,
        Guid linkId,
        bool isTenantAdmin,
        CancellationToken cancellationToken = default)
    {
        var link = await _smartHomeRepository.GetLinkByIdAsync(tenantId, linkId, cancellationToken);
        if (link is null || link.TenantId != tenantId || (!isTenantAdmin && link.UserId != userId))
        {
            return Result.Failure(new Error("SmartHome.LinkNotFound", "No se encontró la vinculación solicitada."));
        }

        using var _ = TenantContextExtensions.BeginSystemOperationIfPresent(_tenantContext);
        link.Revoke();
        _smartHomeRepository.UpdateLink(link);
        await _smartHomeRepository.RevokeTokensForLinkSystemAsync(tenantId, link.Id, cancellationToken);
        await _auditLogRepository.AddAsync(new AuditLog(
            Guid.NewGuid(),
            tenantId,
            userId,
            userId.ToString("N"),
            "SmartHomeAccountUnlinked",
            $"Desvinculación manual de {FormatProviderDisplayName(link.Provider)}.",
            ipAddress: null,
            userAgent: null), cancellationToken);
        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }

    private async Task<Result<(User User, string? CustomerPath)>> ValidateLinkUserAndOrgAsync(
        SmartHomeAccountLink? link,
        string? expectedStamp,
        CancellationToken cancellationToken)
    {
        if (link is null || !link.IsActive)
        {
            return Result<(User, string?)>.Failure(new Error("invalid_grant", "La vinculación domótica fue revocada."));
        }

        var tenant = await _tenantRepository.GetByIdAsync(link.TenantId, cancellationToken);
        if (tenant is null || !tenant.IsActive)
        {
            return Result<(User, string?)>.Failure(new Error("invalid_grant", "La organización asociada está inactiva."));
        }

        var user = await _userRepository.GetByIdSystemAsync(link.TenantId, link.UserId, cancellationToken);
        if (user is null || !user.IsActive || user.IsLockedOut)
        {
            return Result<(User, string?)>.Failure(new Error("invalid_grant", "El usuario asociado está inactivo o bloqueado."));
        }

        if (!string.IsNullOrEmpty(expectedStamp) &&
            !FixedTimeEqualsUtf8(user.SecurityStamp, expectedStamp))
        {
            return Result<(User, string?)>.Failure(new Error("invalid_grant", "La sesión fue invalidada por rotación de seguridad."));
        }

        if (!await UserHasDeviceCommandPermissionAsync(user, cancellationToken))
        {
            return Result<(User, string?)>.Failure(new Error("invalid_grant", "El usuario ya no posee permisos de control de dispositivos."));
        }

        string? customerPath = null;
        Guid effectiveCustomerId = user.CustomerId ?? link.CustomerId;
        if (effectiveCustomerId != Guid.Empty)
        {
            var customer = await _customerRepository.GetByIdAsync(effectiveCustomerId, cancellationToken);
            if (customer is null || !customer.IsActive)
            {
                return Result<(User, string?)>.Failure(new Error("invalid_grant", "El nodo cliente asociado está inactivo."));
            }
            customerPath = customer.Path;
        }

        return Result<(User, string?)>.Success((user, customerPath));
    }

    private async Task<bool> UserHasDeviceCommandPermissionAsync(User user, CancellationToken cancellationToken)
    {
        var perms = _permissionService is not null
            ? await _permissionService.GetEffectivePermissionsAsync(user.TenantId, user.Id, user.RoleName, user.RoleId, cancellationToken)
            : StandardPermissions.GetDefaultPermissionsForRole(user.RoleName);

        return perms.Contains(StandardPermissions.DevicesCommand, StringComparer.OrdinalIgnoreCase) ||
               string.Equals(user.RoleName, "Admin", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(user.RoleName, "Operator", StringComparison.OrdinalIgnoreCase);
    }

    private string IssueSmartHomeJwt(User user, SmartHomeAccountLink link, string? customerPath)
    {
        string secret = ResolveSigningSecret();
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret));
        var credentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);

        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, user.Id.ToString()),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")),
            new("tenant_id", link.TenantId.ToString()),
            new("sst", user.SecurityStamp),
            new("token_use", SmartHomeTokenUse),
            new("sh_link_id", link.Id.ToString()),
            new("sh_provider", link.Provider.ToString())
        };

        Guid effectiveCustomerId = user.CustomerId ?? link.CustomerId;
        if (effectiveCustomerId != Guid.Empty && !string.IsNullOrWhiteSpace(customerPath))
        {
            claims.Add(new Claim("customer_id", effectiveCustomerId.ToString()));
            claims.Add(new Claim("customer_path", customerPath));
        }

        var descriptor = new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(claims),
            Expires = DateTime.UtcNow.AddSeconds(AccessTokenLifetimeSeconds),
            Issuer = _configuration["Jwt:Issuer"] ?? "IoT-SaaS-Platform",
            Audience = SmartHomeAudience,
            SigningCredentials = credentials
        };

        var handler = new JwtSecurityTokenHandler();
        return handler.WriteToken(handler.CreateToken(descriptor));
    }

    private ConfiguredSmartHomeClient? ResolveClientById(string? clientId)
    {
        if (string.IsNullOrWhiteSpace(clientId)) return null;
        string trimmed = clientId.Trim();
        return LoadConfiguredClients().FirstOrDefault(c => string.Equals(c.ClientId, trimmed, StringComparison.Ordinal));
    }

    private ConfiguredSmartHomeClient? AuthenticateClient(string? clientId, string? clientSecret)
    {
        var client = ResolveClientById(clientId);
        if (client is null || string.IsNullOrWhiteSpace(client.ClientSecret) || string.IsNullOrWhiteSpace(clientSecret))
        {
            return null;
        }

        byte[] expected = Encoding.UTF8.GetBytes(client.ClientSecret);
        byte[] provided = Encoding.UTF8.GetBytes(clientSecret.Trim());
        if (expected.Length == 0 || expected.Length != provided.Length || !CryptographicOperations.FixedTimeEquals(expected, provided))
        {
            return null;
        }

        return client;
    }

    private List<ConfiguredSmartHomeClient> LoadConfiguredClients()
    {
        var list = new List<ConfiguredSmartHomeClient>(3);

        AddIfConfigured(list, "GoogleHome", SmartHomeProvider.GoogleHome, "Google Home", BuildDefaultGoogleRedirects());
        AddIfConfigured(list, "Alexa", SmartHomeProvider.Alexa, "Amazon Alexa", BuildDefaultAlexaRedirects());
        AddIfConfigured(list, "SmartThings", SmartHomeProvider.SmartThings, "Samsung SmartThings", BuildDefaultSmartThingsRedirects());

        return list;
    }

    private void AddIfConfigured(
        List<ConfiguredSmartHomeClient> target,
        string sectionKey,
        SmartHomeProvider provider,
        string displayName,
        IEnumerable<string> derivedRedirects)
    {
        var section = _configuration.GetSection($"SmartHome:Clients:{sectionKey}");
        string? clientId = section["ClientId"]?.Trim();
        string? clientSecret = section["ClientSecret"]?.Trim();
        if (string.IsNullOrWhiteSpace(clientId))
        {
            return;
        }

        var redirects = new HashSet<string>(derivedRedirects, StringComparer.Ordinal);
        var explicitArray = section.GetSection("AllowedRedirectUris").Get<string[]>();
        if (explicitArray is not null)
        {
            foreach (var uri in explicitArray)
            {
                if (!string.IsNullOrWhiteSpace(uri))
                {
                    redirects.Add(uri.Trim());
                }
            }
        }

        string? csvUris = section["AllowedRedirectUris"];
        if (!string.IsNullOrWhiteSpace(csvUris))
        {
            foreach (var part in csvUris.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!string.IsNullOrWhiteSpace(part))
                {
                    redirects.Add(part);
                }
            }
        }

        target.Add(new ConfiguredSmartHomeClient(
            clientId,
            clientSecret ?? string.Empty,
            provider,
            displayName,
            redirects));
    }

    private IEnumerable<string> BuildDefaultGoogleRedirects()
    {
        string? projectId = _configuration["SmartHome:GoogleHome:ProjectId"]?.Trim();
        if (string.IsNullOrWhiteSpace(projectId))
        {
            yield break;
        }

        yield return $"https://oauth-redirect.googleusercontent.com/r/{projectId}";
        yield return $"https://oauth-redirect-sandbox.googleusercontent.com/r/{projectId}";
    }

    private IEnumerable<string> BuildDefaultAlexaRedirects()
    {
        string? vendorId = _configuration["SmartHome:Alexa:VendorId"]?.Trim();
        if (string.IsNullOrWhiteSpace(vendorId))
        {
            yield break;
        }

        yield return $"https://pitangui.amazon.com/api/skill/link/{vendorId}";
        yield return $"https://layla.amazon.com/api/skill/link/{vendorId}";
        yield return $"https://alexa.amazon.co.jp/api/skill/link/{vendorId}";
    }

    private static IEnumerable<string> BuildDefaultSmartThingsRedirects()
    {
        yield return "https://c2c-us.smartthings.com/oauth/callback";
        yield return "https://c2c-eu.smartthings.com/oauth/callback";
        yield return "https://c2c-ap.smartthings.com/oauth/callback";
    }

    private string ResolveSigningSecret()
    {
        return _configuration["SmartHome:JwtSecretKey"]
            ?? _configuration["Jwt:SecretKey"]
            ?? throw new InvalidOperationException("Jwt:SecretKey is required for SmartHome OAuth signing.");
    }

    private static bool FixedTimeEqualsUtf8(string? left, string? right)
    {
        if (left is null || right is null) return false;
        byte[] leftBytes = Encoding.UTF8.GetBytes(left);
        byte[] rightBytes = Encoding.UTF8.GetBytes(right);
        return leftBytes.Length == rightBytes.Length &&
               CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
    }

    public static string FormatProviderDisplayName(SmartHomeProvider provider) => provider switch
    {
        SmartHomeProvider.GoogleHome => "Google Home",
        SmartHomeProvider.Alexa => "Amazon Alexa",
        SmartHomeProvider.SmartThings => "Samsung SmartThings",
        _ => provider.ToString()
    };
}
