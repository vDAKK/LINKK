using LINKK.Workers.Governance.Crawl;

namespace LINKK.Workers.Governance.Inventory;

public sealed record InventoryReport
{
    public required Guid? ScanId { get; init; }
    public required DateTimeOffset? ScannedAt { get; init; }
    public required IReadOnlyList<AuditSite> Sites { get; init; }
    public required IReadOnlyList<AuditGroup> Groups { get; init; }
    public required InventorySummary Summary { get; init; }
}

public sealed record InventorySummary
{
    public required int SiteCount { get; init; }
    public required int GroupCount { get; init; }
    public required long TotalStorageBytes { get; init; }
    public required int TeamsConnectedCount { get; init; }
    public required IReadOnlyDictionary<string, int> GroupsByType { get; init; }
}
