using System.Security.Cryptography;
using System.Text;
using IoT.Domain.Common;

namespace IoT.Domain.Entities;

public enum SmartHomeProvider
{
    GoogleHome = 1,
    Alexa = 2,
    SmartThings = 3
}

/// <summary>
/// Vinculación OAuth 2.0 entre un usuario/organización de la plataforma y un ecosistema de domótica
/// externo (Google Home Cloud-to-Cloud, Amazon Alexa Smart Home v3, Samsung SmartThings Schema).
/// </summary>
public sealed class SmartHomeAccountLink : AggregateRoot<Guid>, ITenantScoped
{
    public Guid TenantId { get; private set; }
    public Guid UserId { get; private set; }
    public Guid CustomerId { get; private set; }
    public SmartHomeProvider Provider { get; private set; }
    public string ExternalAgentUserId { get; private set; } = string.Empty;
    public bool ReportStateEnabled { get; private set; }

    // Credenciales cifradas con IDataProtectionProvider para eventos proactivos (Alexa AcceptGrant / SmartThings Callback)
    public string? EventAccessTokenProtected { get; private set; }
    public string? EventRefreshTokenProtected { get; private set; }
    public DateTime? EventTokenExpiresAtUtc { get; private set; }
    public string? EventEndpointUrl { get; private set; }

    public DateTime LinkedAtUtc { get; private set; }
    public DateTime? LastUsedAtUtc { get; private set; }
    public DateTime? RevokedAtUtc { get; private set; }

    public bool IsActive => RevokedAtUtc is null;

    private SmartHomeAccountLink() : base(Guid.Empty)
    {
    }

    private SmartHomeAccountLink(
        Guid id,
        Guid tenantId,
        Guid userId,
        Guid customerId,
        SmartHomeProvider provider) : base(id)
    {
        TenantId = tenantId;
        UserId = userId;
        CustomerId = customerId;
        Provider = provider;
        ExternalAgentUserId = $"{tenantId:N}:{userId:N}";
        ReportStateEnabled = true;
        LinkedAtUtc = DateTime.UtcNow;
        LastUsedAtUtc = DateTime.UtcNow;
    }

    public static Result<SmartHomeAccountLink> Create(
        Guid tenantId,
        Guid userId,
        Guid customerId,
        SmartHomeProvider provider)
    {
        if (tenantId == Guid.Empty)
            return Result<SmartHomeAccountLink>.Failure(new Error("SmartHome.InvalidTenant", "TenantId es obligatorio."));
        if (userId == Guid.Empty)
            return Result<SmartHomeAccountLink>.Failure(new Error("SmartHome.InvalidUser", "UserId es obligatorio."));
        if (customerId == Guid.Empty)
            return Result<SmartHomeAccountLink>.Failure(new Error("SmartHome.InvalidCustomer", "CustomerId es obligatorio."));

        return new SmartHomeAccountLink(Guid.NewGuid(), tenantId, userId, customerId, provider);
    }

    public void Reactivate(Guid customerId)
    {
        if (customerId != Guid.Empty)
        {
            CustomerId = customerId;
        }
        RevokedAtUtc = null;
        ReportStateEnabled = true;
        LinkedAtUtc = DateTime.UtcNow;
        LastUsedAtUtc = DateTime.UtcNow;
    }

    public void StoreProactiveEventGrant(
        string? protectedAccessToken,
        string? protectedRefreshToken,
        DateTime? expiresAtUtc,
        string? endpointUrl)
    {
        EventAccessTokenProtected = protectedAccessToken;
        if (!string.IsNullOrWhiteSpace(protectedRefreshToken))
        {
            EventRefreshTokenProtected = protectedRefreshToken;
        }
        EventTokenExpiresAtUtc = expiresAtUtc;
        if (!string.IsNullOrWhiteSpace(endpointUrl))
        {
            EventEndpointUrl = endpointUrl.Trim();
        }
        ReportStateEnabled = true;
        LastUsedAtUtc = DateTime.UtcNow;
    }

    public void TouchActivity()
    {
        LastUsedAtUtc = DateTime.UtcNow;
    }

    public void Revoke()
    {
        RevokedAtUtc = DateTime.UtcNow;
        ReportStateEnabled = false;
        EventAccessTokenProtected = null;
        EventRefreshTokenProtected = null;
        EventTokenExpiresAtUtc = null;
    }
}

/// <summary>
/// Código de autorización OAuth 2.0 de un solo uso (<c>TTL = 5 min</c>) almacenado exclusivamente como hash SHA-256.
/// </summary>
public sealed class SmartHomeOAuthAuthorizationCode : Entity<Guid>, ITenantScoped
{
    public Guid TenantId { get; private set; }
    public Guid UserId { get; private set; }
    public Guid AccountLinkId { get; private set; }
    public string ClientId { get; private set; } = string.Empty;
    public string CodeHash { get; private set; } = string.Empty;
    public string RedirectUri { get; private set; } = string.Empty;
    public string? Scope { get; private set; }
    public string? CodeChallenge { get; private set; }
    public string? CodeChallengeMethod { get; private set; }
    public DateTime CreatedAtUtc { get; private set; }
    public DateTime ExpiresAtUtc { get; private set; }
    public DateTime? ConsumedAtUtc { get; private set; }

    public bool IsConsumed => ConsumedAtUtc.HasValue;
    public bool IsExpired => DateTime.UtcNow >= ExpiresAtUtc;

    private SmartHomeOAuthAuthorizationCode() : base(Guid.Empty)
    {
    }

    private SmartHomeOAuthAuthorizationCode(
        Guid id,
        Guid tenantId,
        Guid userId,
        Guid accountLinkId,
        string clientId,
        string codeHash,
        string redirectUri,
        string? scope,
        string? codeChallenge,
        string? codeChallengeMethod,
        int expirationMinutes) : base(id)
    {
        TenantId = tenantId;
        UserId = userId;
        AccountLinkId = accountLinkId;
        ClientId = clientId.Trim();
        CodeHash = codeHash;
        RedirectUri = redirectUri.Trim();
        Scope = string.IsNullOrWhiteSpace(scope) ? null : scope.Trim();
        CodeChallenge = string.IsNullOrWhiteSpace(codeChallenge) ? null : codeChallenge.Trim();
        CodeChallengeMethod = string.IsNullOrWhiteSpace(codeChallengeMethod) ? null : codeChallengeMethod.Trim();
        CreatedAtUtc = DateTime.UtcNow;
        ExpiresAtUtc = CreatedAtUtc.AddMinutes(Math.Clamp(expirationMinutes, 1, 10));
    }

    public static (SmartHomeOAuthAuthorizationCode Entity, string RawCode) Generate(
        Guid tenantId,
        Guid userId,
        Guid accountLinkId,
        string clientId,
        string redirectUri,
        string? scope = null,
        string? codeChallenge = null,
        string? codeChallengeMethod = null,
        int expirationMinutes = 5)
    {
        string rawCode = Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        string hash = ComputeSha256Hex(rawCode);

        var entity = new SmartHomeOAuthAuthorizationCode(
            Guid.NewGuid(),
            tenantId,
            userId,
            accountLinkId,
            clientId,
            hash,
            redirectUri,
            scope,
            codeChallenge,
            codeChallengeMethod,
            expirationMinutes);

        return (entity, rawCode);
    }

    public bool TryConsume(string rawCode, string clientId, string redirectUri, string? codeVerifier)
    {
        if (IsConsumed || IsExpired || string.IsNullOrWhiteSpace(rawCode))
        {
            return false;
        }

        if (!string.Equals(ClientId, clientId?.Trim(), StringComparison.Ordinal) ||
            !string.Equals(RedirectUri, redirectUri?.Trim(), StringComparison.Ordinal))
        {
            return false;
        }

        string candidateHash = ComputeSha256Hex(rawCode.Trim());
        if (!FixedTimeEqualsAscii(CodeHash, candidateHash))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(CodeChallenge))
        {
            if (string.IsNullOrWhiteSpace(codeVerifier))
            {
                return false;
            }

            string method = string.IsNullOrWhiteSpace(CodeChallengeMethod) ? "S256" : CodeChallengeMethod!;
            string computedChallenge = string.Equals(method, "S256", StringComparison.OrdinalIgnoreCase)
                ? Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier.Trim())))
                : (string.Equals(method, "plain", StringComparison.OrdinalIgnoreCase) ? codeVerifier.Trim() : string.Empty);

            if (string.IsNullOrEmpty(computedChallenge) || !FixedTimeEqualsAscii(CodeChallenge, computedChallenge))
            {
                return false;
            }
        }

        ConsumedAtUtc = DateTime.UtcNow;
        return true;
    }

    public static string ComputeSha256Hex(string raw)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    internal static string Base64UrlEncode(byte[] bytes)
    {
        return Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    internal static bool FixedTimeEqualsAscii(string expected, string actual)
    {
        byte[] a = Encoding.ASCII.GetBytes(expected ?? string.Empty);
        byte[] b = Encoding.ASCII.GetBytes(actual ?? string.Empty);
        return a.Length > 0 && a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }
}

/// <summary>
/// Refresh Token opaco de vinculación domótica (<c>SHA-256</c>) con rotación y detección de reuso (RFC 6819).
/// </summary>
public sealed class SmartHomeRefreshToken : Entity<Guid>, ITenantScoped
{
    public Guid TenantId { get; private set; }
    public Guid UserId { get; private set; }
    public Guid AccountLinkId { get; private set; }
    public string ClientId { get; private set; } = string.Empty;
    public string TokenHash { get; private set; } = string.Empty;
    public string SecurityStampSnapshot { get; private set; } = string.Empty;
    public DateTime CreatedAtUtc { get; private set; }
    public DateTime ExpiresAtUtc { get; private set; }
    public DateTime? ConsumedAtUtc { get; private set; }
    public DateTime? RevokedAtUtc { get; private set; }

    public bool IsActive => !ConsumedAtUtc.HasValue && !RevokedAtUtc.HasValue && DateTime.UtcNow < ExpiresAtUtc;

    private SmartHomeRefreshToken() : base(Guid.Empty)
    {
    }

    private SmartHomeRefreshToken(
        Guid id,
        Guid tenantId,
        Guid userId,
        Guid accountLinkId,
        string clientId,
        string tokenHash,
        string securityStampSnapshot,
        int expirationDays) : base(id)
    {
        TenantId = tenantId;
        UserId = userId;
        AccountLinkId = accountLinkId;
        ClientId = clientId.Trim();
        TokenHash = tokenHash;
        SecurityStampSnapshot = securityStampSnapshot;
        CreatedAtUtc = DateTime.UtcNow;
        ExpiresAtUtc = CreatedAtUtc.AddDays(Math.Clamp(expirationDays, 1, 365));
    }

    public static (SmartHomeRefreshToken Entity, string RawRefreshToken) Generate(
        Guid tenantId,
        Guid userId,
        Guid accountLinkId,
        string clientId,
        string securityStampSnapshot,
        int expirationDays = 180)
    {
        string raw = SmartHomeOAuthAuthorizationCode.Base64UrlEncode(RandomNumberGenerator.GetBytes(48));
        string hash = SmartHomeOAuthAuthorizationCode.ComputeSha256Hex(raw);

        var entity = new SmartHomeRefreshToken(
            Guid.NewGuid(),
            tenantId,
            userId,
            accountLinkId,
            clientId,
            hash,
            securityStampSnapshot,
            expirationDays);

        return (entity, raw);
    }

    public bool MatchesHash(string rawRefreshToken)
    {
        if (string.IsNullOrWhiteSpace(rawRefreshToken))
        {
            return false;
        }

        string candidate = SmartHomeOAuthAuthorizationCode.ComputeSha256Hex(rawRefreshToken.Trim());
        return SmartHomeOAuthAuthorizationCode.FixedTimeEqualsAscii(TokenHash, candidate);
    }

    public void MarkConsumedForRotation()
    {
        ConsumedAtUtc = DateTime.UtcNow;
    }

    public void Revoke()
    {
        RevokedAtUtc ??= DateTime.UtcNow;
    }
}
