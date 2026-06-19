using System.Net;
using LINKK.Broker.Auth;
using LINKK.Broker.Data;

namespace LINKK.Broker.Tests;

public sealed class ConsentEndpointTests : IClassFixture<BrokerAppFactory>
{
    private readonly BrokerAppFactory _f;
    public ConsentEndpointTests(BrokerAppFactory f) => _f = f;

    private HttpClient NoRedirectClient()
        => _f.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

    [Fact]
    public async Task Start_without_key_returns_401()
    {
        var resp = await NoRedirectClient().GetAsync("/consent/start?role=source&host=https://c.sharepoint.com");
        resp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Start_with_key_redirects_to_adminconsent_with_state()
    {
        var c = NoRedirectClient();
        c.DefaultRequestHeaders.Add("X-Api-Key", BrokerAppFactory.ApiKey);
        var resp = await c.GetAsync("/consent/start?role=source&host=https://c.sharepoint.com");

        resp.StatusCode.Should().Be(HttpStatusCode.Redirect);
        var loc = resp.Headers.Location!.ToString();
        loc.Should().StartWith("https://login.microsoftonline.com/organizations/v2.0/adminconsent");
        loc.Should().Contain("client_id=00000000-0000-0000-0000-000000000001");
        loc.Should().Contain("state=");
        loc.Should().Contain("scope=");
    }

    [Fact]
    public async Task Start_accepts_apikey_from_query()
    {
        // The desktop browser cannot set X-Api-Key headers, so key can be passed as ?apiKey=
        var c = NoRedirectClient();
        // deliberately NO X-Api-Key header
        var resp = await c.GetAsync($"/consent/start?role=source&host=https://c.sharepoint.com&apiKey={BrokerAppFactory.ApiKey}");

        resp.StatusCode.Should().Be(HttpStatusCode.Redirect);
        var loc = resp.Headers.Location!.ToString();
        loc.Should().StartWith("https://login.microsoftonline.com/organizations/v2.0/adminconsent");
        loc.Should().Contain("client_id=00000000-0000-0000-0000-000000000001");
        loc.Should().Contain("state=");
        loc.Should().Contain("scope=");
    }

    [Fact]
    public async Task Start_rejects_invalid_role()
    {
        var c = NoRedirectClient();
        c.DefaultRequestHeaders.Add("X-Api-Key", BrokerAppFactory.ApiKey);
        var resp = await c.GetAsync("/consent/start?role=bogus&host=https://c.sharepoint.com");
        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Start_rejects_invalid_host()
    {
        var c = NoRedirectClient();
        c.DefaultRequestHeaders.Add("X-Api-Key", BrokerAppFactory.ApiKey);
        var resp = await c.GetAsync("/consent/start?role=source&host=http://evil.com");
        resp.StatusCode.Should().Be(System.Net.HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Callback_with_valid_state_and_consent_writes_authz()
    {
        // Build a valid state via /consent/start, extract it, then call /callback.
        var c = NoRedirectClient();
        c.DefaultRequestHeaders.Add("X-Api-Key", BrokerAppFactory.ApiKey);
        var start = await c.GetAsync("/consent/start?role=target&host=https://c.sharepoint.com");
        var loc = start.Headers.Location!.ToString();

        // Parse state from query string manually (avoids System.Web dependency in test project)
        var uri = new Uri(loc);
        var stateRaw = uri.Query.TrimStart('?')
            .Split('&')
            .Select(p => p.Split('=', 2))
            .Where(p => p.Length == 2 && p[0] == "state")
            .Select(p => Uri.UnescapeDataString(p[1]))
            .First();

        var tenant = Guid.NewGuid();
        var cb = await NoRedirectClient().GetAsync(
            $"/consent/callback?tenant={tenant}&admin_consent=True&state={Uri.EscapeDataString(stateRaw)}");

        cb.StatusCode.Should().Be(HttpStatusCode.OK);

        var store = (IBrokerStore)_f.Services.GetService(typeof(IBrokerStore))!;
        var authz = await store.FindTenantAuthzAsync(_f.LicenseeId, tenant, default);
        authz.Should().NotBeNull();
        authz!.Role.Should().Be("target");
        authz.LicenseeId.Should().Be(_f.LicenseeId);
    }

    [Fact]
    public async Task Callback_with_tampered_state_returns_400_and_writes_nothing()
    {
        var tenant = Guid.NewGuid();
        var cb = await NoRedirectClient().GetAsync(
            $"/consent/callback?tenant={tenant}&admin_consent=True&state=AAAA.BBBB");
        cb.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var store = (IBrokerStore)_f.Services.GetService(typeof(IBrokerStore))!;
        (await store.FindTenantAuthzAsync(_f.LicenseeId, tenant, default)).Should().BeNull();
    }

    [Fact]
    public async Task Callback_with_declined_consent_returns_400()
    {
        var c = NoRedirectClient();
        c.DefaultRequestHeaders.Add("X-Api-Key", BrokerAppFactory.ApiKey);
        var start = await c.GetAsync("/consent/start?role=source&host=https://c.sharepoint.com");

        var uri = new Uri(start.Headers.Location!.ToString());
        var stateRaw = uri.Query.TrimStart('?')
            .Split('&')
            .Select(p => p.Split('=', 2))
            .Where(p => p.Length == 2 && p[0] == "state")
            .Select(p => Uri.UnescapeDataString(p[1]))
            .First();

        var cb = await NoRedirectClient().GetAsync(
            $"/consent/callback?error=access_denied&state={Uri.EscapeDataString(stateRaw)}");
        cb.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }
}
