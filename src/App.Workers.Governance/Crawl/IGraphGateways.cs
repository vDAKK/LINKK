namespace LINKK.Workers.Governance.Crawl;

public sealed record GraphSiteDto(
    string SiteId,
    string Url,
    string Title,
    string? Template,
    DateTimeOffset? CreatedAt,
    long? StorageUsedBytes,
    string? GroupId,
    bool IsTeamsConnected);

public sealed record GraphGroupDto(
    string GroupId,
    string DisplayName,
    IReadOnlyList<string> GroupTypes,
    bool SecurityEnabled,
    string? Visibility,
    int? MemberCount,
    int? OwnerCount,
    DateTimeOffset? CreatedAt,
    IReadOnlyList<string> ResourceProvisioningOptions);

public interface IGraphSitesGateway
{
    IAsyncEnumerable<GraphSiteDto> GetAllSitesAsync(CancellationToken ct);
}

public interface IGraphGroupsGateway
{
    IAsyncEnumerable<GraphGroupDto> GetGroupsAsync(CancellationToken ct);
}
