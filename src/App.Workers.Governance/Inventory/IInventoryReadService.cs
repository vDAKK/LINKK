namespace LINKK.Workers.Governance.Inventory;

public interface IInventoryReadService
{
    Task<InventoryReport> GetLatestInventoryAsync(Guid tenantId, CancellationToken ct = default);
}
