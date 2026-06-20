using LINKK.Domain;
using LINKK.Workers.Governance.Crawl;
using LINKK.Workers.Governance.Scan;
using LINKK.Workers.Governance.Store;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace LINKK.Workers.Governance.Tests;

public sealed class AuditScanServiceTests
{
    private static TenantConnection Conn() => new()
    {
        TenantId = Guid.NewGuid(), TenantDomain = "contoso.onmicrosoft.com",
        SiteUrl = new Uri("https://contoso.sharepoint.com"), AppClientId = Guid.NewGuid(),
    };

    [Fact]
    public async Task Runs_scan_persists_snapshot_and_completes()
    {
        var scanId = Guid.NewGuid();
        var store = Substitute.For<IAuditStore>();
        store.CreateScanAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(scanId);
        var crawler = Substitute.For<ITenantCrawler>();
        crawler.EnumerateAsync(Arg.Any<TenantConnection>(), Arg.Any<IProgress<CrawlProgress>?>(), Arg.Any<CancellationToken>())
            .Returns(new TenantCatalog
            {
                Sites = [new AuditSite { SiteId = "s", Url = "u", Title = "t" }],
                Groups = [new AuditGroup { GroupId = "g", DisplayName = "G", GroupType = "Unified" }],
            });

        var svc = new AuditScanService(crawler, store, NullLogger<AuditScanService>.Instance);
        var result = await svc.RunScanAsync(Conn(), AuditScanScope.SitesAndGroups, null, default);

        result.Should().Be(scanId);
        await store.Received().SaveSitesAsync(scanId, Arg.Is<IReadOnlyList<AuditSite>>(s => s.Count == 1), Arg.Any<CancellationToken>());
        await store.Received().SaveGroupsAsync(scanId, Arg.Is<IReadOnlyList<AuditGroup>>(g => g.Count == 1), Arg.Any<CancellationToken>());
        await store.Received().CompleteScanAsync(scanId, "Completed", 1, 1, null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Marks_scan_failed_on_crawler_error()
    {
        var scanId = Guid.NewGuid();
        var store = Substitute.For<IAuditStore>();
        store.CreateScanAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(scanId);
        var crawler = Substitute.For<ITenantCrawler>();
        crawler.EnumerateAsync(Arg.Any<TenantConnection>(), Arg.Any<IProgress<CrawlProgress>?>(), Arg.Any<CancellationToken>())
            .Returns<Task<TenantCatalog>>(_ => throw new InvalidOperationException("graph 403"));

        var svc = new AuditScanService(crawler, store, NullLogger<AuditScanService>.Instance);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            svc.RunScanAsync(Conn(), AuditScanScope.SitesAndGroups, null, default));

        await store.Received().CompleteScanAsync(scanId, "Failed", 0, 0,
            Arg.Is<string>(e => e.Contains("graph 403")), Arg.Any<CancellationToken>());
    }
}
