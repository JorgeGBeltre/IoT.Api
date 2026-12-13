using IoT.Application.Common.Interfaces;
using IoT.Domain.Entities;
using IoT.Domain.Repositories;

namespace IoT.Api.Controllers.Integrations;

internal static class SmartHomeRequestAuthenticator
{
    public static string? ExtractBearerHeader(HttpRequest request)
    {
        if (!request.Headers.TryGetValue("Authorization", out var headerValues))
        {
            return null;
        }

        string raw = headerValues.ToString().Trim();
        if (raw.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return raw["Bearer ".Length..].Trim();
        }

        return null;
    }

    /// <summary>
    /// Valida el token OAuth aislado (<c>aud = IoT-SmartHome</c>), comprueba que coincida con el
    /// proveedor del webhook para impedir replay cruzado (p.ej. usar un token de Alexa en Google Home)
    /// e hidrata <see cref="ITenantContext"/> para que PostgreSQL RLS y EF Core recorten por tenant y subárbol.
    /// </summary>
    public static async Task<SmartHomeAuthenticatedPrincipal?> AuthenticateAndBindTenantAsync(
        string? rawToken,
        SmartHomeProvider expectedProvider,
        ISmartHomeOAuthService oauthService,
        ITenantContext tenantContext,
        ICustomerRepository customerRepository,
        CancellationToken cancellationToken)
    {
        var principal = await oauthService.ValidateSmartHomeAccessTokenAsync(rawToken, cancellationToken);
        if (principal is null || principal.Provider != expectedProvider)
        {
            return null;
        }

        tenantContext.IsSystemOperation = false;
        tenantContext.TenantId = principal.TenantId;
        tenantContext.CustomerId = principal.CustomerId != Guid.Empty ? principal.CustomerId : null;
        tenantContext.CustomerPath = principal.CustomerPath;

        if (!string.IsNullOrWhiteSpace(principal.CustomerPath))
        {
            tenantContext.CustomerSubtreeIds = await customerRepository.GetSubtreeIdsAsync(
                principal.CustomerPath,
                cancellationToken);
        }
        else
        {
            tenantContext.CustomerSubtreeIds = null;
        }

        return principal;
    }
}
