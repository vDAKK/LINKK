using LINKK.Domain;
using LINKK.Workers.Discovery;
using LINKK.Workers.Discovery.Assessment;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace LINKK.Workers.Discovery.Tests;

public sealed class MigrabilityAuditServiceTests
{
    private static TenantConnection Conn() => new()
    {
        TenantId = Guid.NewGuid(),
        TenantDomain = "x.onmicrosoft.com",
        SiteUrl = new Uri("https://x.sharepoint.com/sites/s"),
        AppClientId = Guid.NewGuid(),
    };

    private static DiscoveredItem List(string title, Guid id) => new()
    {
        Title = title, Url = "u", Kind = DiscoveredItemKind.List, ListId = id, ItemCount = 1,
    };

    private static AssessmentFinding F(string list, AssessmentSeverity sev) => new()
    {
        Severity = sev, Category = AssessmentCategory.Schema, ListTitle = list, Title = "t", Detail = "d",
    };

    private static (MigrabilityAuditService svc, IAssessmentService assess) Build(
        IReadOnlyList<DiscoveredItem> discovered, AssessmentReport report)
    {
        var discovery = Substitute.For<IDiscoveryService>();
        discovery.EnumerateListsAsync(Arg.Any<TenantConnection>(), Arg.Any<CancellationToken>())
            .Returns(discovered);
        var assess = Substitute.For<IAssessmentService>();
        assess.ScanAsync(Arg.Any<TenantConnection>(), Arg.Any<IReadOnlyCollection<Guid>>(),
                Arg.Any<IProgress<AssessmentProgress>?>(), Arg.Any<CancellationToken>())
            .Returns(report);
        return (new MigrabilityAuditService(discovery, assess, NullLogger<MigrabilityAuditService>.Instance), assess);
    }

    private static AssessmentReport Report(IReadOnlyList<AssessmentFinding> findings,
        int lists, int items, long bytes, bool sampled) => new()
    {
        Findings = findings, ListsScanned = lists, ItemsScanned = items,
        Duration = TimeSpan.FromSeconds(1), TotalBytes = bytes, SizeSampled = sampled,
    };

    [Fact]
    public async Task Audits_all_discovered_lists_and_scores_by_clean_ratio()
    {
        var a = Guid.NewGuid(); var b = Guid.NewGuid(); var c = Guid.NewGuid(); var d = Guid.NewGuid();
        var discovered = new[] { List("A", a), List("B", b), List("C", c), List("D", d) };
        var findings = new[] { F("A", AssessmentSeverity.Error), F("B", AssessmentSeverity.Warning) };
        var (svc, assess) = Build(discovered, Report(findings, lists: 4, items: 10, bytes: 2048, sampled: false));

        var result = await svc.AuditSiteAsync(Conn(), null, default);

        result.ListsTotal.Should().Be(4);
        result.ListsClean.Should().Be(2);    // C, D clean
        result.Score.Should().Be(50);
        result.ItemsScanned.Should().Be(10);
        result.TotalBytes.Should().Be(2048);
        result.SizeSampled.Should().BeFalse();
        result.Findings.Should().HaveCount(2);

        // Only list/library ids with a ListId are forwarded to the scan.
        await assess.Received(1).ScanAsync(Arg.Any<TenantConnection>(),
            Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.Count == 4),
            Arg.Any<IProgress<AssessmentProgress>?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Empty_site_scores_100()
    {
        var (svc, _) = Build([], Report([], lists: 0, items: 0, bytes: 0, sampled: false));
        var result = await svc.AuditSiteAsync(Conn(), null, default);
        result.Score.Should().Be(100);
        result.ListsTotal.Should().Be(0);
    }

    [Fact]
    public async Task Skips_discovered_entries_without_a_list_id()
    {
        var a = Guid.NewGuid();
        var discovered = new[]
        {
            List("A", a),
            new DiscoveredItem { Title = "ct", Url = "u", Kind = DiscoveredItemKind.ContentType }, // no ListId
        };
        var (svc, assess) = Build(discovered, Report([], lists: 1, items: 0, bytes: 0, sampled: false));

        var result = await svc.AuditSiteAsync(Conn(), null, default);

        result.ListsTotal.Should().Be(1);
        await assess.Received(1).ScanAsync(Arg.Any<TenantConnection>(),
            Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.Count == 1 && ids.Contains(a)),
            Arg.Any<IProgress<AssessmentProgress>?>(), Arg.Any<CancellationToken>());
    }
}
