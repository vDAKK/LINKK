using System.Net;
using System.Net.Http.Json;
using LINKK.Broker.Contracts;
using LINKK.Broker.Data;

namespace LINKK.Broker.Tests;

public sealed class TenantEndpointTests : IClassFixture<BrokerAppFactory>
{
    private readonly BrokerAppFactory _f;
    public TenantEndpointTests(BrokerAppFactory f) => _f = f;

    private HttpClient Keyed()
    {
        var c = _f.CreateClient();
        c.DefaultRequestHeaders.Add("X-Api-Key", BrokerAppFactory.ApiKey);
        return c;
    }

    [Fact]
    public async Task List_without_key_returns_401()
        => (await _f.CreateClient().GetAsync("/tenants")).StatusCode
            .Should().Be(HttpStatusCode.Unauthorized);

    [Fact]
    public async Task List_returns_authorized_tenants()
    {
        var tenant = Guid.NewGuid();
        _f.Authorize(tenant, "source");

        var list = await Keyed().GetFromJsonAsync<TenantInfo[]>("/tenants");
        list.Should().Contain(t => t.TenantId == tenant && t.Role == "source");
    }

    [Fact]
    public async Task Delete_revokes_tenant()
    {
        var tenant = Guid.NewGuid();
        _f.Authorize(tenant, "target");

        var del = await Keyed().DeleteAsync($"/tenants/{tenant}");
        del.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var store = (IBrokerStore)_f.Services.GetService(typeof(IBrokerStore))!;
        (await store.FindTenantAuthzAsync(_f.LicenseeId, tenant, default)).Should().BeNull();
    }
}
