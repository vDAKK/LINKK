using Microsoft.Extensions.Logging;
using Microsoft.Graph;
using Microsoft.Graph.Models;
using Microsoft.Graph.Sites.GetAllSites;

namespace LINKK.Workers.Governance.Crawl;

/// <summary>
/// Graph 5.56 implementation of <see cref="IGraphSitesGateway"/>.
/// Primary path: <c>graph.Sites.GetAllSites.GetAsGetAllSitesGetResponseAsync</c>
/// with manual @odata.nextLink paging (PageIterator is not available in Graph 5.x SDK).
/// Falls back to <c>Sites.GetAsync(search:"*")</c> if getAllSites throws (e.g. missing
/// SharePoint.Read.All admin consent).
/// </summary>
public sealed class GraphSitesGateway : IGraphSitesGateway
{
    private readonly GraphServiceClient _graph;

    public GraphSitesGateway(GraphServiceClient graph) => _graph = graph;

    public async IAsyncEnumerable<GraphSiteDto> GetAllSitesAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        bool useFallback = false;
        GetAllSitesGetResponse? firstPage = null;

        try
        {
            firstPage = await _graph.Sites.GetAllSites
                .GetAsGetAllSitesGetResponseAsync(cancellationToken: ct)
                .ConfigureAwait(false);
        }
        catch (Exception)
        {
            useFallback = true;
        }

        if (useFallback)
        {
            await foreach (var dto in FallbackSearchAsync(ct).ConfigureAwait(false))
                yield return dto;
            yield break;
        }

        var page = firstPage;
        while (page is not null)
        {
            foreach (var site in page.Value ?? [])
                yield return MapSite(site);

            if (string.IsNullOrEmpty(page.OdataNextLink))
                break;

            page = await _graph.Sites.GetAllSites
                .WithUrl(page.OdataNextLink)
                .GetAsGetAllSitesGetResponseAsync(cancellationToken: ct)
                .ConfigureAwait(false);
        }
    }

    private async IAsyncEnumerable<GraphSiteDto> FallbackSearchAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var page = await _graph.Sites
            .GetAsync(rc => rc.QueryParameters.Search = "*", ct)
            .ConfigureAwait(false);

        while (page is not null)
        {
            foreach (var site in page.Value ?? [])
                yield return MapSite(site);

            if (string.IsNullOrEmpty(page.OdataNextLink))
                break;

            page = await _graph.Sites
                .WithUrl(page.OdataNextLink)
                .GetAsync(cancellationToken: ct)
                .ConfigureAwait(false);
        }
    }

    private static GraphSiteDto MapSite(Site site) => new(
        SiteId: site.Id ?? "",
        Url: site.WebUrl ?? "",
        Title: site.DisplayName ?? "",
        Template: null,
        CreatedAt: site.CreatedDateTime,
        StorageUsedBytes: null,
        GroupId: null,
        // IsTeamsConnected + GroupId (owning group) enriched in the Inventory pillar (sub-project 1); not reliably available from getAllSites alone.
        IsTeamsConnected: false);
}

/// <summary>
/// Graph 5.56 implementation of <see cref="IGraphGroupsGateway"/>.
/// Calls <c>graph.Groups.GetAsync</c> with <c>$select</c>, <c>ConsistencyLevel: eventual</c>,
/// and <c>$count=true</c> (enables advanced query; returns total group count on the collection,
/// not per-group member/owner counts).  Per-group member/owner counts are NOT available via a
/// standard list call without N additional round-trips, so <c>MemberCount</c>/<c>OwnerCount</c>
/// are left null and the UI shows "—".
/// Teams detection: inferred from the presence of the <c>team</c> navigation property
/// (requires "team" to be in $expand or $select — omitted here for performance; left empty).
/// </summary>
public sealed class GraphGroupsGateway : IGraphGroupsGateway
{
    private readonly GraphServiceClient _graph;
    private readonly ILogger<GraphGroupsGateway> _logger;

    public GraphGroupsGateway(
        GraphServiceClient graph,
        ILogger<GraphGroupsGateway> logger)
    {
        _graph = graph;
        _logger = logger;
    }

    public async IAsyncEnumerable<GraphGroupDto> GetGroupsAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        _logger.LogDebug(
            "GraphGroupsGateway: MemberCount/OwnerCount are not populated " +
            "(per-group counts require N additional round-trips; left null, UI shows '—').");

        var page = await _graph.Groups
            .GetAsync(rc =>
            {
                rc.QueryParameters.Select =
                [
                    "id", "displayName", "groupTypes", "securityEnabled",
                    "visibility", "createdDateTime",
                ];
                rc.QueryParameters.Top = 999;
                rc.QueryParameters.Count = true;
                rc.Headers.Add("ConsistencyLevel", "eventual");
            }, ct)
            .ConfigureAwait(false);

        while (page is not null)
        {
            foreach (var g in page.Value ?? [])
                yield return MapGroup(g);

            if (string.IsNullOrEmpty(page.OdataNextLink))
                break;

            page = await _graph.Groups
                .WithUrl(page.OdataNextLink)
                .GetAsync(cancellationToken: ct)
                .ConfigureAwait(false);
        }
    }

    private static GraphGroupDto MapGroup(Group g) => new(
        GroupId: g.Id ?? "",
        DisplayName: g.DisplayName ?? "",
        GroupTypes: (IReadOnlyList<string>?)g.GroupTypes ?? [],
        SecurityEnabled: g.SecurityEnabled ?? false,
        Visibility: g.Visibility,
        MemberCount: null,
        OwnerCount: null,
        CreatedAt: g.CreatedDateTime,
        // ResourceProvisioningOptions is not exposed in Graph 5.x Group model;
        // Teams detection deferred to Task 7 smoke / future $expand=team.
        ResourceProvisioningOptions: []);
}
