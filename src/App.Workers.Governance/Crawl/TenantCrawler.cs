using LINKK.Domain;
using Microsoft.Extensions.Logging;

namespace LINKK.Workers.Governance.Crawl;

public sealed class TenantCrawler : ITenantCrawler
{
    private readonly IGraphSitesGateway _sites;
    private readonly IGraphGroupsGateway _groups;
    private readonly ILogger<TenantCrawler> _logger;

    public TenantCrawler(IGraphSitesGateway sites, IGraphGroupsGateway groups, ILogger<TenantCrawler> logger)
    {
        _sites = sites;
        _groups = groups;
        _logger = logger;
    }

    public async Task<TenantCatalog> EnumerateAsync(
        TenantConnection connection, IProgress<CrawlProgress>? progress, CancellationToken ct)
    {
        var sites = new List<AuditSite>();
        await foreach (var s in _sites.GetAllSitesAsync(ct).ConfigureAwait(false))
        {
            sites.Add(new AuditSite
            {
                SiteId = s.SiteId,
                Url = s.Url,
                Title = s.Title,
                Template = s.Template,
                CreatedAt = s.CreatedAt,
                StorageUsedBytes = s.StorageUsedBytes,
                GroupId = s.GroupId,
                IsTeamsConnected = s.IsTeamsConnected,
            });
            progress?.Report(new CrawlProgress { Phase = "Sites", Done = sites.Count, Current = s.Title });
        }

        var groups = new List<AuditGroup>();
        await foreach (var g in _groups.GetGroupsAsync(ct).ConfigureAwait(false))
        {
            groups.Add(new AuditGroup
            {
                GroupId = g.GroupId,
                DisplayName = g.DisplayName,
                GroupType = ClassifyGroup(g),
                Visibility = g.Visibility,
                MemberCount = g.MemberCount,
                OwnerCount = g.OwnerCount,
                CreatedAt = g.CreatedAt,
            });
            progress?.Report(new CrawlProgress { Phase = "Groupes", Done = groups.Count, Current = g.DisplayName });
        }

        _logger.LogInformation("Tenant crawl: {Sites} sites, {Groups} groups", sites.Count, groups.Count);
        return new TenantCatalog { Sites = sites, Groups = groups };
    }

    private static string ClassifyGroup(GraphGroupDto g)
    {
        if (g.ResourceProvisioningOptions.Any(o => string.Equals(o, "Team", StringComparison.OrdinalIgnoreCase)))
            return "Team";
        if (g.GroupTypes.Any(t => string.Equals(t, "Unified", StringComparison.OrdinalIgnoreCase)))
            return "Unified";
        return g.SecurityEnabled ? "Security" : "Other";
    }
}
