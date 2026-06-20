using LINKK.Domain;
using LINKK.Workers.Governance.Crawl;

namespace LINKK.Workers.Governance.Scan;

public interface IAuditScanService
{
    Task<Guid> RunScanAsync(
        TenantConnection connection,
        AuditScanScope scope,
        IProgress<CrawlProgress>? progress,
        CancellationToken ct);
}
