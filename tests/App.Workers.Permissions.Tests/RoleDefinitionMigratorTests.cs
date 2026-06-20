using LINKK.Domain;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PnP.Core.Model.SharePoint;

namespace LINKK.Workers.Permissions.Tests;

public class RoleDefinitionMigratorTests
{
    private static TenantConnection Conn(string d) => new()
    {
        TenantId = Guid.NewGuid(), TenantDomain = d, SiteUrl = new Uri($"https://{d}/sites/x"), AppClientId = Guid.NewGuid(),
    };

    private static RoleDef Custom(string name) => new(name, null, RoleType.None, 1, 0, Hidden: false);
    private static RoleDef Oob(string name, RoleType kind) => new(name, null, kind, 0, 0, Hidden: false);

    [Fact]
    public async Task Creates_only_missing_custom_levels()
    {
        var gw = Substitute.For<IRoleDefinitionGateway>();
        var src = new[] { Custom("Contribute+Delete"), Oob("Edit", RoleType.Editor), Oob("Limited Access", RoleType.Guest) };
        var tgt = new[] { Oob("Edit", RoleType.Editor), Oob("Full Control", RoleType.Administrator) };
        gw.GetAsync(Arg.Is<TenantConnection>(c => c.TenantDomain == "src.com"), Arg.Any<CancellationToken>()).Returns(src);
        gw.GetAsync(Arg.Is<TenantConnection>(c => c.TenantDomain == "tgt.com"), Arg.Any<CancellationToken>()).Returns(tgt);

        var sut = new RoleDefinitionMigrator(gw, NullLogger<RoleDefinitionMigrator>.Instance);
        var map = await sut.EnsureAsync(Conn("src.com"), Conn("tgt.com"), default);

        await gw.Received(1).CreateAsync(Arg.Is<TenantConnection>(c => c.TenantDomain == "tgt.com"),
            Arg.Is<RoleDef>(d => d.Name == "Contribute+Delete"), Arg.Any<CancellationToken>());
        map.Created.Should().Be(1);
    }

    [Fact]
    public async Task Map_resolves_oob_by_type_and_custom_by_name()
    {
        var gw = Substitute.For<IRoleDefinitionGateway>();
        gw.GetAsync(Arg.Is<TenantConnection>(c => c.TenantDomain == "src.com"), Arg.Any<CancellationToken>())
            .Returns(new[] { Custom("Contribute+Delete"), Oob("Edit", RoleType.Editor) });
        gw.GetAsync(Arg.Is<TenantConnection>(c => c.TenantDomain == "tgt.com"), Arg.Any<CancellationToken>())
            .Returns(new[] { Oob("Modifier", RoleType.Editor) }); // target localised OOB name

        var sut = new RoleDefinitionMigrator(gw, NullLogger<RoleDefinitionMigrator>.Instance);
        var map = await sut.EnsureAsync(Conn("src.com"), Conn("tgt.com"), default);

        map.Resolve("Edit", RoleType.Editor).Should().Be("Modifier");          // OOB by type
        map.Resolve("Contribute+Delete", RoleType.None).Should().Be("Contribute+Delete"); // custom by name
        map.Resolve("Limited Access", RoleType.Guest).Should().BeNull();       // excluded
    }
}
