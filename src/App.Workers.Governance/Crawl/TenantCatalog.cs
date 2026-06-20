namespace LINKK.Workers.Governance.Crawl;

public sealed record TenantCatalog
{
    public required IReadOnlyList<AuditSite> Sites { get; init; }
    public required IReadOnlyList<AuditGroup> Groups { get; init; }
}

public sealed record AuditSite
{
    public required string SiteId { get; init; }
    public required string Url { get; init; }
    public required string Title { get; init; }
    public string? Template { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public long? StorageUsedBytes { get; init; }
    public string? GroupId { get; init; }
    public bool IsTeamsConnected { get; init; }
}

public sealed record AuditGroup
{
    public required string GroupId { get; init; }
    public required string DisplayName { get; init; }
    public required string GroupType { get; init; }
    public string? Visibility { get; init; }
    public int? MemberCount { get; init; }
    public int? OwnerCount { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
}

public sealed record CrawlProgress
{
    public required string Phase { get; init; }   // "Sites" | "Groups"
    public required int Done { get; init; }
    public int? Total { get; init; }
    public string? Current { get; init; }
}
