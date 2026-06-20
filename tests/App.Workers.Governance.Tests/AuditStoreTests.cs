using LINKK.Infrastructure.Governance;
using LINKK.Workers.Governance.Crawl;
using LINKK.Workers.Governance.Store;
using Microsoft.Extensions.Logging.Abstractions;

namespace LINKK.Workers.Governance.Tests;

public sealed class AuditStoreTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"linkk-audit-{Guid.NewGuid():N}.db");

    private AuditStore Make()
    {
        var factory = new AuditSqliteConnectionFactory(NullLogger<AuditSqliteConnectionFactory>.Instance, _dbPath);
        return new AuditStore(factory, NullLogger<AuditStore>.Instance);
    }

    [Fact]
    public async Task Snapshot_round_trips()
    {
        var store = Make();
        var tenant = Guid.NewGuid();
        var scanId = await store.CreateScanAsync(tenant, "SitesAndGroups", default);

        await store.SaveSitesAsync(scanId, [new AuditSite { SiteId = "s1", Url = "https://x/sites/a", Title = "A" }], default);
        await store.SaveGroupsAsync(scanId, [new AuditGroup { GroupId = "g1", DisplayName = "G", GroupType = "Unified" }], default);
        await store.CompleteScanAsync(scanId, "Completed", 1, 1, null, default);

        var latest = await store.GetLatestScanAsync(tenant, default);
        latest.Should().NotBeNull();
        latest!.Status.Should().Be("Completed");
        latest.SiteCount.Should().Be(1);

        (await store.GetSitesAsync(scanId, default)).Should().ContainSingle().Which.Title.Should().Be("A");
        (await store.GetGroupsAsync(scanId, default)).Should().ContainSingle().Which.DisplayName.Should().Be("G");
    }

    public void Dispose()
    {
        try { if (File.Exists(_dbPath)) File.Delete(_dbPath); } catch { /* temp file */ }
    }
}
