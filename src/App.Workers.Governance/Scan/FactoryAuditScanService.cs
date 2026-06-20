using LINKK.Domain;
using LINKK.Infrastructure.Governance;
using LINKK.Workers.Governance.Crawl;
using LINKK.Workers.Governance.Store;
using Microsoft.Extensions.Logging;

namespace LINKK.Workers.Governance.Scan;

/// <summary>
/// Wraps <see cref="AuditScanService"/> with late-bound gateway construction:
/// a <see cref="Microsoft.Graph.GraphServiceClient"/> (and its gateways) is built per scan
/// from the <see cref="IGraphClientFactory"/> using the connection supplied at
/// call time. This avoids holding a single long-lived Graph client for all tenants.
/// </summary>
public sealed class FactoryAuditScanService : IAuditScanService
{
    private readonly IGraphClientFactory _clientFactory;
    private readonly IAuditStore _store;
    private readonly ILogger<TenantCrawler> _crawlerLogger;
    private readonly ILogger<AuditScanService> _scanLogger;

    public FactoryAuditScanService(
        IGraphClientFactory clientFactory,
        IAuditStore store,
        ILogger<TenantCrawler> crawlerLogger,
        ILogger<AuditScanService> scanLogger)
    {
        _clientFactory = clientFactory;
        _store = store;
        _crawlerLogger = crawlerLogger;
        _scanLogger = scanLogger;
    }

    public async Task<Guid> RunScanAsync(
        TenantConnection connection,
        AuditScanScope scope,
        IProgress<CrawlProgress>? progress,
        CancellationToken ct)
    {
        var graphClient = await _clientFactory.CreateAsync(connection, ct).ConfigureAwait(false);
        var sitesGateway = new GraphSitesGateway(graphClient);
        var groupsGateway = new GraphGroupsGateway(graphClient);
        var crawler = new TenantCrawler(sitesGateway, groupsGateway, _crawlerLogger);
        var service = new AuditScanService(crawler, _store, _scanLogger);
        return await service.RunScanAsync(connection, scope, progress, ct).ConfigureAwait(false);
    }
}
