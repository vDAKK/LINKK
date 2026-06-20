using LINKK.Domain;

namespace LINKK.Workers.Governance.Crawl;

public interface ITenantCrawler
{
    Task<TenantCatalog> EnumerateAsync(
        TenantConnection connection,
        IProgress<CrawlProgress>? progress,
        CancellationToken ct);
}
