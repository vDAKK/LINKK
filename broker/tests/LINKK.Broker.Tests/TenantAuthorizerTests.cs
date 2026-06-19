using LINKK.Broker.Auth;
using LINKK.Broker.Data;
using NSubstitute;

namespace LINKK.Broker.Tests;

public sealed class TenantAuthorizerTests
{
    [Fact]
    public async Task Authorized_when_active_authz_exists()
    {
        var store = Substitute.For<IBrokerStore>();
        var lic = Guid.NewGuid(); var ten = Guid.NewGuid();
        store.FindTenantAuthzAsync(lic, ten, Arg.Any<CancellationToken>())
            .Returns(new TenantAuthz(lic, ten, "source", 1, null));

        (await new TenantAuthorizer(store).IsAuthorizedAsync(lic, ten, default)).Should().BeTrue();
    }

    [Fact]
    public async Task Not_authorized_when_no_authz()
    {
        var store = Substitute.For<IBrokerStore>();
        store.FindTenantAuthzAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns((TenantAuthz?)null);

        (await new TenantAuthorizer(store).IsAuthorizedAsync(Guid.NewGuid(), Guid.NewGuid(), default))
            .Should().BeFalse();
    }
}
