using IoT.Domain.Entities;
using IoT.Domain.Repositories;
using IoT.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IoT.Infrastructure.Repositories;

public sealed class SmartHomeRepository : ISmartHomeRepository
{
    private readonly ApplicationDbContext _context;

    public SmartHomeRepository(ApplicationDbContext context)
    {
        _context = context;
    }

    public async Task<SmartHomeAccountLink?> GetLinkByIdAsync(
        Guid tenantId,
        Guid linkId,
        CancellationToken cancellationToken = default)
    {
        return await _context.SmartHomeAccountLinks
            .FirstOrDefaultAsync(l => l.TenantId == tenantId && l.Id == linkId, cancellationToken);
    }

    public async Task<SmartHomeAccountLink?> GetLinkByIdSystemAsync(
        Guid linkId,
        CancellationToken cancellationToken = default)
    {
        return await _context.SmartHomeAccountLinks
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(l => l.Id == linkId, cancellationToken);
    }

    public async Task<SmartHomeAccountLink?> GetLinkByUserAndProviderAsync(
        Guid tenantId,
        Guid userId,
        SmartHomeProvider provider,
        CancellationToken cancellationToken = default)
    {
        return await _context.SmartHomeAccountLinks
            .FirstOrDefaultAsync(
                l => l.TenantId == tenantId && l.UserId == userId && l.Provider == provider,
                cancellationToken);
    }

    public async Task<IReadOnlyList<SmartHomeAccountLink>> ListLinksByUserAsync(
        Guid tenantId,
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        return await _context.SmartHomeAccountLinks
            .Where(l => l.TenantId == tenantId && l.UserId == userId && l.RevokedAtUtc == null)
            .OrderByDescending(l => l.LinkedAtUtc)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<SmartHomeAccountLink>> ListActiveLinksByTenantSystemAsync(
        Guid tenantId,
        CancellationToken cancellationToken = default)
    {
        return await _context.SmartHomeAccountLinks
            .IgnoreQueryFilters()
            .Where(l => l.TenantId == tenantId && l.RevokedAtUtc == null && l.ReportStateEnabled)
            .ToListAsync(cancellationToken);
    }

    public async Task AddLinkAsync(SmartHomeAccountLink link, CancellationToken cancellationToken = default)
    {
        await _context.SmartHomeAccountLinks.AddAsync(link, cancellationToken);
    }

    public void UpdateLink(SmartHomeAccountLink link)
    {
        _context.SmartHomeAccountLinks.Update(link);
    }

    public async Task AddAuthorizationCodeAsync(
        SmartHomeOAuthAuthorizationCode code,
        CancellationToken cancellationToken = default)
    {
        await _context.SmartHomeOAuthAuthorizationCodes.AddAsync(code, cancellationToken);
    }

    public async Task<SmartHomeOAuthAuthorizationCode?> GetAuthorizationCodeByHashSystemAsync(
        string codeHash,
        CancellationToken cancellationToken = default)
    {
        return await _context.SmartHomeOAuthAuthorizationCodes
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(c => c.CodeHash == codeHash, cancellationToken);
    }

    public void UpdateAuthorizationCode(SmartHomeOAuthAuthorizationCode code)
    {
        _context.SmartHomeOAuthAuthorizationCodes.Update(code);
    }

    public async Task AddRefreshTokenAsync(
        SmartHomeRefreshToken token,
        CancellationToken cancellationToken = default)
    {
        await _context.SmartHomeRefreshTokens.AddAsync(token, cancellationToken);
    }

    public async Task<SmartHomeRefreshToken?> GetRefreshTokenByHashSystemAsync(
        string tokenHash,
        CancellationToken cancellationToken = default)
    {
        return await _context.SmartHomeRefreshTokens
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(t => t.TokenHash == tokenHash, cancellationToken);
    }

    public void UpdateRefreshToken(SmartHomeRefreshToken token)
    {
        _context.SmartHomeRefreshTokens.Update(token);
    }

    public async Task RevokeTokensForLinkSystemAsync(
        Guid tenantId,
        Guid accountLinkId,
        CancellationToken cancellationToken = default)
    {
        var tokens = await _context.SmartHomeRefreshTokens
            .IgnoreQueryFilters()
            .Where(t => t.TenantId == tenantId && t.AccountLinkId == accountLinkId && t.RevokedAtUtc == null)
            .ToListAsync(cancellationToken);

        foreach (var token in tokens)
        {
            token.Revoke();
        }
    }
}
