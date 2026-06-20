using LINKK.Workers.Governance.Crawl;

namespace LINKK.Workers.Governance.Store;

public interface IAuditStore
{
    Task<Guid> CreateScanAsync(Guid tenantId, string scope, CancellationToken ct);
    Task SaveSitesAsync(Guid scanId, IReadOnlyList<AuditSite> sites, CancellationToken ct);
    Task SaveGroupsAsync(Guid scanId, IReadOnlyList<AuditGroup> groups, CancellationToken ct);
    Task CompleteScanAsync(Guid scanId, string status, int siteCount, int groupCount, string? error, CancellationToken ct);
    Task<AuditScanRecord?> GetLatestScanAsync(Guid tenantId, CancellationToken ct);
    Task<IReadOnlyList<AuditSite>> GetSitesAsync(Guid scanId, CancellationToken ct);
    Task<IReadOnlyList<AuditGroup>> GetGroupsAsync(Guid scanId, CancellationToken ct);
}
