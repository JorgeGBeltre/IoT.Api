using IoT.Domain.Entities;

namespace IoT.Domain.Repositories;

public interface ISmartHomeRepository
{
    Task<SmartHomeAccountLink?> GetLinkByIdAsync(Guid tenantId, Guid linkId, CancellationToken cancellationToken = default);
    Task<SmartHomeAccountLink?> GetLinkByIdSystemAsync(Guid linkId, CancellationToken cancellationToken = default);
    Task<SmartHomeAccountLink?> GetLinkByUserAndProviderAsync(Guid tenantId, Guid userId, SmartHomeProvider provider, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SmartHomeAccountLink>> ListLinksByUserAsync(Guid tenantId, Guid userId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SmartHomeAccountLink>> ListActiveLinksByTenantSystemAsync(Guid tenantId, CancellationToken cancellationToken = default);
    Task AddLinkAsync(SmartHomeAccountLink link, CancellationToken cancellationToken = default);
    void UpdateLink(SmartHomeAccountLink link);

    Task AddAuthorizationCodeAsync(SmartHomeOAuthAuthorizationCode code, CancellationToken cancellationToken = default);
    Task<SmartHomeOAuthAuthorizationCode?> GetAuthorizationCodeByHashSystemAsync(string codeHash, CancellationToken cancellationToken = default);
    void UpdateAuthorizationCode(SmartHomeOAuthAuthorizationCode code);

    Task AddRefreshTokenAsync(SmartHomeRefreshToken token, CancellationToken cancellationToken = default);
    Task<SmartHomeRefreshToken?> GetRefreshTokenByHashSystemAsync(string tokenHash, CancellationToken cancellationToken = default);
    void UpdateRefreshToken(SmartHomeRefreshToken token);
    Task RevokeTokensForLinkSystemAsync(Guid tenantId, Guid accountLinkId, CancellationToken cancellationToken = default);
}
