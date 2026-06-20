using LINKK.Workers.Governance.Crawl;
using LINKK.Workers.Governance.Inventory;
using LINKK.Workers.Governance.Store;
using NSubstitute;

namespace LINKK.Workers.Governance.Tests;

public sealed class InventoryReadServiceTests
{
    [Fact]
    public async Task No_scan_returns_empty_report()
    {
        var store = Substitute.For<IAuditStore>();
        store.GetLatestScanAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns((AuditScanRecord?)null);

        var report = await new InventoryReadService(store).GetLatestInventoryAsync(Guid.NewGuid(), default);

        report.ScanId.Should().BeNull();
        report.Sites.Should().BeEmpty();
        report.Summary.SiteCount.Should().Be(0);
    }

    [Fact]
    public async Task Scan_returns_report_with_summary()
    {
        var tenant = Guid.NewGuid();
        var scanId = Guid.NewGuid();
        var store = Substitute.For<IAuditStore>();
        store.GetLatestScanAsync(tenant, Arg.Any<CancellationToken>())
            .Returns(new AuditScanRecord(scanId, tenant, "SitesAndGroups", DateTimeOffset.UnixEpoch,
                DateTimeOffset.UnixEpoch, "Completed", 1, 1, null));
        store.GetSitesAsync(scanId, Arg.Any<CancellationToken>())
            .Returns(new[] { new AuditSite { SiteId = "s", Url = "u", Title = "S", StorageUsedBytes = 100, IsTeamsConnected = true } });
        store.GetGroupsAsync(scanId, Arg.Any<CancellationToken>())
            .Returns(new[] { new AuditGroup { GroupId = "g", DisplayName = "G", GroupType = "Unified" } });

        var report = await new InventoryReadService(store).GetLatestInventoryAsync(tenant, default);

        report.ScanId.Should().Be(scanId);
        report.Sites.Should().ContainSingle();
        report.Summary.TotalStorageBytes.Should().Be(100);
        report.Summary.TeamsConnectedCount.Should().Be(1);
        report.Summary.GroupsByType["Unified"].Should().Be(1);
    }
}
