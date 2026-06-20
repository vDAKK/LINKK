using LINKK.Domain;
using LINKK.Workers.Governance.Crawl;
using LINKK.Workers.Governance.Store;
using Microsoft.Extensions.Logging;

namespace LINKK.Workers.Governance.Scan;

public sealed class AuditScanService : IAuditScanService
{
    private readonly ITenantCrawler _crawler;
    private readonly IAuditStore _store;
    private readonly ILogger<AuditScanService> _logger;

    public AuditScanService(ITenantCrawler crawler, IAuditStore store, ILogger<AuditScanService> logger)
    {
        _crawler = crawler;
        _store = store;
        _logger = logger;
    }

    public async Task<Guid> RunScanAsync(
        TenantConnection connection, AuditScanScope scope, IProgress<CrawlProgress>? progress, CancellationToken ct)
    {
        var scanId = await _store.CreateScanAsync(connection.TenantId, scope.ToString(), ct).ConfigureAwait(false);
        try
        {
            var catalog = await _crawler.EnumerateAsync(connection, progress, ct).ConfigureAwait(false);
            await _store.SaveSitesAsync(scanId, catalog.Sites, ct).ConfigureAwait(false);
            await _store.SaveGroupsAsync(scanId, catalog.Groups, ct).ConfigureAwait(false);
            await _store.CompleteScanAsync(scanId, "Completed", catalog.Sites.Count, catalog.Groups.Count, null, ct)
                .ConfigureAwait(false);
            _logger.LogInformation("Audit scan {ScanId} completed: {Sites} sites, {Groups} groups",
                scanId, catalog.Sites.Count, catalog.Groups.Count);
            return scanId;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Audit scan {ScanId} failed", scanId);
            await _store.CompleteScanAsync(scanId, "Failed", 0, 0, ex.Message, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }
}
