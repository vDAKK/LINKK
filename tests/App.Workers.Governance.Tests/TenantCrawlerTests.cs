using LINKK.Domain;
using LINKK.Workers.Governance.Crawl;
using Microsoft.Extensions.Logging.Abstractions;

namespace LINKK.Workers.Governance.Tests;

public sealed class TenantCrawlerTests
{
    private sealed class StubSites(IReadOnlyList<GraphSiteDto> items) : IGraphSitesGateway
    {
        public async IAsyncEnumerable<GraphSiteDto> GetAllSitesAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        { foreach (var i in items) { yield return i; await Task.Yield(); } }
    }

    private sealed class StubGroups(IReadOnlyList<GraphGroupDto> items) : IGraphGroupsGateway
    {
        public async IAsyncEnumerable<GraphGroupDto> GetGroupsAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        { foreach (var i in items) { yield return i; await Task.Yield(); } }
    }

    private static TenantConnection Conn() => new()
    {
        TenantId = Guid.NewGuid(),
        TenantDomain = "contoso.onmicrosoft.com",
        SiteUrl = new Uri("https://contoso.sharepoint.com"),
        AppClientId = Guid.NewGuid(),
    };

    private static GraphSiteDto Site(string id) => new(id, $"https://x/sites/{id}", id, "GROUP#0",
        DateTimeOffset.UnixEpoch, 1024, null, false);

    [Fact]
    public async Task Aggregates_sites_across_pages_and_maps_fields()
    {
        var crawler = new TenantCrawler(new StubSites([Site("a"), Site("b"), Site("c")]),
            new StubGroups([]), NullLogger<TenantCrawler>.Instance);

        var cat = await crawler.EnumerateAsync(Conn(), null, default);

        cat.Sites.Should().HaveCount(3);
        cat.Sites[0].Url.Should().Be("https://x/sites/a");
        cat.Sites[0].StorageUsedBytes.Should().Be(1024);
    }

    [Theory]
    [InlineData(new[] { "Unified" }, false, new string[0], "Unified")]
    [InlineData(new string[0], true, new string[0], "Security")]
    [InlineData(new[] { "Unified" }, false, new[] { "Team" }, "Team")]
    public async Task Classifies_group_type(string[] groupTypes, bool securityEnabled, string[] provisioning, string expected)
    {
        var g = new GraphGroupDto("g", "G", groupTypes, securityEnabled, "Private", 5, 1, DateTimeOffset.UnixEpoch, provisioning);
        var crawler = new TenantCrawler(new StubSites([]), new StubGroups([g]), NullLogger<TenantCrawler>.Instance);

        var cat = await crawler.EnumerateAsync(Conn(), null, default);

        cat.Groups.Should().ContainSingle().Which.GroupType.Should().Be(expected);
    }

    [Fact]
    public async Task Reports_progress_per_phase()
    {
        var seen = new List<string>();
        var progress = new Progress<CrawlProgress>(p => seen.Add(p.Phase));
        var crawler = new TenantCrawler(new StubSites([Site("a")]),
            new StubGroups([new GraphGroupDto("g", "G", ["Unified"], false, "Public", 1, 1, null, [])]),
            NullLogger<TenantCrawler>.Instance);

        await crawler.EnumerateAsync(Conn(), progress, default);
        // progress is delivered asynchronously; allow the synchronization context to drain
        await Task.Delay(50);

        seen.Should().Contain("Sites");
        seen.Should().Contain("Groupes");
    }
}
