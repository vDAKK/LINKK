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
    public bool SecurityEnabled { get; init; }
    public string? Visibility { get; init; }
    public int? MemberCount { get; init; }
    public int? OwnerCount { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public IReadOnlyList<string> ResourceProvisioningOptions { get; init; } = [];
}

public sealed record CrawlProgress
{
    public required string Id { get; init; }
    public required string Status { get; init; }
    public int SitesCrawled { get; init; }
    public int GroupsCrawled { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
}
