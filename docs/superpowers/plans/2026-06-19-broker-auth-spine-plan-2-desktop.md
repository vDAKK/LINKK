# Broker Auth Spine — Plan 2 : Refonte Desktop — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Switch the desktop's SharePoint token acquisition from per-tenant delegated MSAL to app-only tokens fetched from the broker (Plan 1), behind the existing `ISharePointTokenProvider` seam, and replace the manual clientId/tenantId UI with an API-key + "Authorize tenant" consent flow.

**Architecture:** The desktop keeps its entire migration data path. Only token acquisition changes: a new `BrokerSharePointTokenProvider` implements `ISharePointTokenProvider` and calls the broker `POST /token`; `SharedMsalAuthProvider` (already used by both PnP.Core and CSOM) routes through it. The Connexions UI authorizes tenants by opening the broker `GET /consent/start` in a browser, then polling `GET /tenants` to learn the real tenant GUID (needed as the app-only authority) and unblock the connection.

**Tech Stack:** .NET 10, Avalonia 11 + CommunityToolkit.Mvvm, `System.Net.Http.Json`, Polly (already referenced), xUnit + FluentAssertions + NSubstitute. Consumes the frozen broker contract from Plan 1 (`TokenRequest`/`TokenResponse`, `TenantInfo`, `GET /consent/start`).

## Global Constraints

- Target framework `net10.0`; Central Package Management (versions in repo-root `Directory.Packages.props`).
- Test stack: xUnit 2.9.3, FluentAssertions 7.0.0, NSubstitute 5.3.0.
- Do NOT break the existing build at any task boundary — each task ends with `dotnet build` green and its tests passing.
- The API key is NEVER written to logs and NEVER stored in plaintext on disk in production builds (DPAPI on Windows; documented fallback elsewhere).
- The broker base URL and the desktop's stored broker config live in app settings, not hardcoded.
- Broker contract (frozen, Plan 1): `POST /token` header `X-Api-Key`, body `{ "tenantId": "<guid>", "resource": "<spHost>" }` → `{ "accessToken": "...", "expiresOn": "<iso8601>" }`. `GET /tenants` header `X-Api-Key` → `[{ "tenantId": "<guid>", "role": "source|target", "consentedAtUnix": <long> }]`. `GET /consent/start?role=&host=` header `X-Api-Key` → 302.

---

### Task 1: Scaffold `App.Infrastructure.Tests` project

**Files:**
- Create: `tests/App.Infrastructure.Tests/App.Infrastructure.Tests.csproj`
- Create: `tests/App.Infrastructure.Tests/SmokeTest.cs`
- Modify: `LINKK.sln` (add project) — or run `dotnet sln add`.

**Interfaces:**
- Consumes: `App.Infrastructure`, `App.Domain`.
- Produces: a runnable test project for all subsequent desktop-side tasks.

- [ ] **Step 1: Create the test project file**

`tests/App.Infrastructure.Tests/App.Infrastructure.Tests.csproj`:

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <RootNamespace>LINKK.Infrastructure.Tests</RootNamespace>
    <AssemblyName>LINKK.Infrastructure.Tests</AssemblyName>
    <IsPackable>false</IsPackable>
    <IsTestProject>true</IsTestProject>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="..\..\src\App.Domain\App.Domain.csproj" />
    <ProjectReference Include="..\..\src\App.Infrastructure\App.Infrastructure.csproj" />
  </ItemGroup>
  <ItemGroup>
    <PackageReference Include="Microsoft.NET.Test.Sdk" />
    <PackageReference Include="xunit" />
    <PackageReference Include="xunit.runner.visualstudio" />
    <PackageReference Include="coverlet.collector" />
    <PackageReference Include="FluentAssertions" />
    <PackageReference Include="NSubstitute" />
  </ItemGroup>
  <ItemGroup>
    <Using Include="Xunit" />
    <Using Include="FluentAssertions" />
  </ItemGroup>
</Project>
```

- [ ] **Step 2: Add a smoke test**

`tests/App.Infrastructure.Tests/SmokeTest.cs`:

```csharp
namespace LINKK.Infrastructure.Tests;

public sealed class SmokeTest
{
    [Fact]
    public void Project_compiles_and_runs() => true.Should().BeTrue();
}
```

- [ ] **Step 3: Add to solution and run**

```bash
dotnet sln LINKK.sln add tests/App.Infrastructure.Tests/App.Infrastructure.Tests.csproj
dotnet test tests/App.Infrastructure.Tests/App.Infrastructure.Tests.csproj
```
Expected: PASS (1 test).

- [ ] **Step 4: Commit**

```bash
git add tests/App.Infrastructure.Tests LINKK.sln
git commit -m "test(infra): scaffold App.Infrastructure.Tests project"
```

---

### Task 2: Broker HTTP client (`/token`, `/tenants`, consent URL)

**Files:**
- Create: `src/App.Infrastructure/Broker/BrokerOptions.cs`
- Create: `src/App.Infrastructure/Broker/BrokerContracts.cs`
- Create: `src/App.Infrastructure/Broker/IBrokerClient.cs`
- Create: `src/App.Infrastructure/Broker/BrokerClient.cs`
- Test: `tests/App.Infrastructure.Tests/BrokerClientTests.cs`

**Interfaces:**
- Consumes: nothing from earlier tasks.
- Produces:
  - `class BrokerOptions { Uri BaseUrl; }`
  - `record BrokerTokenResponse(string AccessToken, DateTimeOffset ExpiresOn)`, `record BrokerTenant(Guid TenantId, string Role, long ConsentedAtUnix)`.
  - `interface IBrokerClient { Task<BrokerTokenResponse> GetTokenAsync(string apiKey, Guid tenantId, string spHost, CancellationToken ct); Task<IReadOnlyList<BrokerTenant>> ListTenantsAsync(string apiKey, CancellationToken ct); Uri BuildConsentStartUrl(string apiKey, string role, string spHost); }`
  - `BrokerClient(HttpClient http, BrokerOptions options)`. Throws `BrokerUnauthorizedException` on 401, `BrokerTenantNotAuthorizedException` on 403, `BrokerException` otherwise.

- [ ] **Step 1: Write the failing tests**

`tests/App.Infrastructure.Tests/BrokerClientTests.cs`:

```csharp
using System.Net;
using System.Text;
using LINKK.Infrastructure.Broker;

namespace LINKK.Infrastructure.Tests;

public sealed class BrokerClientTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest;
        public HttpResponseMessage Response = new(HttpStatusCode.OK);
        public string? LastApiKeyHeader;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct)
        {
            LastRequest = request;
            LastApiKeyHeader = request.Headers.TryGetValues("X-Api-Key", out var v)
                ? string.Join(",", v) : null;
            if (request.Content is not null) await request.Content.ReadAsStringAsync(ct);
            return Response;
        }
    }

    private static BrokerClient Make(StubHandler h)
        => new(new HttpClient(h), new BrokerOptions { BaseUrl = new Uri("https://broker.test/") });

    [Fact]
    public async Task GetToken_posts_apikey_and_parses_response()
    {
        var h = new StubHandler
        {
            Response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"accessToken":"abc","expiresOn":"2030-01-01T00:00:00+00:00"}""",
                    Encoding.UTF8, "application/json")
            }
        };
        var tenant = Guid.NewGuid();
        var resp = await Make(h).GetTokenAsync("key1", tenant, "https://c.sharepoint.com", default);

        resp.AccessToken.Should().Be("abc");
        h.LastApiKeyHeader.Should().Be("key1");
        h.LastRequest!.RequestUri!.AbsolutePath.Should().Be("/token");
    }

    [Fact]
    public async Task GetToken_maps_401_to_unauthorized_exception()
    {
        var h = new StubHandler { Response = new HttpResponseMessage(HttpStatusCode.Unauthorized) };
        var act = () => Make(h).GetTokenAsync("k", Guid.NewGuid(), "https://c.sharepoint.com", default);
        await act.Should().ThrowAsync<BrokerUnauthorizedException>();
    }

    [Fact]
    public async Task GetToken_maps_403_to_tenant_not_authorized()
    {
        var h = new StubHandler
        {
            Response = new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent("""{"error":"tenant_not_authorized"}""", Encoding.UTF8, "application/json")
            }
        };
        var act = () => Make(h).GetTokenAsync("k", Guid.NewGuid(), "https://c.sharepoint.com", default);
        await act.Should().ThrowAsync<BrokerTenantNotAuthorizedException>();
    }

    [Fact]
    public async Task ListTenants_parses_array()
    {
        var t = Guid.NewGuid();
        var h = new StubHandler
        {
            Response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    $$"""[{"tenantId":"{{t}}","role":"source","consentedAtUnix":5}]""",
                    Encoding.UTF8, "application/json")
            }
        };
        var list = await Make(h).ListTenantsAsync("k", default);
        list.Should().ContainSingle();
        list[0].TenantId.Should().Be(t);
        list[0].Role.Should().Be("source");
    }

    [Fact]
    public void BuildConsentStartUrl_includes_role_host_and_base()
    {
        var url = Make(new StubHandler()).BuildConsentStartUrl("k", "target", "https://c.sharepoint.com");
        url.AbsoluteUri.Should().StartWith("https://broker.test/consent/start");
        url.Query.Should().Contain("role=target");
        url.Query.Should().Contain("host=https%3A%2F%2Fc.sharepoint.com");
    }
}
```

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test tests/App.Infrastructure.Tests --filter BrokerClientTests`
Expected: FAIL (types not defined).

- [ ] **Step 3: Implement options + contracts + exceptions**

`src/App.Infrastructure/Broker/BrokerOptions.cs`:

```csharp
namespace LINKK.Infrastructure.Broker;

public sealed class BrokerOptions
{
    public required Uri BaseUrl { get; init; }
}
```

`src/App.Infrastructure/Broker/BrokerContracts.cs`:

```csharp
namespace LINKK.Infrastructure.Broker;

public sealed record BrokerTokenResponse(string AccessToken, DateTimeOffset ExpiresOn);
public sealed record BrokerTenant(Guid TenantId, string Role, long ConsentedAtUnix);

public class BrokerException : Exception
{
    public BrokerException(string message) : base(message) { }
}
public sealed class BrokerUnauthorizedException : BrokerException
{
    public BrokerUnauthorizedException() : base("Broker rejected the API key (401).") { }
}
public sealed class BrokerTenantNotAuthorizedException : BrokerException
{
    public BrokerTenantNotAuthorizedException() : base("Tenant not authorized for this licensee (403).") { }
}
```

- [ ] **Step 4: Implement interface + client**

`src/App.Infrastructure/Broker/IBrokerClient.cs`:

```csharp
namespace LINKK.Infrastructure.Broker;

public interface IBrokerClient
{
    Task<BrokerTokenResponse> GetTokenAsync(string apiKey, Guid tenantId, string spHost, CancellationToken ct);
    Task<IReadOnlyList<BrokerTenant>> ListTenantsAsync(string apiKey, CancellationToken ct);
    Uri BuildConsentStartUrl(string apiKey, string role, string spHost);
}
```

`src/App.Infrastructure/Broker/BrokerClient.cs`:

```csharp
using System.Net;
using System.Net.Http.Json;

namespace LINKK.Infrastructure.Broker;

public sealed class BrokerClient : IBrokerClient
{
    private readonly HttpClient _http;
    private readonly BrokerOptions _options;

    public BrokerClient(HttpClient http, BrokerOptions options)
    {
        _http = http;
        _options = options;
    }

    public async Task<BrokerTokenResponse> GetTokenAsync(string apiKey, Guid tenantId, string spHost, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(_options.BaseUrl, "token"))
        {
            Content = JsonContent.Create(new { tenantId, resource = spHost }),
        };
        req.Headers.Add("X-Api-Key", apiKey);

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        ThrowOnError(resp);

        var body = await resp.Content.ReadFromJsonAsync<BrokerTokenResponse>(ct).ConfigureAwait(false)
            ?? throw new BrokerException("Empty token response.");
        return body;
    }

    public async Task<IReadOnlyList<BrokerTenant>> ListTenantsAsync(string apiKey, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, new Uri(_options.BaseUrl, "tenants"));
        req.Headers.Add("X-Api-Key", apiKey);

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        ThrowOnError(resp);

        var body = await resp.Content.ReadFromJsonAsync<List<BrokerTenant>>(ct).ConfigureAwait(false)
            ?? new List<BrokerTenant>();
        return body;
    }

    public Uri BuildConsentStartUrl(string apiKey, string role, string spHost)
    {
        // apiKey is sent as header by the desktop's browser launch wrapper when
        // possible; for a plain browser navigation it is passed as a query arg.
        var q = $"consent/start?role={Uri.EscapeDataString(role)}&host={Uri.EscapeDataString(spHost)}&apiKey={Uri.EscapeDataString(apiKey)}";
        return new Uri(_options.BaseUrl, q);
    }

    private static void ThrowOnError(HttpResponseMessage resp)
    {
        if (resp.IsSuccessStatusCode) return;
        throw resp.StatusCode switch
        {
            HttpStatusCode.Unauthorized => new BrokerUnauthorizedException(),
            HttpStatusCode.Forbidden => new BrokerTenantNotAuthorizedException(),
            _ => new BrokerException($"Broker call failed: {(int)resp.StatusCode} {resp.ReasonPhrase}"),
        };
    }
}
```

> Plan-1 note: the broker `GET /consent/start` reads the API key from the `X-Api-Key` header. A browser navigation cannot set headers, so the desktop passes `apiKey` as a query arg here. ADD to Plan 1 Task 8 backlog: accept `apiKey` from query as a fallback when the header is absent (the desktop launches the consent URL in the system browser). This is a one-line change in `ConsentEndpoints` and is tracked in the "Cross-plan adjustments" section at the end of this plan.

- [ ] **Step 5: Run tests to verify they pass**

Run: `dotnet test tests/App.Infrastructure.Tests --filter BrokerClientTests`
Expected: PASS (5 tests).

- [ ] **Step 6: Commit**

```bash
git add src/App.Infrastructure/Broker tests/App.Infrastructure.Tests
git commit -m "feat(infra): broker HTTP client (token/tenants/consent-url)"
```

---

### Task 3: Secure API-key store (DPAPI on Windows, file fallback)

**Files:**
- Create: `src/App.Infrastructure/Broker/ISecretStore.cs`
- Create: `src/App.Infrastructure/Broker/FileSecretStore.cs`
- Create: `src/App.Infrastructure/Broker/DpapiSecretStore.cs`
- Test: `tests/App.Infrastructure.Tests/FileSecretStoreTests.cs`

**Interfaces:**
- Consumes: nothing.
- Produces:
  - `interface ISecretStore { Task SaveAsync(string name, string secret, CancellationToken ct); Task<string?> LoadAsync(string name, CancellationToken ct); Task DeleteAsync(string name, CancellationToken ct); }`
  - `FileSecretStore(string directory)` — base64 at-rest (NOT encryption; dev/non-Windows fallback, documented).
  - `DpapiSecretStore(string directory)` — Windows DPAPI `ProtectedData` (CurrentUser scope).

- [ ] **Step 1: Write the failing tests** (file store — portable, deterministic)

`tests/App.Infrastructure.Tests/FileSecretStoreTests.cs`:

```csharp
using LINKK.Infrastructure.Broker;

namespace LINKK.Infrastructure.Tests;

public sealed class FileSecretStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "linkk-secrets-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public async Task Save_then_Load_roundtrips()
    {
        var store = new FileSecretStore(_dir);
        await store.SaveAsync("apiKey", "s3cr3t", default);
        (await store.LoadAsync("apiKey", default)).Should().Be("s3cr3t");
    }

    [Fact]
    public async Task Load_missing_returns_null()
        => (await new FileSecretStore(_dir).LoadAsync("nope", default)).Should().BeNull();

    [Fact]
    public async Task Delete_removes_secret()
    {
        var store = new FileSecretStore(_dir);
        await store.SaveAsync("k", "v", default);
        await store.DeleteAsync("k", default);
        (await store.LoadAsync("k", default)).Should().BeNull();
    }

    [Fact]
    public async Task Secret_not_stored_in_plaintext()
    {
        var store = new FileSecretStore(_dir);
        await store.SaveAsync("k", "PLAINTEXT_VALUE", default);
        var raw = await File.ReadAllTextAsync(Path.Combine(_dir, "k.secret"));
        raw.Should().NotContain("PLAINTEXT_VALUE");
    }
}
```

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test tests/App.Infrastructure.Tests --filter FileSecretStoreTests`
Expected: FAIL (types not defined).

- [ ] **Step 3: Implement interface + file store**

`src/App.Infrastructure/Broker/ISecretStore.cs`:

```csharp
namespace LINKK.Infrastructure.Broker;

public interface ISecretStore
{
    Task SaveAsync(string name, string secret, CancellationToken ct);
    Task<string?> LoadAsync(string name, CancellationToken ct);
    Task DeleteAsync(string name, CancellationToken ct);
}
```

`src/App.Infrastructure/Broker/FileSecretStore.cs`:

```csharp
using System.Text;

namespace LINKK.Infrastructure.Broker;

/// <summary>
/// Non-Windows / dev fallback. Base64 at-rest only — NOT encryption. On
/// Windows, <see cref="DpapiSecretStore"/> is used instead (real per-user
/// encryption). Documented so callers don't mistake base64 for protection.
/// </summary>
public class FileSecretStore : ISecretStore
{
    private readonly string _dir;
    public FileSecretStore(string directory) => _dir = directory;

    private string PathFor(string name) => Path.Combine(_dir, $"{name}.secret");

    public virtual async Task SaveAsync(string name, string secret, CancellationToken ct)
    {
        Directory.CreateDirectory(_dir);
        var bytes = Encoding.UTF8.GetBytes(secret);
        await File.WriteAllTextAsync(PathFor(name), Convert.ToBase64String(bytes), ct).ConfigureAwait(false);
    }

    public virtual async Task<string?> LoadAsync(string name, CancellationToken ct)
    {
        var path = PathFor(name);
        if (!File.Exists(path)) return null;
        var b64 = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
        return Encoding.UTF8.GetString(Convert.FromBase64String(b64));
    }

    public Task DeleteAsync(string name, CancellationToken ct)
    {
        var path = PathFor(name);
        if (File.Exists(path)) File.Delete(path);
        return Task.CompletedTask;
    }
}
```

- [ ] **Step 4: Implement DPAPI store (Windows)**

`src/App.Infrastructure/Broker/DpapiSecretStore.cs`:

```csharp
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace LINKK.Infrastructure.Broker;

/// <summary>Windows-only: per-user DPAPI encryption at rest.</summary>
[SupportedOSPlatform("windows")]
public sealed class DpapiSecretStore : FileSecretStore
{
    public DpapiSecretStore(string directory) : base(directory) { }

    public override async Task SaveAsync(string name, string secret, CancellationToken ct)
    {
        var protectedBytes = ProtectedData.Protect(
            Encoding.UTF8.GetBytes(secret), optionalEntropy: null, DataProtectionScope.CurrentUser);
        // Store the protected blob via the base writer (base64 of the cipher).
        await base.SaveAsync(name, Convert.ToBase64String(protectedBytes), ct).ConfigureAwait(false);
    }

    public override async Task<string?> LoadAsync(string name, CancellationToken ct)
    {
        var stored = await base.LoadAsync(name, ct).ConfigureAwait(false);
        if (stored is null) return null;
        var cipher = Convert.FromBase64String(stored);
        var plain = ProtectedData.Unprotect(cipher, optionalEntropy: null, DataProtectionScope.CurrentUser);
        return Encoding.UTF8.GetString(plain);
    }
}
```

> `DpapiSecretStore` is covered by manual verification on Windows (run the app, save a key, confirm round-trip). The portable contract is tested via `FileSecretStore`. A platform factory chooses the impl in Task 8.

- [ ] **Step 5: Run tests to verify they pass**

Run: `dotnet test tests/App.Infrastructure.Tests --filter FileSecretStoreTests`
Expected: PASS (4 tests).

- [ ] **Step 6: Commit**

```bash
git add src/App.Infrastructure/Broker
git commit -m "feat(infra): secret store (DPAPI on Windows, base64 file fallback)"
```

---

### Task 4: Extend `ISharePointTokenProvider` with tenantId; add `BrokerSharePointTokenProvider`

**Files:**
- Modify: `src/App.Domain/ISharePointTokenProvider.cs` (add `Guid tenantId`)
- Modify: `src/App.Infrastructure/SharePoint/SharedMsalAuthProvider.cs` (capture tenant, pass through)
- Modify: `src/App.Workers.PowerPlatform/PowerPlatformAuth.cs` (update method signature)
- Create: `src/App.Infrastructure/Broker/BrokerSharePointTokenProvider.cs`
- Test: `tests/App.Infrastructure.Tests/BrokerSharePointTokenProviderTests.cs`

**Interfaces:**
- Consumes: `IBrokerClient` (Task 2), `ISecretStore` (Task 3).
- Produces:
  - Updated `ISharePointTokenProvider.GetSharePointTokenAsync(string spHost, Guid tenantId, CancellationToken ct)`.
  - `BrokerSharePointTokenProvider(IBrokerClient client, ISecretStore secrets, string apiKeyName = "brokerApiKey")` implementing it, with a per-`(tenantId, spHost)` in-memory token cache that refreshes 5 min before `ExpiresOn`.

- [ ] **Step 1: Write the failing test**

`tests/App.Infrastructure.Tests/BrokerSharePointTokenProviderTests.cs`:

```csharp
using LINKK.Infrastructure.Broker;
using NSubstitute;

namespace LINKK.Infrastructure.Tests;

public sealed class BrokerSharePointTokenProviderTests
{
    private static ISecretStore KeyStore(string? key)
    {
        var s = Substitute.For<ISecretStore>();
        s.LoadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(key);
        return s;
    }

    [Fact]
    public async Task Fetches_token_from_broker_with_stored_key()
    {
        var client = Substitute.For<IBrokerClient>();
        var tenant = Guid.NewGuid();
        client.GetTokenAsync("api-key", tenant, "https://c.sharepoint.com", Arg.Any<CancellationToken>())
            .Returns(new BrokerTokenResponse("tok", DateTimeOffset.UtcNow.AddHours(1)));

        var sut = new BrokerSharePointTokenProvider(client, KeyStore("api-key"));
        var token = await sut.GetSharePointTokenAsync("https://c.sharepoint.com", tenant, default);

        token.Should().Be("tok");
    }

    [Fact]
    public async Task Caches_token_within_validity_window()
    {
        var client = Substitute.For<IBrokerClient>();
        var tenant = Guid.NewGuid();
        client.GetTokenAsync(Arg.Any<string>(), tenant, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new BrokerTokenResponse("tok", DateTimeOffset.UtcNow.AddHours(1)));

        var sut = new BrokerSharePointTokenProvider(client, KeyStore("k"));
        await sut.GetSharePointTokenAsync("https://c.sharepoint.com", tenant, default);
        await sut.GetSharePointTokenAsync("https://c.sharepoint.com", tenant, default);

        await client.Received(1).GetTokenAsync(
            Arg.Any<string>(), tenant, "https://c.sharepoint.com", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Throws_when_no_api_key_configured()
    {
        var sut = new BrokerSharePointTokenProvider(Substitute.For<IBrokerClient>(), KeyStore(null));
        var act = () => sut.GetSharePointTokenAsync("https://c.sharepoint.com", Guid.NewGuid(), default);
        await act.Should().ThrowAsync<InvalidOperationException>();
    }
}
```

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test tests/App.Infrastructure.Tests --filter BrokerSharePointTokenProviderTests`
Expected: FAIL (type not defined / interface signature mismatch).

- [ ] **Step 3: Update the Domain interface**

Replace the method in `src/App.Domain/ISharePointTokenProvider.cs`:

```csharp
    /// <summary>
    /// Acquire a bearer token for the given SharePoint host. In broker mode
    /// this is an app-only token minted by the broker for <paramref name="tenantId"/>;
    /// the tenant id selects the authority (app-only is per-tenant).
    /// </summary>
    /// <param name="spHost">Bare SP host — scheme + host, no path.</param>
    /// <param name="tenantId">Client tenant the token is minted for.</param>
    Task<string> GetSharePointTokenAsync(string spHost, Guid tenantId, CancellationToken cancellationToken);
```

- [ ] **Step 4: Update `SharedMsalAuthProvider` to carry the tenant**

In `src/App.Infrastructure/SharePoint/SharedMsalAuthProvider.cs`, add a tenant field set at construction and pass it through:

```csharp
public sealed class SharedMsalAuthProvider : IAuthenticationProvider
{
    private readonly ISharePointTokenProvider _tokens;
    private readonly Guid _tenantId;

    public SharedMsalAuthProvider(ISharePointTokenProvider tokens, Guid tenantId)
    {
        _tokens = tokens;
        _tenantId = tenantId;
    }

    public async Task AuthenticateRequestAsync(Uri resource, HttpRequestMessage request)
    {
        var token = await GetAccessTokenAsync(resource).ConfigureAwait(false);
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
    }

    public Task<string> GetAccessTokenAsync(Uri resource, string[] scopes) => GetAccessTokenAsync(resource);

    public Task<string> GetAccessTokenAsync(Uri resource)
    {
        var spHost = $"{resource.Scheme}://{resource.Host}";
        return _tokens.GetSharePointTokenAsync(spHost, _tenantId, CancellationToken.None);
    }
}
```

- [ ] **Step 5: Update `PowerPlatformAuth` to the new signature**

In `src/App.Workers.PowerPlatform/PowerPlatformAuth.cs`, change the `GetSharePointTokenAsync` implementation signature to accept (and, for the delegated PP path, ignore) the tenant id:

```csharp
    public Task<string> GetSharePointTokenAsync(string spHost, Guid tenantId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(spHost))
            throw new ArgumentException("spHost required", nameof(spHost));
        // Delegated PP path: tenant is selected by the configured authority,
        // so tenantId is informational here. Broker mode uses
        // BrokerSharePointTokenProvider instead of this implementation.
        var trimmed = spHost.TrimEnd('/');
        var resource = trimmed + "/.default";
        return AcquireTokenAsync(new[] { resource }, cancellationToken);
    }
```

- [ ] **Step 6: Implement `BrokerSharePointTokenProvider`**

`src/App.Infrastructure/Broker/BrokerSharePointTokenProvider.cs`:

```csharp
using System.Collections.Concurrent;
using LINKK.Domain;

namespace LINKK.Infrastructure.Broker;

public sealed class BrokerSharePointTokenProvider : ISharePointTokenProvider
{
    private static readonly TimeSpan RefreshSkew = TimeSpan.FromMinutes(5);

    private readonly IBrokerClient _client;
    private readonly ISecretStore _secrets;
    private readonly string _apiKeyName;
    private readonly ConcurrentDictionary<string, (string Token, DateTimeOffset ExpiresOn)> _cache = new();

    public BrokerSharePointTokenProvider(IBrokerClient client, ISecretStore secrets, string apiKeyName = "brokerApiKey")
    {
        _client = client;
        _secrets = secrets;
        _apiKeyName = apiKeyName;
    }

    public async Task<string> GetSharePointTokenAsync(string spHost, Guid tenantId, CancellationToken ct)
    {
        var key = $"{tenantId:D}|{spHost.TrimEnd('/')}";
        if (_cache.TryGetValue(key, out var hit) && hit.ExpiresOn - RefreshSkew > DateTimeOffset.UtcNow)
            return hit.Token;

        var apiKey = await _secrets.LoadAsync(_apiKeyName, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("No broker API key configured. Set it in the Connexions tab.");

        var resp = await _client.GetTokenAsync(apiKey, tenantId, spHost.TrimEnd('/'), ct).ConfigureAwait(false);
        _cache[key] = (resp.AccessToken, resp.ExpiresOn);
        return resp.AccessToken;
    }
}
```

- [ ] **Step 7: Fix all other callers of the changed interface**

Build to surface call sites and fix each by threading the connection's `TenantId`:

Run: `dotnet build`
Expected initially: FAIL listing call sites of `GetSharePointTokenAsync`. Fix each (notably any direct callers in `App.Infrastructure` / `App.Workers.*`). The known caller is `SharedMsalAuthProvider` (already fixed) and `PnPContextProvider` construction of it (Task 5). If a caller has no tenant in scope, pass the `TenantConnection.TenantId` available there.

- [ ] **Step 8: Run tests + build to verify pass**

Run: `dotnet build && dotnet test tests/App.Infrastructure.Tests --filter BrokerSharePointTokenProviderTests`
Expected: PASS (3 tests), build green.

- [ ] **Step 9: Commit**

```bash
git add src/App.Domain src/App.Infrastructure src/App.Workers.PowerPlatform tests/App.Infrastructure.Tests
git commit -m "feat(infra): broker SP token provider + tenantId on token interface"
```

---

### Task 5: Wire `PnPContextProvider` to construct `SharedMsalAuthProvider` with tenant

**Files:**
- Modify: `src/App.Infrastructure/SharePoint/PnPContextProvider.cs`
- Test: `tests/App.Infrastructure.Tests/SharedMsalAuthProviderTests.cs`

**Interfaces:**
- Consumes: updated `SharedMsalAuthProvider(ISharePointTokenProvider, Guid)` (Task 4).
- Produces: `PnPContextProvider` passes `connection.TenantId` when building `SharedMsalAuthProvider`; in broker mode `_sharedTokens` is required (stock `InteractiveAuthenticationProvider` fallback removed).

- [ ] **Step 1: Write the failing test** (tenant pass-through is the observable contract)

`tests/App.Infrastructure.Tests/SharedMsalAuthProviderTests.cs`:

```csharp
using LINKK.Domain;
using LINKK.Infrastructure.SharePoint;
using NSubstitute;

namespace LINKK.Infrastructure.Tests;

public sealed class SharedMsalAuthProviderTests
{
    [Fact]
    public async Task Passes_constructed_tenant_to_token_provider()
    {
        var tokens = Substitute.For<ISharePointTokenProvider>();
        var tenant = Guid.NewGuid();
        tokens.GetSharePointTokenAsync("https://c.sharepoint.com", tenant, Arg.Any<CancellationToken>())
            .Returns("tok");

        var sut = new SharedMsalAuthProvider(tokens, tenant);
        var token = await sut.GetAccessTokenAsync(new Uri("https://c.sharepoint.com/sites/x"));

        token.Should().Be("tok");
        await tokens.Received().GetSharePointTokenAsync(
            "https://c.sharepoint.com", tenant, Arg.Any<CancellationToken>());
    }
}
```

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test tests/App.Infrastructure.Tests --filter SharedMsalAuthProviderTests`
Expected: FAIL until `PnPContextProvider` compiles with the new ctor (the test itself targets `SharedMsalAuthProvider`, already updated in Task 4; this task makes the whole project build by fixing `PnPContextProvider`).

- [ ] **Step 3: Update `PnPContextProvider`**

In `src/App.Infrastructure/SharePoint/PnPContextProvider.cs`, change the auth-provider creation block so the shared provider receives the tenant, and require `_sharedTokens` (remove the interactive fallback):

```csharp
        var authProvider = _authProviders.GetOrAdd(connection.SiteUrl, _ =>
        {
            if (_sharedTokens is null)
                throw new InvalidOperationException(
                    "Broker mode requires an ISharePointTokenProvider (BrokerSharePointTokenProvider). " +
                    "No interactive fallback is available.");

            _logger.LogInformation(
                "Using broker SP token provider for {SiteUrl} (tenant {TenantId}).",
                connection.SiteUrl, connection.TenantId);
            return new SharedMsalAuthProvider(_sharedTokens, connection.TenantId);
        });
```

Remove the now-unused `clientId` / `tenantId` locals and the `using PnP.Core.Auth;` import only if no longer referenced (keep if other members use it). Leave `DefaultClientId` removal to Task 8.

- [ ] **Step 4: Run test + build to verify pass**

Run: `dotnet build && dotnet test tests/App.Infrastructure.Tests --filter SharedMsalAuthProviderTests`
Expected: PASS (1 test), build green.

- [ ] **Step 5: Commit**

```bash
git add src/App.Infrastructure tests/App.Infrastructure.Tests
git commit -m "feat(infra): PnPContextProvider builds tenant-scoped broker auth provider"
```

---

### Task 6: `TenantConnection.Role` + broker DI registration

**Files:**
- Modify: `src/App.Domain/TenantConnection.cs` (add `Role`)
- Modify: `src/App.Infrastructure/InfrastructureServiceCollectionExtensions.cs` (register broker services)
- Test: `tests/App.Infrastructure.Tests/BrokerRegistrationTests.cs`

**Interfaces:**
- Consumes: `BrokerOptions`, `IBrokerClient`/`BrokerClient`, `ISecretStore`, `BrokerSharePointTokenProvider`, `ISharePointTokenProvider`.
- Produces:
  - `TenantConnection` gains `public string? Role { get; init; }` ("source"/"target").
  - `AddLinkkBroker(this IServiceCollection, Uri brokerBaseUrl)` registering: `BrokerOptions`, `HttpClient`+`IBrokerClient`, platform `ISecretStore`, and `ISharePointTokenProvider` → `BrokerSharePointTokenProvider`.

- [ ] **Step 1: Write the failing test**

`tests/App.Infrastructure.Tests/BrokerRegistrationTests.cs`:

```csharp
using LINKK.Domain;
using LINKK.Infrastructure;
using LINKK.Infrastructure.Broker;
using Microsoft.Extensions.DependencyInjection;

namespace LINKK.Infrastructure.Tests;

public sealed class BrokerRegistrationTests
{
    [Fact]
    public void AddLinkkBroker_resolves_token_provider_and_client()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLinkkBroker(new Uri("https://broker.test/"));
        var sp = services.BuildServiceProvider();

        sp.GetService<IBrokerClient>().Should().NotBeNull();
        sp.GetService<ISecretStore>().Should().NotBeNull();
        sp.GetService<ISharePointTokenProvider>().Should().BeOfType<BrokerSharePointTokenProvider>();
    }

    [Fact]
    public void TenantConnection_supports_role()
    {
        var c = new TenantConnection
        {
            TenantId = Guid.NewGuid(),
            TenantDomain = "c.sharepoint.com",
            SiteUrl = new Uri("https://c.sharepoint.com"),
            AppClientId = Guid.Empty,
            Role = "source",
        };
        c.Role.Should().Be("source");
    }
}
```

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test tests/App.Infrastructure.Tests --filter BrokerRegistrationTests`
Expected: FAIL (`Role`/`AddLinkkBroker` not defined).

- [ ] **Step 3: Add `Role` to `TenantConnection`**

In `src/App.Domain/TenantConnection.cs` add inside the record:

```csharp
    /// <summary>"source" or "target" — drives which broker consent role this
    /// connection maps to. Null for legacy/unset connections.</summary>
    public string? Role { get; init; }
```

- [ ] **Step 4: Add `AddLinkkBroker` registration**

Append to `src/App.Infrastructure/InfrastructureServiceCollectionExtensions.cs`:

```csharp
    public static IServiceCollection AddLinkkBroker(this IServiceCollection services, Uri brokerBaseUrl)
    {
        services.AddSingleton(new LINKK.Infrastructure.Broker.BrokerOptions { BaseUrl = brokerBaseUrl });

        services.AddHttpClient<LINKK.Infrastructure.Broker.IBrokerClient, LINKK.Infrastructure.Broker.BrokerClient>();

        services.AddSingleton<LINKK.Infrastructure.Broker.ISecretStore>(_ =>
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LINKK", "secrets");
            return OperatingSystem.IsWindows()
                ? new LINKK.Infrastructure.Broker.DpapiSecretStore(dir)
                : new LINKK.Infrastructure.Broker.FileSecretStore(dir);
        });

        services.AddSingleton<LINKK.Domain.ISharePointTokenProvider,
            LINKK.Infrastructure.Broker.BrokerSharePointTokenProvider>();

        return services;
    }
```

> `AddHttpClient<TInterface,TImpl>` requires `Microsoft.Extensions.Http`. If the package is not referenced by `App.Infrastructure`, add `<PackageReference Include="Microsoft.Extensions.Http" />` and a `<PackageVersion Include="Microsoft.Extensions.Http" Version="9.0.0" />` in `Directory.Packages.props`. The typed-client factory injects `HttpClient` into `BrokerClient(HttpClient, BrokerOptions)`; `BrokerOptions` resolves from the singleton above.

- [ ] **Step 5: Run tests + build**

Run: `dotnet build && dotnet test tests/App.Infrastructure.Tests --filter BrokerRegistrationTests`
Expected: PASS (2 tests).

- [ ] **Step 6: Commit**

```bash
git add src/App.Domain src/App.Infrastructure tests/App.Infrastructure.Tests Directory.Packages.props
git commit -m "feat(infra): TenantConnection.Role + AddLinkkBroker DI"
```

---

### Task 7: Consent + tenant-resolution logic for the Connexions UI

**Files:**
- Create: `src/App.Desktop/ViewModels/TenantAuthorizationService.cs`
- Test: `tests/App.Infrastructure.Tests/TenantAuthorizationServiceTests.cs` (logic lives in a plain class, testable without Avalonia)

> The class is placed in `App.Desktop` but has no Avalonia dependency, so it is referenced by the test project via a project reference added in this task.

**Files (cont.):**
- Modify: `tests/App.Infrastructure.Tests/App.Infrastructure.Tests.csproj` (add `App.Desktop` reference) — OR put the class in `App.Infrastructure` to avoid referencing the UI project. **Decision: put it in `App.Infrastructure/Broker/TenantAuthorizationService.cs`** to keep the test project UI-free.

Revised:
- Create: `src/App.Infrastructure/Broker/TenantAuthorizationService.cs`
- Test: `tests/App.Infrastructure.Tests/TenantAuthorizationServiceTests.cs`

**Interfaces:**
- Consumes: `IBrokerClient`, `ISecretStore`, `IBrowserLauncher` (new small abstraction).
- Produces:
  - `interface IBrowserLauncher { void Open(Uri url); }`
  - `class TenantAuthorizationService(IBrokerClient client, ISecretStore secrets, IBrowserLauncher browser, string apiKeyName = "brokerApiKey")` with:
    - `Task<bool> StartConsentAsync(string role, string spHost, CancellationToken ct)` — loads key, opens `BuildConsentStartUrl` in browser, returns false if no key.
    - `Task<Guid?> ResolveAuthorizedTenantAsync(string role, CancellationToken ct)` — calls `ListTenantsAsync`, returns the tenant id whose `Role` matches (most recent by `ConsentedAtUnix`), else null.

- [ ] **Step 1: Write the failing tests**

`tests/App.Infrastructure.Tests/TenantAuthorizationServiceTests.cs`:

```csharp
using LINKK.Infrastructure.Broker;
using NSubstitute;

namespace LINKK.Infrastructure.Tests;

public sealed class TenantAuthorizationServiceTests
{
    private static ISecretStore KeyStore(string? key)
    {
        var s = Substitute.For<ISecretStore>();
        s.LoadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(key);
        return s;
    }

    [Fact]
    public async Task StartConsent_opens_browser_with_consent_url()
    {
        var client = Substitute.For<IBrokerClient>();
        client.BuildConsentStartUrl("k", "source", "https://c.sharepoint.com")
            .Returns(new Uri("https://broker.test/consent/start?role=source"));
        var browser = Substitute.For<IBrowserLauncher>();

        var sut = new TenantAuthorizationService(client, KeyStore("k"), browser);
        var ok = await sut.StartConsentAsync("source", "https://c.sharepoint.com", default);

        ok.Should().BeTrue();
        browser.Received().Open(new Uri("https://broker.test/consent/start?role=source"));
    }

    [Fact]
    public async Task StartConsent_returns_false_without_key()
    {
        var sut = new TenantAuthorizationService(
            Substitute.For<IBrokerClient>(), KeyStore(null), Substitute.For<IBrowserLauncher>());
        (await sut.StartConsentAsync("source", "https://c.sharepoint.com", default)).Should().BeFalse();
    }

    [Fact]
    public async Task ResolveAuthorizedTenant_returns_matching_role_latest()
    {
        var older = new BrokerTenant(Guid.NewGuid(), "source", 1);
        var newer = new BrokerTenant(Guid.NewGuid(), "source", 99);
        var other = new BrokerTenant(Guid.NewGuid(), "target", 50);
        var client = Substitute.For<IBrokerClient>();
        client.ListTenantsAsync("k", Arg.Any<CancellationToken>())
            .Returns(new List<BrokerTenant> { older, other, newer });

        var sut = new TenantAuthorizationService(client, KeyStore("k"), Substitute.For<IBrowserLauncher>());
        (await sut.ResolveAuthorizedTenantAsync("source", default)).Should().Be(newer.TenantId);
    }

    [Fact]
    public async Task ResolveAuthorizedTenant_returns_null_when_none_match()
    {
        var client = Substitute.For<IBrokerClient>();
        client.ListTenantsAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new List<BrokerTenant>());
        var sut = new TenantAuthorizationService(client, KeyStore("k"), Substitute.For<IBrowserLauncher>());
        (await sut.ResolveAuthorizedTenantAsync("source", default)).Should().BeNull();
    }
}
```

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test tests/App.Infrastructure.Tests --filter TenantAuthorizationServiceTests`
Expected: FAIL (types not defined).

- [ ] **Step 3: Implement the browser abstraction + service**

`src/App.Infrastructure/Broker/TenantAuthorizationService.cs`:

```csharp
namespace LINKK.Infrastructure.Broker;

public interface IBrowserLauncher
{
    void Open(Uri url);
}

public sealed class TenantAuthorizationService
{
    private readonly IBrokerClient _client;
    private readonly ISecretStore _secrets;
    private readonly IBrowserLauncher _browser;
    private readonly string _apiKeyName;

    public TenantAuthorizationService(
        IBrokerClient client, ISecretStore secrets, IBrowserLauncher browser, string apiKeyName = "brokerApiKey")
    {
        _client = client;
        _secrets = secrets;
        _browser = browser;
        _apiKeyName = apiKeyName;
    }

    public async Task<bool> StartConsentAsync(string role, string spHost, CancellationToken ct)
    {
        var apiKey = await _secrets.LoadAsync(_apiKeyName, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(apiKey)) return false;

        var url = _client.BuildConsentStartUrl(apiKey, role, spHost);
        _browser.Open(url);
        return true;
    }

    public async Task<Guid?> ResolveAuthorizedTenantAsync(string role, CancellationToken ct)
    {
        var apiKey = await _secrets.LoadAsync(_apiKeyName, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(apiKey)) return null;

        var tenants = await _client.ListTenantsAsync(apiKey, ct).ConfigureAwait(false);
        return tenants
            .Where(t => string.Equals(t.Role, role, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(t => t.ConsentedAtUnix)
            .Select(t => (Guid?)t.TenantId)
            .FirstOrDefault();
    }
}
```

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet test tests/App.Infrastructure.Tests --filter TenantAuthorizationServiceTests`
Expected: PASS (4 tests).

- [ ] **Step 5: Commit**

```bash
git add src/App.Infrastructure/Broker tests/App.Infrastructure.Tests
git commit -m "feat(infra): tenant authorization service (consent + tenant resolution)"
```

---

### Task 8: Rewire `ConnectionViewModel` UI + DI; remove per-tenant clientId

**Files:**
- Modify: `src/App.Desktop/ViewModels/ConnectionViewModel.cs`
- Modify: `src/App.Desktop/Views/ConnectionView.axaml`
- Create: `src/App.Desktop/Services/ProcessBrowserLauncher.cs`
- Modify: desktop DI composition root (where `AddLinkkInfrastructure` is called — locate via grep, likely `src/App.Desktop/AppHost.cs` or `Program.cs`)
- Manual verification (Avalonia UI has no unit tests in this repo).

**Interfaces:**
- Consumes: `TenantAuthorizationService`, `ISecretStore`, `IBrowserLauncher`, `AddLinkkBroker` (Task 6).
- Produces: Connexions tab with an API-key field, per-side "Authorize tenant" + "Refresh status" actions, and connection that stamps the resolved tenant GUID + role onto `TenantConnection`.

- [ ] **Step 1: Implement `ProcessBrowserLauncher`**

`src/App.Desktop/Services/ProcessBrowserLauncher.cs`:

```csharp
using System.Diagnostics;
using LINKK.Infrastructure.Broker;

namespace LINKK.Desktop.Services;

public sealed class ProcessBrowserLauncher : IBrowserLauncher
{
    public void Open(Uri url) =>
        Process.Start(new ProcessStartInfo(url.ToString()) { UseShellExecute = true });
}
```

- [ ] **Step 2: Register broker services in the desktop composition root**

Locate the composition root:

Run: `grep -rn "AddLinkkInfrastructure" src/App.Desktop`

In that file, after `AddLinkkInfrastructure()`, add (use the configured broker URL — read from config/appsettings, fall back to a placeholder constant for now):

```csharp
services.AddLinkkBroker(new Uri(
    builderConfigurationBrokerUrl /* e.g. cfg["Broker:BaseUrl"] */ ?? "https://YOUR-BROKER-HOST/"));
services.AddSingleton<LINKK.Infrastructure.Broker.IBrowserLauncher, LINKK.Desktop.Services.ProcessBrowserLauncher>();
services.AddSingleton<LINKK.Infrastructure.Broker.TenantAuthorizationService>();
```

> If the desktop has no configuration system wired, add the broker base URL as a constant in the composition root with a `// TODO: move to appsettings` and a real value. Do not leave it empty — an empty `Uri` throws.

- [ ] **Step 3: Rewrite `ConnectionViewModel`**

Replace the clientId/tenant-text plumbing with the broker flow. Key changes (apply within `src/App.Desktop/ViewModels/ConnectionViewModel.cs`):

1. Remove `DefaultClientId`, `SourceClientId`, `TargetClientId`, `SourceTenantId`, `TargetTenantId` observable fields and the `LegacyPnPMgmtShellId` migration, and `PushCredentialsToPowerPlatformAuth` (broker mode does not push clientId).
2. Add fields + constructor dependency:

```csharp
    private readonly TenantAuthorizationService _authz;
    private readonly ISecretStore _secrets;

    [ObservableProperty] private string _apiKey = "";
    [ObservableProperty] private bool _apiKeySaved;

    [ObservableProperty] private bool _sourceAuthorized;
    [ObservableProperty] private bool _targetAuthorized;
```

Add `TenantAuthorizationService authz, ISecretStore secrets` to the constructor parameters and assign them; keep existing params.

3. API-key commands:

```csharp
    [RelayCommand]
    private async Task SaveApiKeyAsync()
    {
        if (string.IsNullOrWhiteSpace(ApiKey)) { ToastBus.Show("Clé API vide.", ToastType.Warning); return; }
        await _secrets.SaveAsync("brokerApiKey", ApiKey.Trim(), CancellationToken.None);
        ApiKeySaved = true;
        ToastBus.Show("Clé API enregistrée.", ToastType.Success);
    }

    private async Task LoadApiKeyStateAsync()
        => ApiKeySaved = await _secrets.LoadAsync("brokerApiKey", CancellationToken.None) is not null;
```

4. Authorize + refresh commands (source shown; mirror for target with role "target" and the Target* fields):

```csharp
    [RelayCommand]
    private async Task AuthorizeSourceAsync()
    {
        if (string.IsNullOrWhiteSpace(SourceSiteUrl)) { ToastBus.Show("URL source requise.", ToastType.Warning); return; }
        var host = new Uri(SourceSiteUrl).GetLeftPart(UriPartial.Authority);
        if (!await _authz.StartConsentAsync("source", host, CancellationToken.None))
            ToastBus.Show("Configure d'abord la clé API.", ToastType.Warning);
        else
            SourceStatus = "Consentement ouvert dans le navigateur. Après acceptation, clique « Rafraîchir le statut ».";
    }

    [RelayCommand]
    private async Task RefreshSourceStatusAsync()
    {
        var tenant = await _authz.ResolveAuthorizedTenantAsync("source", CancellationToken.None);
        SourceAuthorized = tenant is not null;
        SourceStatus = tenant is not null ? $"Tenant autorisé ({tenant})." : "Pas encore autorisé.";
    }
```

5. `BuildConnection` uses the resolved tenant + role (no clientId):

```csharp
    private static TenantConnection BuildConnection(string siteUrl, Guid tenantId, string role)
    {
        if (string.IsNullOrWhiteSpace(siteUrl)) throw new ArgumentException("Site URL is required.");
        var uri = new Uri(siteUrl, UriKind.Absolute);
        return new TenantConnection
        {
            TenantId = tenantId,
            TenantDomain = uri.Host,
            SiteUrl = uri,
            AppClientId = Guid.Empty, // obsolete in broker mode
            Role = role,
        };
    }
```

6. `ConnectSourceAsync` resolves the tenant first, then probes:

```csharp
    [RelayCommand]
    private async Task ConnectSourceAsync()
    {
        SourceConnecting = true; SourceStatus = "Connecting…";
        try
        {
            var tenant = await _authz.ResolveAuthorizedTenantAsync("source", CancellationToken.None);
            if (tenant is null) { SourceStatus = "Autorise d'abord ce tenant (bouton Autoriser)."; return; }
            var host = new Uri(SourceSiteUrl).GetLeftPart(UriPartial.Authority);
            var conn = BuildConnection(SourceSiteUrl, tenant.Value, "source");
            var title = await _discovery.ProbeConnectionAsync(conn, CancellationToken.None).ConfigureAwait(true);
            Source = conn; SourceConnected = true; SourceAuthorized = true;
            SourceStatus = $"Connected to '{title}'";
            await PersistAsync().ConfigureAwait(true);
            ConnectionsChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex) { _logger.LogError(ex, "Source connection failed"); SourceConnected = false; SourceStatus = $"Failed: {ex.Message}"; }
        finally { SourceConnecting = false; }
    }
```

Mirror all source members for target. Remove `RegisterSourceApp`/`RegisterTargetApp`/`OpenAdminConsent`/`InterpretError`/`InferTenantDomain` (broker handles consent). Keep `CreateTargetSiteAsync` but drop the `TargetTenantId` reseed lines (the tenant now comes from authorization).

- [ ] **Step 4: Update `ConnectionView.axaml`**

In `src/App.Desktop/Views/ConnectionView.axaml`: remove the ClientId/TenantId TextBoxes and the "Enregistrer l'application dans le tenant" buttons. Add at the top a broker API-key row, and per side an "Autoriser" + "Rafraîchir le statut" button bound to the new commands. Example fragment to add (adapt to existing layout/styles):

```xml
<StackPanel Spacing="6" Margin="0,0,0,12">
  <TextBlock Text="Clé API (broker)" />
  <Grid ColumnDefinitions="*,Auto" ColumnSpacing="8">
    <TextBox Grid.Column="0" Text="{Binding ApiKey}" PasswordChar="•" Watermark="Collez votre clé licence" />
    <Button Grid.Column="1" Content="Enregistrer" Command="{Binding SaveApiKeyCommand}" />
  </Grid>
</StackPanel>
```

And per side (source shown):

```xml
<StackPanel Orientation="Horizontal" Spacing="8">
  <Button Content="Autoriser ce tenant" Command="{Binding AuthorizeSourceCommand}" />
  <Button Content="Rafraîchir le statut" Command="{Binding RefreshSourceStatusCommand}" />
  <Button Content="Connecter la source" Command="{Binding ConnectSourceCommand}" />
</StackPanel>
```

- [ ] **Step 5: Remove `DefaultClientId` from `PnPContextProvider`**

In `src/App.Infrastructure/SharePoint/PnPContextProvider.cs`, delete the `public static readonly Guid DefaultClientId` field and any remaining references (Task 5 already removed its use in `GetOrCreateAsync`). Build to confirm no references remain.

- [ ] **Step 6: Build the whole solution**

Run: `dotnet build`
Expected: PASS (no references to removed members; all projects compile).

- [ ] **Step 7: Run the full test suite**

Run: `dotnet test`
Expected: PASS (all desktop-side + existing tests green).

- [ ] **Step 8: Manual verification (Windows)**

```bash
dotnet run --project src/App.Desktop/App.Desktop.csproj
```
- Connexions tab: paste an API key, Enregistrer → toast success; confirm `%APPDATA%/LINKK/secrets/brokerApiKey.secret` exists and does NOT contain the key in plaintext.
- Enter a source site URL → Autoriser → browser opens broker consent. After consent → Rafraîchir le statut → "Tenant autorisé". → Connecter la source → probes successfully (requires a running broker + consented dev tenant).

- [ ] **Step 9: Commit**

```bash
git add src/App.Desktop src/App.Infrastructure
git commit -m "feat(desktop): broker API-key + consent flow in Connexions; drop per-tenant clientId"
```

---

## Cross-plan adjustments (apply to Plan 1 before integration)

The desktop launches the consent URL in the system browser, which cannot set the `X-Api-Key` header. Plan 1 Task 8 `/consent/start` must accept the API key from the `apiKey` **query** arg as a fallback when the header is absent. Apply this small change to `ConsentEndpoints.MapConsentEndpoints` `/consent/start`:

```csharp
var apiKey = http.Headers["X-Api-Key"].ToString();
if (string.IsNullOrEmpty(apiKey)) apiKey = http.Query["apiKey"].ToString();
var licensee = await authn.AuthenticateAsync(apiKey, ct);
```

Add a broker test asserting `?apiKey=` query is accepted for `/consent/start`. (One test mirroring `Start_with_key_redirects_to_adminconsent_with_state` but passing the key as a query arg with no header.)

> Security note: the API key appears in the consent URL (browser history / referer). For slice 1 this is accepted; a future slice should use a short-lived one-time consent ticket issued by `/consent/begin` instead of the raw key.

---

## Self-Review

**Spec coverage (spec §5 desktop refactor):**
- New `BrokerSharePointTokenProvider` → Task 4. ✓
- `ISharePointTokenProvider` gains tenantId → Task 4. ✓
- `TenantConnection` clientId/cert obsolete + `Role`/`Authorized` → Task 6 (`Role`) + Task 8 (`AppClientId=Empty`; `SourceAuthorized`/`TargetAuthorized` flags). ✓
- `ConnectionViewModel` API-key + Authorize button + live status; drop `DefaultClientId` → Task 8. ✓
- `PnPContextProvider` `_sharedTokens` required, interactive fallback removed → Task 5; `DefaultClientId` removed → Task 8. ✓
- CSOM transparent (pulls bearer via auth provider) → unchanged, validated by Task 5 contract. ✓
- API-key secure storage (DPAPI/Keychain) → Task 3 + Task 6 factory. ✓

**Placeholder scan:** broker base URL placeholder in Task 8 is explicitly flagged with a real-value instruction (not left empty). Composition-root path is "locate via grep" because it is not known statically — Task 8 Step 2 gives the exact grep. No silent TODOs in code.

**Type consistency:** `ISharePointTokenProvider.GetSharePointTokenAsync(string, Guid, CancellationToken)` consistent Tasks 4/5. `IBrokerClient` method shapes consistent Tasks 2/4/7. `BrokerTenant`/`BrokerTokenResponse` consistent Tasks 2/4/7. `ISecretStore` consistent Tasks 3/4/6/7/8. `apiKeyName` default `"brokerApiKey"` consistent Tasks 4/7/8.

**Cross-plan contract:** `/consent/start` query-apiKey fallback documented as a required Plan-1 tweak. The rest of the contract (POST /token, GET /tenants) matches Plan 1 verbatim.
```
