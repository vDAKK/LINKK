using LINKK.Workers.Governance.Store;

namespace LINKK.Workers.Governance.Inventory;

public sealed class InventoryReadService : IInventoryReadService
{
    private readonly IAuditStore _store;

    public InventoryReadService(IAuditStore store) => _store = store;

    public async Task<InventoryReport> GetLatestInventoryAsync(Guid tenantId, CancellationToken ct = default)
    {
        var scan = await _store.GetLatestScanAsync(tenantId, ct).ConfigureAwait(false);
        if (scan is null)
        {
            return new InventoryReport
            {
                ScanId = null,
                ScannedAt = null,
                Sites = [],
                Groups = [],
                Summary = InventoryAggregates.Summarize([], []),
            };
        }

        var sites = await _store.GetSitesAsync(scan.Id, ct).ConfigureAwait(false);
        var groups = await _store.GetGroupsAsync(scan.Id, ct).ConfigureAwait(false);

        return new InventoryReport
        {
            ScanId = scan.Id,
            ScannedAt = scan.CompletedAt ?? scan.StartedAt,
            Sites = sites,
            Groups = groups,
            Summary = InventoryAggregates.Summarize(sites, groups),
        };
    }
}
