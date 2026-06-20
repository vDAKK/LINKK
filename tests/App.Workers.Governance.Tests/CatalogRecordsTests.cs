using LINKK.Workers.Governance.Crawl;

namespace LINKK.Workers.Governance.Tests;

public sealed class CatalogRecordsTests
{
    [Fact]
    public void TenantCatalog_holds_sites_and_groups()
    {
        var cat = new TenantCatalog
        {
            Sites = [new AuditSite { SiteId = "s1", Url = "https://x/sites/a", Title = "A" }],
            Groups = [new AuditGroup { GroupId = "g1", DisplayName = "G", GroupType = "Unified" }],
        };
        cat.Sites.Should().ContainSingle().Which.Title.Should().Be("A");
        cat.Groups.Should().ContainSingle().Which.GroupType.Should().Be("Unified");
    }
}
