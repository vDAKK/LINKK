using LINKK.Workers.Governance.Crawl;
using LINKK.Workers.Governance.Inventory;

namespace LINKK.Workers.Governance.Tests;

public sealed class InventoryAggregatesTests
{
    private static AuditSite Site(string title, long? bytes, bool teams) => new()
    { SiteId = title, Url = $"https://x/sites/{title}", Title = title, StorageUsedBytes = bytes, IsTeamsConnected = teams };

    private static AuditGroup Group(string name, string type) => new()
    { GroupId = name, DisplayName = name, GroupType = type };

    [Fact]
    public void Summarize_totals_storage_teams_and_type_breakdown()
    {
        var sites = new[] { Site("a", 1000, true), Site("b", null, false), Site("c", 500, true) };
        var groups = new[] { Group("g1", "Unified"), Group("g2", "Unified"), Group("g3", "Security") };

        var s = InventoryAggregates.Summarize(sites, groups);

        s.SiteCount.Should().Be(3);
        s.GroupCount.Should().Be(3);
        s.TotalStorageBytes.Should().Be(1500);    // null treated as 0
        s.TeamsConnectedCount.Should().Be(2);
        s.GroupsByType["Unified"].Should().Be(2);
        s.GroupsByType["Security"].Should().Be(1);
    }

    [Fact]
    public void Summarize_empty_is_zeroed()
    {
        var s = InventoryAggregates.Summarize([], []);
        s.SiteCount.Should().Be(0);
        s.TotalStorageBytes.Should().Be(0);
        s.GroupsByType.Should().BeEmpty();
    }

    [Fact]
    public void FilterSites_is_case_insensitive_substring_over_title_and_url()
    {
        var sites = new[] { Site("Marketing", 1, false), Site("Finance", 1, false) };
        InventoryAggregates.FilterSites(sites, "MARK").Should().ContainSingle().Which.Title.Should().Be("Marketing");
        InventoryAggregates.FilterSites(sites, null).Should().HaveCount(2);
        InventoryAggregates.FilterSites(sites, "").Should().HaveCount(2);
    }

    [Fact]
    public void FilterGroups_matches_name_and_type()
    {
        var groups = new[] { Group("Sales", "Unified"), Group("Ops", "Security") };
        InventoryAggregates.FilterGroups(groups, "secur").Should().ContainSingle().Which.DisplayName.Should().Be("Ops");
    }
}
