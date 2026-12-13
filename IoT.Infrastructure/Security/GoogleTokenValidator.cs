using Google.Apis.Auth;
using IoT.Application.Common.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace IoT.Infrastructure.Security;

/// <summary>
/// Valida tokens OIDC (<c>id_token</c>) emitidos por Google usando <see cref="GoogleJsonWebSignature"/>,
/// exigiendo audiencia explícita (<c>Authentication:Google:ClientId</c> o <c>Authentication:Google:AllowedClientIds</c>)
/// y <c>EmailVerified == true</c>.
/// </summary>
public sealed class GoogleTokenValidator : IGoogleTokenValidator
{
    private readonly IConfiguration _configuration;
    private readonly ILogger<GoogleTokenValidator> _logger;

    public GoogleTokenValidator(IConfiguration configuration, ILogger<GoogleTokenValidator> logger)
    {
        _configuration = configuration;
        _logger = logger;
    }

    public async Task<GoogleTokenPayload?> ValidateAsync(string idToken, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(idToken))
        {
            return null;
        }

        var audiences = ResolveConfiguredAudiences(_configuration);
        if (audiences.Count == 0)
        {
            // La validación de audiencia es un control de seguridad obligatorio — nunca omitirla.
            _logger.LogError(
                "Authentication:Google:ClientId no está configurado; rechazando validación de Google ID token (fail-closed).");
            return null;
        }

        try
        {
            var settings = new GoogleJsonWebSignature.ValidationSettings
            {
                Audience = audiences
            };

            var payload = await GoogleJsonWebSignature.ValidateAsync(idToken.Trim(), settings);
            if (!payload.EmailVerified)
            {
                _logger.LogWarning(
                    "Google ID token rechazado porque EmailVerified es false para subject {Subject}.",
                    payload.Subject);
                return null;
            }

            if (string.IsNullOrWhiteSpace(payload.Subject) || string.IsNullOrWhiteSpace(payload.Email))
            {
                _logger.LogWarning("Google ID token rechazado por carecer de Subject o Email.");
                return null;
            }

            return new GoogleTokenPayload(payload.Subject.Trim(), payload.Email.Trim(), payload.Name);
        }
        catch (InvalidJwtException ex)
        {
            _logger.LogWarning(ex, "La validación criptográfica del Google ID token falló.");
            return null;
        }
        catch (ArgumentException ex)
        {
            _logger.LogWarning(ex, "Formato malformado en Google ID token.");
            return null;
        }
    }

    public static IReadOnlyList<string> ResolveConfiguredAudiences(IConfiguration configuration)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);

        string? primary = configuration["Authentication:Google:ClientId"];
        if (!string.IsNullOrWhiteSpace(primary))
        {
            foreach (var part in primary.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!string.IsNullOrWhiteSpace(part))
                {
                    set.Add(part);
                }
            }
        }

        var extraArray = configuration.GetSection("Authentication:Google:AllowedClientIds").Get<string[]>();
        if (extraArray is not null)
        {
            foreach (var item in extraArray)
            {
                if (!string.IsNullOrWhiteSpace(item))
                {
                    set.Add(item.Trim());
                }
            }
        }

        string? extraCsv = configuration["Authentication:Google:AllowedClientIds"];
        if (!string.IsNullOrWhiteSpace(extraCsv))
        {
            foreach (var part in extraCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!string.IsNullOrWhiteSpace(part))
                {
                    set.Add(part);
                }
            }
        }

        return set.ToList();
    }
}
