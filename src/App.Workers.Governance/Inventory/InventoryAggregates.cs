using LINKK.Workers.Governance.Crawl;

namespace LINKK.Workers.Governance.Inventory;

/// <summary>Pure inventory math over a snapshot — no I/O, unit-testable.</summary>
public static class InventoryAggregates
{
    public static InventorySummary Summarize(IReadOnlyList<AuditSite> sites, IReadOnlyList<AuditGroup> groups) => new()
    {
        SiteCount = sites.Count,
        GroupCount = groups.Count,
        TotalStorageBytes = sites.Sum(s => s.StorageUsedBytes ?? 0L),
        TeamsConnectedCount = sites.Count(s => s.IsTeamsConnected),
        GroupsByType = groups
            .GroupBy(g => g.GroupType, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal),
    };

    public static IReadOnlyList<AuditSite> FilterSites(IReadOnlyList<AuditSite> sites, string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return sites;
        return sites.Where(s =>
            Contains(s.Title, text) || Contains(s.Url, text) || Contains(s.Template, text)).ToList();
    }

    public static IReadOnlyList<AuditGroup> FilterGroups(IReadOnlyList<AuditGroup> groups, string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return groups;
        return groups.Where(g =>
            Contains(g.DisplayName, text) || Contains(g.GroupType, text) || Contains(g.Visibility, text)).ToList();
    }

    private static bool Contains(string? value, string text) =>
        value is not null && value.Contains(text, StringComparison.OrdinalIgnoreCase);
}
