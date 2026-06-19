# Broker Auth Spine — Plan 1 : Backend Broker — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Build the server-side token broker that mints app-only SharePoint tokens for client tenants a licensee has consented, gated by a `(licensee ↔ tenant)` authorization table.

**Architecture:** ASP.NET Core minimal API (separate solution under `broker/`, out of the desktop client build). A single multi-tenant publisher Azure AD app holds a certificate (Azure Key Vault in prod). The broker authenticates the desktop with a per-licensee API key, records tenant consent via a signed admin-consent `state`, and mints app-only tokens through MSAL `ConfidentialClientApplication` (one per client tenant authority). Persistence is Dapper over `IDbConnection` (Azure SQL in prod, SQLite in tests).

**Tech Stack:** .NET 10, ASP.NET Core minimal API, MSAL.NET (`Microsoft.Identity.Client`), Azure.Identity + Azure.Security.KeyVault.Certificates, Dapper, Microsoft.Data.SqlClient (prod) / Microsoft.Data.Sqlite (tests), xUnit + FluentAssertions + NSubstitute.

## Global Constraints

- Target framework: `net10.0` (matches repo `global.json` SDK 10.0.106).
- Central Package Management: all package versions go in the repo-root `Directory.Packages.props` via `<PackageVersion>`; project files reference with `<PackageReference Include="…" />` (no `Version=`). Repo-root `Directory.Build.props` applies.
- Test stack: xUnit 2.9.3, FluentAssertions 7.0.0, NSubstitute 5.3.0. Test projects set `<IsTestProject>true</IsTestProject>` and add implicit `<Using Include="Xunit" />` and `<Using Include="FluentAssertions" />`.
- Namespaces rooted at `LINKK.Broker`.
- The publisher certificate is NEVER written to disk or returned to any caller. It exists only in Key Vault (prod) or as an in-memory self-signed cert (tests).
- API keys are NEVER stored in plaintext — only their SHA-256 hash (hex, lowercase).
- All broker endpoints except `GET /healthz` and `GET /consent/callback` require a valid API key.

---

### Task 1: Scaffold broker solution, API project, test project, health endpoint

**Files:**
- Create: `broker/LINKK.Broker.sln`
- Create: `broker/src/LINKK.Broker/LINKK.Broker.csproj`
- Create: `broker/src/LINKK.Broker/Program.cs`
- Create: `broker/tests/LINKK.Broker.Tests/LINKK.Broker.Tests.csproj`
- Create: `broker/tests/LINKK.Broker.Tests/HealthEndpointTests.cs`
- Modify: `Directory.Packages.props` (add broker package versions)

**Interfaces:**
- Consumes: nothing.
- Produces: a runnable web app exposing `GET /healthz` → `200 "ok"`; a `WebApplicationFactory<Program>`-testable entrypoint (`Program` made public via `public partial class Program {}`).

- [ ] **Step 1: Add package versions to `Directory.Packages.props`**

Inside the existing `<ItemGroup>` blocks (or a new one), add:

```xml
<ItemGroup Label="Broker">
  <PackageVersion Include="Microsoft.Identity.Client" Version="4.66.2" />
  <PackageVersion Include="Azure.Identity" Version="1.13.1" />
  <PackageVersion Include="Azure.Security.KeyVault.Certificates" Version="4.7.0" />
  <PackageVersion Include="Azure.Security.KeyVault.Secrets" Version="4.7.0" />
  <PackageVersion Include="Dapper" Version="2.1.66" />
  <PackageVersion Include="Microsoft.Data.SqlClient" Version="6.0.1" />
  <PackageVersion Include="Microsoft.Data.Sqlite" Version="9.0.0" />
  <PackageVersion Include="Microsoft.AspNetCore.Mvc.Testing" Version="10.0.0" />
</ItemGroup>
```

- [ ] **Step 2: Create the API project file**

`broker/src/LINKK.Broker/LINKK.Broker.csproj`:

```xml
<Project Sdk="Microsoft.NET.Sdk.Web">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <RootNamespace>LINKK.Broker</RootNamespace>
    <AssemblyName>LINKK.Broker</AssemblyName>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Microsoft.Identity.Client" />
    <PackageReference Include="Azure.Identity" />
    <PackageReference Include="Azure.Security.KeyVault.Certificates" />
    <PackageReference Include="Azure.Security.KeyVault.Secrets" />
    <PackageReference Include="Dapper" />
    <PackageReference Include="Microsoft.Data.SqlClient" />
  </ItemGroup>
</Project>
```

- [ ] **Step 3: Create minimal `Program.cs` with health endpoint**

`broker/src/LINKK.Broker/Program.cs`:

```csharp
var builder = WebApplication.CreateBuilder(args);

var app = builder.Build();

app.MapGet("/healthz", () => Results.Text("ok"));

app.Run();

// Exposed for WebApplicationFactory<Program> in the test project.
public partial class Program { }
```

- [ ] **Step 4: Create the test project file**

`broker/tests/LINKK.Broker.Tests/LINKK.Broker.Tests.csproj`:

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <RootNamespace>LINKK.Broker.Tests</RootNamespace>
    <AssemblyName>LINKK.Broker.Tests</AssemblyName>
    <IsPackable>false</IsPackable>
    <IsTestProject>true</IsTestProject>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="..\..\src\LINKK.Broker\LINKK.Broker.csproj" />
  </ItemGroup>
  <ItemGroup>
    <PackageReference Include="Microsoft.NET.Test.Sdk" />
    <PackageReference Include="xunit" />
    <PackageReference Include="xunit.runner.visualstudio" />
    <PackageReference Include="coverlet.collector" />
    <PackageReference Include="FluentAssertions" />
    <PackageReference Include="NSubstitute" />
    <PackageReference Include="Microsoft.AspNetCore.Mvc.Testing" />
    <PackageReference Include="Microsoft.Data.Sqlite" />
  </ItemGroup>
  <ItemGroup>
    <Using Include="Xunit" />
    <Using Include="FluentAssertions" />
  </ItemGroup>
</Project>
```

Add `Microsoft.NET.Test.Sdk` version to `Directory.Packages.props` only if not already present (the existing test projects rely on it — verify it has a `<PackageVersion>` entry; if missing, add `<PackageVersion Include="Microsoft.NET.Test.Sdk" Version="17.12.0" />`).

- [ ] **Step 5: Write the failing health test**

`broker/tests/LINKK.Broker.Tests/HealthEndpointTests.cs`:

```csharp
using Microsoft.AspNetCore.Mvc.Testing;

namespace LINKK.Broker.Tests;

public sealed class HealthEndpointTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;
    public HealthEndpointTests(WebApplicationFactory<Program> factory) => _factory = factory;

    [Fact]
    public async Task Healthz_returns_ok()
    {
        var client = _factory.CreateClient();
        var resp = await client.GetAsync("/healthz");
        resp.EnsureSuccessStatusCode();
        (await resp.Content.ReadAsStringAsync()).Should().Be("ok");
    }
}
```

- [ ] **Step 6: Create the solution and add projects**

```bash
cd broker
dotnet new sln -n LINKK.Broker
dotnet sln add src/LINKK.Broker/LINKK.Broker.csproj
dotnet sln add tests/LINKK.Broker.Tests/LINKK.Broker.Tests.csproj
```

- [ ] **Step 7: Run the test to verify it passes**

Run: `cd broker && dotnet test`
Expected: PASS (1 test).

- [ ] **Step 8: Commit**

```bash
git add broker Directory.Packages.props
git commit -m "feat(broker): scaffold broker solution + health endpoint"
```

---

### Task 2: ConsentState model + StateProtector (sign/validate)

**Files:**
- Create: `broker/src/LINKK.Broker/Auth/ConsentState.cs`
- Create: `broker/src/LINKK.Broker/Auth/IStateProtector.cs`
- Create: `broker/src/LINKK.Broker/Auth/StateProtector.cs`
- Test: `broker/tests/LINKK.Broker.Tests/StateProtectorTests.cs`

**Interfaces:**
- Consumes: nothing.
- Produces:
  - `record ConsentState(Guid LicenseeId, string Role, string Nonce, long IssuedAtUnix)`
  - `interface IStateProtector { string Protect(ConsentState state); bool TryUnprotect(string token, TimeSpan maxAge, long nowUnix, out ConsentState? state); }`
  - `StateProtector(string base64HmacKey)` — HMAC-SHA256 over a base64url JSON payload; token format `"{payloadB64url}.{sigB64url}"`.

- [ ] **Step 1: Write the failing tests**

`broker/tests/LINKK.Broker.Tests/StateProtectorTests.cs`:

```csharp
using System.Security.Cryptography;
using LINKK.Broker.Auth;

namespace LINKK.Broker.Tests;

public sealed class StateProtectorTests
{
    private static StateProtector NewProtector()
        => new(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));

    private static ConsentState SampleState()
        => new(Guid.NewGuid(), "source", "nonce123", 1_000_000);

    [Fact]
    public void Roundtrip_returns_original_state()
    {
        var p = NewProtector();
        var state = SampleState();
        var token = p.Protect(state);

        p.TryUnprotect(token, TimeSpan.FromMinutes(10), nowUnix: 1_000_060, out var back)
            .Should().BeTrue();
        back.Should().Be(state);
    }

    [Fact]
    public void Tampered_payload_fails_validation()
    {
        var p = NewProtector();
        var token = p.Protect(SampleState());
        var tampered = "AAAA" + token.Substring(4);

        p.TryUnprotect(tampered, TimeSpan.FromMinutes(10), nowUnix: 1_000_060, out var back)
            .Should().BeFalse();
        back.Should().BeNull();
    }

    [Fact]
    public void Expired_state_fails_validation()
    {
        var p = NewProtector();
        var token = p.Protect(SampleState()); // issued at 1_000_000

        p.TryUnprotect(token, TimeSpan.FromMinutes(10), nowUnix: 1_000_000 + 601, out _)
            .Should().BeFalse();
    }

    [Fact]
    public void Different_key_fails_validation()
    {
        var token = NewProtector().Protect(SampleState());
        NewProtector().TryUnprotect(token, TimeSpan.FromMinutes(10), 1_000_060, out _)
            .Should().BeFalse();
    }

    [Fact]
    public void Malformed_token_fails_gracefully()
    {
        NewProtector().TryUnprotect("not-a-token", TimeSpan.FromMinutes(10), 1_000_060, out var back)
            .Should().BeFalse();
        back.Should().BeNull();
    }
}
```

- [ ] **Step 2: Run tests to verify they fail**

Run: `cd broker && dotnet test --filter StateProtectorTests`
Expected: FAIL (types `ConsentState` / `StateProtector` not defined).

- [ ] **Step 3: Implement the model and interface**

`broker/src/LINKK.Broker/Auth/ConsentState.cs`:

```csharp
namespace LINKK.Broker.Auth;

/// <summary>Payload embedded (signed) in the OAuth admin-consent <c>state</c>.</summary>
public sealed record ConsentState(Guid LicenseeId, string Role, string Nonce, long IssuedAtUnix);
```

`broker/src/LINKK.Broker/Auth/IStateProtector.cs`:

```csharp
namespace LINKK.Broker.Auth;

public interface IStateProtector
{
    string Protect(ConsentState state);
    bool TryUnprotect(string token, TimeSpan maxAge, long nowUnix, out ConsentState? state);
}
```

- [ ] **Step 4: Implement `StateProtector`**

`broker/src/LINKK.Broker/Auth/StateProtector.cs`:

```csharp
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LINKK.Broker.Auth;

public sealed class StateProtector : IStateProtector
{
    private readonly byte[] _key;

    public StateProtector(string base64HmacKey) => _key = Convert.FromBase64String(base64HmacKey);

    public string Protect(ConsentState state)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(state);
        var payloadB64 = Base64Url(payload);
        var sig = Sign(payloadB64);
        return $"{payloadB64}.{sig}";
    }

    public bool TryUnprotect(string token, TimeSpan maxAge, long nowUnix, out ConsentState? state)
    {
        state = null;
        if (string.IsNullOrEmpty(token)) return false;

        var dot = token.IndexOf('.');
        if (dot <= 0 || dot == token.Length - 1) return false;

        var payloadB64 = token[..dot];
        var sig = token[(dot + 1)..];

        var expected = Sign(payloadB64);
        if (!CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(sig), Encoding.ASCII.GetBytes(expected)))
            return false;

        ConsentState? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<ConsentState>(FromBase64Url(payloadB64));
        }
        catch (JsonException)
        {
            return false;
        }
        if (parsed is null) return false;

        if (nowUnix - parsed.IssuedAtUnix > (long)maxAge.TotalSeconds) return false;

        state = parsed;
        return true;
    }

    private string Sign(string payloadB64)
    {
        using var hmac = new HMACSHA256(_key);
        var mac = hmac.ComputeHash(Encoding.ASCII.GetBytes(payloadB64));
        return Base64Url(mac);
    }

    private static string Base64Url(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromBase64Url(string s)
    {
        var padded = s.Replace('-', '+').Replace('_', '/');
        padded += (padded.Length % 4) switch { 2 => "==", 3 => "=", _ => "" };
        return Convert.FromBase64String(padded);
    }
}
```

- [ ] **Step 5: Run tests to verify they pass**

Run: `cd broker && dotnet test --filter StateProtectorTests`
Expected: PASS (5 tests).

- [ ] **Step 6: Commit**

```bash
git add broker
git commit -m "feat(broker): signed consent state protector (HMAC-SHA256)"
```

---

### Task 3: Broker data model + store (Dapper over IDbConnection, SQLite in tests)

**Files:**
- Create: `broker/src/LINKK.Broker/Data/Records.cs`
- Create: `broker/src/LINKK.Broker/Data/IBrokerStore.cs`
- Create: `broker/src/LINKK.Broker/Data/SqlBrokerStore.cs`
- Create: `broker/src/LINKK.Broker/Data/Schema.cs`
- Test: `broker/tests/LINKK.Broker.Tests/SqlBrokerStoreTests.cs`

**Interfaces:**
- Consumes: nothing.
- Produces:
  - records `Licensee`, `TenantAuthz`, `MintAuditEntry` (see Step 3).
  - `interface IBrokerStore` with: `Task<Licensee?> FindLicenseeByApiKeyHashAsync(string hash, CancellationToken ct)`, `Task UpsertTenantAuthzAsync(Guid licenseeId, Guid tenantId, string role, long consentedAtUnix, CancellationToken ct)`, `Task<TenantAuthz?> FindTenantAuthzAsync(Guid licenseeId, Guid tenantId, CancellationToken ct)`, `Task<IReadOnlyList<TenantAuthz>> ListTenantAuthzAsync(Guid licenseeId, CancellationToken ct)`, `Task RevokeTenantAuthzAsync(Guid licenseeId, Guid tenantId, long revokedAtUnix, CancellationToken ct)`, `Task AddMintAuditAsync(MintAuditEntry entry, CancellationToken ct)`.
  - `SqlBrokerStore(Func<IDbConnection> connectionFactory)`.
  - `Schema.EnsureCreated(IDbConnection conn)` — idempotent DDL (portable SQL, works on SQLite + SQL Server).

- [ ] **Step 1: Write the failing tests**

`broker/tests/LINKK.Broker.Tests/SqlBrokerStoreTests.cs`:

```csharp
using System.Data;
using LINKK.Broker.Data;
using Microsoft.Data.Sqlite;

namespace LINKK.Broker.Tests;

public sealed class SqlBrokerStoreTests : IDisposable
{
    private readonly SqliteConnection _keepAlive; // shared in-memory db stays alive while open
    private readonly SqlBrokerStore _store;

    public SqlBrokerStoreTests()
    {
        // One named shared in-memory db; the kept-open connection preserves it.
        const string cs = "Data Source=brokertests;Mode=Memory;Cache=Shared";
        _keepAlive = new SqliteConnection(cs);
        _keepAlive.Open();
        Schema.EnsureCreated(_keepAlive);
        _store = new SqlBrokerStore(() =>
        {
            var c = new SqliteConnection(cs);
            c.Open();
            return c;
        });
    }

    public void Dispose() => _keepAlive.Dispose();

    private async Task<Guid> SeedLicensee(string hash)
    {
        var id = Guid.NewGuid();
        await using var c = new SqliteConnection("Data Source=brokertests;Mode=Memory;Cache=Shared");
        await c.OpenAsync();
        var cmd = c.CreateCommand();
        cmd.CommandText =
            "INSERT INTO Licensee(Id,Name,Status,CreatedAtUnix) VALUES($id,'Acme','active',0);" +
            "INSERT INTO ApiKey(Hash,LicenseeId,CreatedAtUnix) VALUES($h,$id,0);";
        cmd.Parameters.AddWithValue("$id", id.ToString());
        cmd.Parameters.AddWithValue("$h", hash);
        await cmd.ExecuteNonQueryAsync();
        return id;
    }

    [Fact]
    public async Task FindLicenseeByApiKeyHash_returns_active_licensee()
    {
        var id = await SeedLicensee("hash-aaa");
        var lic = await _store.FindLicenseeByApiKeyHashAsync("hash-aaa", default);
        lic.Should().NotBeNull();
        lic!.Id.Should().Be(id);
    }

    [Fact]
    public async Task FindLicenseeByApiKeyHash_unknown_returns_null()
        => (await _store.FindLicenseeByApiKeyHashAsync("nope", default)).Should().BeNull();

    [Fact]
    public async Task Upsert_then_Find_tenant_authz_roundtrips()
    {
        var id = await SeedLicensee("hash-bbb");
        var tenant = Guid.NewGuid();
        await _store.UpsertTenantAuthzAsync(id, tenant, "target", 123, default);

        var authz = await _store.FindTenantAuthzAsync(id, tenant, default);
        authz.Should().NotBeNull();
        authz!.Role.Should().Be("target");
        authz.RevokedAtUnix.Should().BeNull();
    }

    [Fact]
    public async Task Revoked_tenant_authz_is_not_returned_as_active()
    {
        var id = await SeedLicensee("hash-ccc");
        var tenant = Guid.NewGuid();
        await _store.UpsertTenantAuthzAsync(id, tenant, "source", 1, default);
        await _store.RevokeTenantAuthzAsync(id, tenant, 2, default);

        (await _store.FindTenantAuthzAsync(id, tenant, default)).Should().BeNull();
    }

    [Fact]
    public async Task List_returns_only_active_authz_for_licensee()
    {
        var id = await SeedLicensee("hash-ddd");
        var t1 = Guid.NewGuid();
        var t2 = Guid.NewGuid();
        await _store.UpsertTenantAuthzAsync(id, t1, "source", 1, default);
        await _store.UpsertTenantAuthzAsync(id, t2, "target", 1, default);
        await _store.RevokeTenantAuthzAsync(id, t2, 2, default);

        var list = await _store.ListTenantAuthzAsync(id, default);
        list.Should().ContainSingle().Which.TenantId.Should().Be(t1);
    }

    [Fact]
    public async Task AddMintAudit_inserts_row()
    {
        var id = await SeedLicensee("hash-eee");
        await _store.AddMintAuditAsync(
            new MintAuditEntry(Guid.NewGuid(), id, Guid.NewGuid(), "https://x.sharepoint.com", 5), default);
        // No throw == success; audit is append-only with no read API in slice 1.
    }
}
```

- [ ] **Step 2: Run tests to verify they fail**

Run: `cd broker && dotnet test --filter SqlBrokerStoreTests`
Expected: FAIL (types not defined).

- [ ] **Step 3: Implement records**

`broker/src/LINKK.Broker/Data/Records.cs`:

```csharp
namespace LINKK.Broker.Data;

public sealed record Licensee(Guid Id, string Name, string Status, long CreatedAtUnix);

public sealed record TenantAuthz(
    Guid LicenseeId, Guid TenantId, string Role, long ConsentedAtUnix, long? RevokedAtUnix);

public sealed record MintAuditEntry(
    Guid Id, Guid LicenseeId, Guid TenantId, string Resource, long AtUnix);
```

- [ ] **Step 4: Implement schema**

`broker/src/LINKK.Broker/Data/Schema.cs`:

```csharp
using System.Data;
using Dapper;

namespace LINKK.Broker.Data;

public static class Schema
{
    // Portable DDL: TEXT for GUIDs/strings, INTEGER for unix timestamps.
    // Works on SQLite and SQL Server alike.
    public static void EnsureCreated(IDbConnection conn)
    {
        conn.Execute(@"
CREATE TABLE IF NOT EXISTS Licensee (
    Id TEXT PRIMARY KEY,
    Name TEXT NOT NULL,
    Status TEXT NOT NULL,
    CreatedAtUnix INTEGER NOT NULL
);
CREATE TABLE IF NOT EXISTS ApiKey (
    Hash TEXT PRIMARY KEY,
    LicenseeId TEXT NOT NULL,
    CreatedAtUnix INTEGER NOT NULL,
    RevokedAtUnix INTEGER NULL
);
CREATE TABLE IF NOT EXISTS TenantAuthz (
    LicenseeId TEXT NOT NULL,
    TenantId TEXT NOT NULL,
    Role TEXT NOT NULL,
    ConsentedAtUnix INTEGER NOT NULL,
    RevokedAtUnix INTEGER NULL,
    PRIMARY KEY (LicenseeId, TenantId)
);
CREATE TABLE IF NOT EXISTS MintAudit (
    Id TEXT PRIMARY KEY,
    LicenseeId TEXT NOT NULL,
    TenantId TEXT NOT NULL,
    Resource TEXT NOT NULL,
    AtUnix INTEGER NOT NULL
);");
    }
}
```

- [ ] **Step 5: Implement `IBrokerStore` and `SqlBrokerStore`**

`broker/src/LINKK.Broker/Data/IBrokerStore.cs`:

```csharp
namespace LINKK.Broker.Data;

public interface IBrokerStore
{
    Task<Licensee?> FindLicenseeByApiKeyHashAsync(string hash, CancellationToken ct);
    Task UpsertTenantAuthzAsync(Guid licenseeId, Guid tenantId, string role, long consentedAtUnix, CancellationToken ct);
    Task<TenantAuthz?> FindTenantAuthzAsync(Guid licenseeId, Guid tenantId, CancellationToken ct);
    Task<IReadOnlyList<TenantAuthz>> ListTenantAuthzAsync(Guid licenseeId, CancellationToken ct);
    Task RevokeTenantAuthzAsync(Guid licenseeId, Guid tenantId, long revokedAtUnix, CancellationToken ct);
    Task AddMintAuditAsync(MintAuditEntry entry, CancellationToken ct);
}
```

`broker/src/LINKK.Broker/Data/SqlBrokerStore.cs`:

```csharp
using System.Data;
using Dapper;

namespace LINKK.Broker.Data;

public sealed class SqlBrokerStore : IBrokerStore
{
    private readonly Func<IDbConnection> _connect;

    public SqlBrokerStore(Func<IDbConnection> connectionFactory) => _connect = connectionFactory;

    public async Task<Licensee?> FindLicenseeByApiKeyHashAsync(string hash, CancellationToken ct)
    {
        using var c = _connect();
        return await c.QuerySingleOrDefaultAsync<Licensee>(
            @"SELECT l.Id, l.Name, l.Status, l.CreatedAtUnix
              FROM Licensee l JOIN ApiKey k ON k.LicenseeId = l.Id
              WHERE k.Hash = @hash AND k.RevokedAtUnix IS NULL AND l.Status = 'active'",
            new { hash });
    }

    public async Task UpsertTenantAuthzAsync(Guid licenseeId, Guid tenantId, string role, long consentedAtUnix, CancellationToken ct)
    {
        using var c = _connect();
        // Delete-then-insert keeps it portable (no MERGE / ON CONFLICT dialect split).
        await c.ExecuteAsync(
            "DELETE FROM TenantAuthz WHERE LicenseeId=@l AND TenantId=@t;",
            new { l = licenseeId.ToString(), t = tenantId.ToString() });
        await c.ExecuteAsync(
            @"INSERT INTO TenantAuthz(LicenseeId,TenantId,Role,ConsentedAtUnix,RevokedAtUnix)
              VALUES(@l,@t,@r,@c,NULL);",
            new { l = licenseeId.ToString(), t = tenantId.ToString(), r = role, c = consentedAtUnix });
    }

    public async Task<TenantAuthz?> FindTenantAuthzAsync(Guid licenseeId, Guid tenantId, CancellationToken ct)
    {
        using var c = _connect();
        return await c.QuerySingleOrDefaultAsync<TenantAuthz>(
            @"SELECT LicenseeId, TenantId, Role, ConsentedAtUnix, RevokedAtUnix
              FROM TenantAuthz
              WHERE LicenseeId=@l AND TenantId=@t AND RevokedAtUnix IS NULL",
            new { l = licenseeId.ToString(), t = tenantId.ToString() });
    }

    public async Task<IReadOnlyList<TenantAuthz>> ListTenantAuthzAsync(Guid licenseeId, CancellationToken ct)
    {
        using var c = _connect();
        var rows = await c.QueryAsync<TenantAuthz>(
            @"SELECT LicenseeId, TenantId, Role, ConsentedAtUnix, RevokedAtUnix
              FROM TenantAuthz WHERE LicenseeId=@l AND RevokedAtUnix IS NULL",
            new { l = licenseeId.ToString() });
        return rows.ToList();
    }

    public async Task RevokeTenantAuthzAsync(Guid licenseeId, Guid tenantId, long revokedAtUnix, CancellationToken ct)
    {
        using var c = _connect();
        await c.ExecuteAsync(
            "UPDATE TenantAuthz SET RevokedAtUnix=@rv WHERE LicenseeId=@l AND TenantId=@t;",
            new { rv = revokedAtUnix, l = licenseeId.ToString(), t = tenantId.ToString() });
    }

    public async Task AddMintAuditAsync(MintAuditEntry entry, CancellationToken ct)
    {
        using var c = _connect();
        await c.ExecuteAsync(
            @"INSERT INTO MintAudit(Id,LicenseeId,TenantId,Resource,AtUnix)
              VALUES(@Id,@LicenseeId,@TenantId,@Resource,@AtUnix);",
            new
            {
                Id = entry.Id.ToString(),
                LicenseeId = entry.LicenseeId.ToString(),
                TenantId = entry.TenantId.ToString(),
                entry.Resource,
                entry.AtUnix,
            });
    }
}
```

> Note for the implementer: Dapper maps `Guid` columns stored as TEXT back to `Guid` automatically. If a mapping error surfaces on SQLite, add `SqlMapper.AddTypeHandler` for `Guid` in `Schema` static ctor — but the default handler works for the standard `Guid.ToString()` "D" format used here.

- [ ] **Step 6: Run tests to verify they pass**

Run: `cd broker && dotnet test --filter SqlBrokerStoreTests`
Expected: PASS (6 tests).

- [ ] **Step 7: Commit**

```bash
git add broker
git commit -m "feat(broker): Dapper store + schema (Licensee/ApiKey/TenantAuthz/MintAudit)"
```

---

### Task 4: ApiKeyAuthenticator (hash + lookup)

**Files:**
- Create: `broker/src/LINKK.Broker/Auth/ApiKeyHasher.cs`
- Create: `broker/src/LINKK.Broker/Auth/IApiKeyAuthenticator.cs`
- Create: `broker/src/LINKK.Broker/Auth/ApiKeyAuthenticator.cs`
- Test: `broker/tests/LINKK.Broker.Tests/ApiKeyAuthenticatorTests.cs`

**Interfaces:**
- Consumes: `IBrokerStore` (Task 3).
- Produces:
  - `static class ApiKeyHasher { string Hash(string apiKey); }` — SHA-256 hex lowercase.
  - `interface IApiKeyAuthenticator { Task<Licensee?> AuthenticateAsync(string? apiKey, CancellationToken ct); }`
  - `ApiKeyAuthenticator(IBrokerStore store)`.

- [ ] **Step 1: Write the failing tests**

`broker/tests/LINKK.Broker.Tests/ApiKeyAuthenticatorTests.cs`:

```csharp
using LINKK.Broker.Auth;
using LINKK.Broker.Data;
using NSubstitute;

namespace LINKK.Broker.Tests;

public sealed class ApiKeyAuthenticatorTests
{
    [Fact]
    public void Hash_is_stable_lowercase_hex_64_chars()
    {
        var h1 = ApiKeyHasher.Hash("secret");
        var h2 = ApiKeyHasher.Hash("secret");
        h1.Should().Be(h2);
        h1.Should().MatchRegex("^[0-9a-f]{64}$");
    }

    [Fact]
    public async Task Valid_key_returns_licensee()
    {
        var store = Substitute.For<IBrokerStore>();
        var lic = new Licensee(Guid.NewGuid(), "Acme", "active", 0);
        store.FindLicenseeByApiKeyHashAsync(ApiKeyHasher.Hash("k"), Arg.Any<CancellationToken>())
            .Returns(lic);

        var auth = new ApiKeyAuthenticator(store);
        (await auth.AuthenticateAsync("k", default)).Should().Be(lic);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Missing_key_returns_null_without_hitting_store(string? key)
    {
        var store = Substitute.For<IBrokerStore>();
        var auth = new ApiKeyAuthenticator(store);

        (await auth.AuthenticateAsync(key, default)).Should().BeNull();
        await store.DidNotReceiveWithAnyArgs().FindLicenseeByApiKeyHashAsync(default!, default);
    }

    [Fact]
    public async Task Unknown_key_returns_null()
    {
        var store = Substitute.For<IBrokerStore>();
        store.FindLicenseeByApiKeyHashAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((Licensee?)null);

        (await new ApiKeyAuthenticator(store).AuthenticateAsync("x", default)).Should().BeNull();
    }
}
```

- [ ] **Step 2: Run tests to verify they fail**

Run: `cd broker && dotnet test --filter ApiKeyAuthenticatorTests`
Expected: FAIL (types not defined).

- [ ] **Step 3: Implement hasher, interface, authenticator**

`broker/src/LINKK.Broker/Auth/ApiKeyHasher.cs`:

```csharp
using System.Security.Cryptography;
using System.Text;

namespace LINKK.Broker.Auth;

public static class ApiKeyHasher
{
    public static string Hash(string apiKey)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(apiKey));
        return Convert.ToHexStringLower(bytes);
    }
}
```

`broker/src/LINKK.Broker/Auth/IApiKeyAuthenticator.cs`:

```csharp
using LINKK.Broker.Data;

namespace LINKK.Broker.Auth;

public interface IApiKeyAuthenticator
{
    Task<Licensee?> AuthenticateAsync(string? apiKey, CancellationToken ct);
}
```

`broker/src/LINKK.Broker/Auth/ApiKeyAuthenticator.cs`:

```csharp
using LINKK.Broker.Data;

namespace LINKK.Broker.Auth;

public sealed class ApiKeyAuthenticator : IApiKeyAuthenticator
{
    private readonly IBrokerStore _store;
    public ApiKeyAuthenticator(IBrokerStore store) => _store = store;

    public async Task<Licensee?> AuthenticateAsync(string? apiKey, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(apiKey)) return null;
        return await _store.FindLicenseeByApiKeyHashAsync(ApiKeyHasher.Hash(apiKey), ct);
    }
}
```

- [ ] **Step 4: Run tests to verify they pass**

Run: `cd broker && dotnet test --filter ApiKeyAuthenticatorTests`
Expected: PASS (6 tests incl. theory cases).

- [ ] **Step 5: Commit**

```bash
git add broker
git commit -m "feat(broker): API-key authenticator (SHA-256 hash lookup)"
```

---

### Task 5: TokenMinter (per-tenant app-only acquisition + cert abstraction)

**Files:**
- Create: `broker/src/LINKK.Broker/Tokens/MintedToken.cs`
- Create: `broker/src/LINKK.Broker/Tokens/ITokenAcquirer.cs`
- Create: `broker/src/LINKK.Broker/Tokens/MsalTokenAcquirer.cs`
- Create: `broker/src/LINKK.Broker/Tokens/ITokenMinter.cs`
- Create: `broker/src/LINKK.Broker/Tokens/TokenMinter.cs`
- Test: `broker/tests/LINKK.Broker.Tests/TokenMinterTests.cs`

**Interfaces:**
- Consumes: nothing from earlier tasks (pure token logic).
- Produces:
  - `record MintedToken(string AccessToken, DateTimeOffset ExpiresOn)`
  - `interface ITokenAcquirer { Task<MintedToken> AcquireAsync(Guid tenantId, string scope, CancellationToken ct); }` — the thin MSAL boundary (the only untested-by-unit seam; covered by manual/integration).
  - `interface ITokenMinter { Task<MintedToken> MintAsync(Guid tenantId, string spHost, CancellationToken ct); }`
  - `TokenMinter(ITokenAcquirer acquirer)` — builds scope `"{spHost}/.default"`, validates `spHost`.
  - `MsalTokenAcquirer(string publisherAppId, Func<X509Certificate2> certProvider)` — real MSAL adapter.

- [ ] **Step 1: Write the failing tests** (TokenMinter logic, with a faked acquirer)

`broker/tests/LINKK.Broker.Tests/TokenMinterTests.cs`:

```csharp
using LINKK.Broker.Tokens;
using NSubstitute;

namespace LINKK.Broker.Tests;

public sealed class TokenMinterTests
{
    [Fact]
    public async Task Mint_builds_default_scope_from_host_and_passes_tenant()
    {
        var acq = Substitute.For<ITokenAcquirer>();
        var tenant = Guid.NewGuid();
        var expected = new MintedToken("tok", DateTimeOffset.UnixEpoch.AddHours(1));
        acq.AcquireAsync(tenant, "https://contoso.sharepoint.com/.default", Arg.Any<CancellationToken>())
            .Returns(expected);

        var minter = new TokenMinter(acq);
        var result = await minter.MintAsync(tenant, "https://contoso.sharepoint.com", default);

        result.Should().Be(expected);
    }

    [Fact]
    public async Task Mint_trims_trailing_slash_on_host()
    {
        var acq = Substitute.For<ITokenAcquirer>();
        var tenant = Guid.NewGuid();
        acq.AcquireAsync(tenant, "https://c.sharepoint.com/.default", Arg.Any<CancellationToken>())
            .Returns(new MintedToken("t", DateTimeOffset.UnixEpoch));

        await new TokenMinter(acq).MintAsync(tenant, "https://c.sharepoint.com/", default);

        await acq.Received().AcquireAsync(tenant, "https://c.sharepoint.com/.default", Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-a-url")]
    [InlineData("ftp://x")]
    [InlineData("https://x.sharepoint.com/sites/foo")]
    public async Task Mint_rejects_invalid_host(string host)
    {
        var minter = new TokenMinter(Substitute.For<ITokenAcquirer>());
        var act = () => minter.MintAsync(Guid.NewGuid(), host, default);
        await act.Should().ThrowAsync<ArgumentException>();
    }
}
```

> The host must be a bare `scheme://host` (no path) — rejecting a path prevents accidentally scoping a token to a sub-resource and keeps the audit `Resource` clean.

- [ ] **Step 2: Run tests to verify they fail**

Run: `cd broker && dotnet test --filter TokenMinterTests`
Expected: FAIL (types not defined).

- [ ] **Step 3: Implement model + interfaces**

`broker/src/LINKK.Broker/Tokens/MintedToken.cs`:

```csharp
namespace LINKK.Broker.Tokens;

public sealed record MintedToken(string AccessToken, DateTimeOffset ExpiresOn);
```

`broker/src/LINKK.Broker/Tokens/ITokenAcquirer.cs`:

```csharp
namespace LINKK.Broker.Tokens;

/// <summary>Thin MSAL boundary: acquire one app-only token for a tenant + scope.</summary>
public interface ITokenAcquirer
{
    Task<MintedToken> AcquireAsync(Guid tenantId, string scope, CancellationToken ct);
}
```

`broker/src/LINKK.Broker/Tokens/ITokenMinter.cs`:

```csharp
namespace LINKK.Broker.Tokens;

public interface ITokenMinter
{
    Task<MintedToken> MintAsync(Guid tenantId, string spHost, CancellationToken ct);
}
```

- [ ] **Step 4: Implement `TokenMinter`**

`broker/src/LINKK.Broker/Tokens/TokenMinter.cs`:

```csharp
namespace LINKK.Broker.Tokens;

public sealed class TokenMinter : ITokenMinter
{
    private readonly ITokenAcquirer _acquirer;
    public TokenMinter(ITokenAcquirer acquirer) => _acquirer = acquirer;

    public Task<MintedToken> MintAsync(Guid tenantId, string spHost, CancellationToken ct)
    {
        var scope = BuildScope(spHost);
        return _acquirer.AcquireAsync(tenantId, scope, ct);
    }

    private static string BuildScope(string spHost)
    {
        if (string.IsNullOrWhiteSpace(spHost))
            throw new ArgumentException("spHost required", nameof(spHost));

        var trimmed = spHost.TrimEnd('/');
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || uri.AbsolutePath is not ("" or "/"))
        {
            throw new ArgumentException($"spHost must be a bare https host, got '{spHost}'", nameof(spHost));
        }
        return $"{trimmed}/.default";
    }
}
```

- [ ] **Step 5: Implement `MsalTokenAcquirer` (real adapter, not unit-tested)**

`broker/src/LINKK.Broker/Tokens/MsalTokenAcquirer.cs`:

```csharp
using System.Collections.Concurrent;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Identity.Client;

namespace LINKK.Broker.Tokens;

/// <summary>
/// Builds one <see cref="IConfidentialClientApplication"/> per client tenant
/// (authority differs per tenant). MSAL's in-memory app token cache handles
/// per-(authority,scope) caching and refresh, so the broker holds no manual
/// token cache.
/// </summary>
public sealed class MsalTokenAcquirer : ITokenAcquirer
{
    private readonly string _publisherAppId;
    private readonly Func<X509Certificate2> _certProvider;
    private readonly ConcurrentDictionary<Guid, IConfidentialClientApplication> _apps = new();

    public MsalTokenAcquirer(string publisherAppId, Func<X509Certificate2> certProvider)
    {
        _publisherAppId = publisherAppId;
        _certProvider = certProvider;
    }

    public async Task<MintedToken> AcquireAsync(Guid tenantId, string scope, CancellationToken ct)
    {
        var app = _apps.GetOrAdd(tenantId, tid =>
            ConfidentialClientApplicationBuilder.Create(_publisherAppId)
                .WithCertificate(_certProvider(), sendX5C: true)
                .WithAuthority($"https://login.microsoftonline.com/{tid:D}")
                .Build());

        var result = await app.AcquireTokenForClient(new[] { scope })
            .ExecuteAsync(ct)
            .ConfigureAwait(false);

        return new MintedToken(result.AccessToken, result.ExpiresOn);
    }
}
```

- [ ] **Step 6: Run tests to verify they pass**

Run: `cd broker && dotnet test --filter TokenMinterTests`
Expected: PASS (7 tests incl. theory).

- [ ] **Step 7: Commit**

```bash
git add broker
git commit -m "feat(broker): token minter + MSAL app-only acquirer (per-tenant CCA)"
```

---

### Task 6: AuthorizationService (licensee ↔ tenant gate)

**Files:**
- Create: `broker/src/LINKK.Broker/Auth/ITenantAuthorizer.cs`
- Create: `broker/src/LINKK.Broker/Auth/TenantAuthorizer.cs`
- Test: `broker/tests/LINKK.Broker.Tests/TenantAuthorizerTests.cs`

**Interfaces:**
- Consumes: `IBrokerStore` (Task 3).
- Produces:
  - `interface ITenantAuthorizer { Task<bool> IsAuthorizedAsync(Guid licenseeId, Guid tenantId, CancellationToken ct); }`
  - `TenantAuthorizer(IBrokerStore store)`.

- [ ] **Step 1: Write the failing tests**

`broker/tests/LINKK.Broker.Tests/TenantAuthorizerTests.cs`:

```csharp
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
```

- [ ] **Step 2: Run tests to verify they fail**

Run: `cd broker && dotnet test --filter TenantAuthorizerTests`
Expected: FAIL (types not defined).

- [ ] **Step 3: Implement interface + service**

`broker/src/LINKK.Broker/Auth/ITenantAuthorizer.cs`:

```csharp
namespace LINKK.Broker.Auth;

public interface ITenantAuthorizer
{
    Task<bool> IsAuthorizedAsync(Guid licenseeId, Guid tenantId, CancellationToken ct);
}
```

`broker/src/LINKK.Broker/Auth/TenantAuthorizer.cs`:

```csharp
using LINKK.Broker.Data;

namespace LINKK.Broker.Auth;

public sealed class TenantAuthorizer : ITenantAuthorizer
{
    private readonly IBrokerStore _store;
    public TenantAuthorizer(IBrokerStore store) => _store = store;

    public async Task<bool> IsAuthorizedAsync(Guid licenseeId, Guid tenantId, CancellationToken ct)
        => await _store.FindTenantAuthzAsync(licenseeId, tenantId, ct) is not null;
}
```

- [ ] **Step 4: Run tests to verify they pass**

Run: `cd broker && dotnet test --filter TenantAuthorizerTests`
Expected: PASS (2 tests).

- [ ] **Step 5: Commit**

```bash
git add broker
git commit -m "feat(broker): tenant authorizer (licensee<->tenant gate)"
```

---

### Task 7: `/token` endpoint (authn + authz + mint + audit)

**Files:**
- Create: `broker/src/LINKK.Broker/Clock.cs`
- Create: `broker/src/LINKK.Broker/Contracts/TokenContracts.cs`
- Create: `broker/src/LINKK.Broker/Endpoints/TokenEndpoints.cs`
- Modify: `broker/src/LINKK.Broker/Program.cs` (register DI + map endpoint group)
- Test: `broker/tests/LINKK.Broker.Tests/TokenEndpointTests.cs`
- Test helper: `broker/tests/LINKK.Broker.Tests/BrokerAppFactory.cs`

**Interfaces:**
- Consumes: `IApiKeyAuthenticator`, `ITenantAuthorizer`, `ITokenMinter`, `IBrokerStore`, `IClock`.
- Produces:
  - `interface IClock { long NowUnix { get; } }`, `SystemClock`.
  - request `TokenRequest(Guid TenantId, string Resource)`, response `TokenResponse(string AccessToken, DateTimeOffset ExpiresOn)`.
  - `POST /token` with header `X-Api-Key`. Maps: missing/invalid key → 401; unauthorized tenant → 403 `{ "error": "tenant_not_authorized" }`; mint MSAL failure → 502; success → 200 `TokenResponse`.
  - `BrokerAppFactory` — a `WebApplicationFactory<Program>` that swaps in a SQLite store + fake `ITokenAcquirer` + fixed clock, and seeds a licensee/api-key.

- [ ] **Step 1: Implement the clock (needed by tests + endpoint)**

`broker/src/LINKK.Broker/Clock.cs`:

```csharp
namespace LINKK.Broker;

public interface IClock { long NowUnix { get; } }

public sealed class SystemClock : IClock
{
    public long NowUnix => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
}
```

- [ ] **Step 2: Write the test factory**

`broker/tests/LINKK.Broker.Tests/BrokerAppFactory.cs`:

```csharp
using System.Data;
using LINKK.Broker;
using LINKK.Broker.Auth;
using LINKK.Broker.Data;
using LINKK.Broker.Tokens;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace LINKK.Broker.Tests;

/// <summary>
/// Test host: real store over a shared in-memory SQLite db, fake token
/// acquirer, fixed clock, deterministic HMAC key. Seeds one licensee with
/// api key "test-key".
/// </summary>
public sealed class BrokerAppFactory : WebApplicationFactory<Program>
{
    public const string ApiKey = "test-key";
    public Guid LicenseeId { get; } = Guid.NewGuid();
    public ITokenAcquirer Acquirer { get; } = Substitute.For<ITokenAcquirer>();
    public FixedClock Clock { get; } = new();

    private readonly SqliteConnection _keepAlive;
    private readonly string _cs = $"Data Source=brokertest-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";

    public BrokerAppFactory()
    {
        _keepAlive = new SqliteConnection(_cs);
        _keepAlive.Open();
        Schema.EnsureCreated(_keepAlive);
        SeedLicensee();
    }

    private void SeedLicensee()
    {
        var cmd = _keepAlive.CreateCommand();
        cmd.CommandText =
            "INSERT INTO Licensee(Id,Name,Status,CreatedAtUnix) VALUES($id,'Test','active',0);" +
            "INSERT INTO ApiKey(Hash,LicenseeId,CreatedAtUnix) VALUES($h,$id,0);";
        cmd.Parameters.AddWithValue("$id", LicenseeId.ToString());
        cmd.Parameters.AddWithValue("$h", ApiKeyHasher.Hash(ApiKey));
        cmd.ExecuteNonQuery();
    }

    public void Authorize(Guid tenantId, string role = "source")
    {
        var cmd = _keepAlive.CreateCommand();
        cmd.CommandText =
            "INSERT INTO TenantAuthz(LicenseeId,TenantId,Role,ConsentedAtUnix,RevokedAtUnix)" +
            " VALUES($l,$t,$r,0,NULL);";
        cmd.Parameters.AddWithValue("$l", LicenseeId.ToString());
        cmd.Parameters.AddWithValue("$t", tenantId.ToString());
        cmd.Parameters.AddWithValue("$r", role);
        cmd.ExecuteNonQuery();
    }

    protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
    {
        builder.UseSetting("Broker:StateHmacKeyBase64",
            Convert.ToBase64String(new byte[32])); // deterministic test key
        builder.UseSetting("Broker:PublisherAppId", "00000000-0000-0000-0000-000000000001");
        builder.UseSetting("Broker:RedirectUri", "https://broker.test/consent/callback");

        builder.ConfigureServices(services =>
        {
            Replace<IBrokerStore>(services, new SqlBrokerStore(() =>
            {
                IDbConnection c = new SqliteConnection(_cs);
                c.Open();
                return c;
            }));
            Replace<ITokenAcquirer>(services, Acquirer);
            Replace<IClock>(services, Clock);
        });
    }

    private static void Replace<T>(IServiceCollection services, T impl) where T : class
    {
        var d = services.SingleOrDefault(s => s.ServiceType == typeof(T));
        if (d is not null) services.Remove(d);
        services.AddSingleton(impl);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _keepAlive.Dispose();
        base.Dispose(disposing);
    }
}

public sealed class FixedClock : IClock
{
    public long NowUnix { get; set; } = 1_000_000;
}
```

- [ ] **Step 3: Write the failing endpoint tests**

`broker/tests/LINKK.Broker.Tests/TokenEndpointTests.cs`:

```csharp
using System.Net;
using System.Net.Http.Json;
using LINKK.Broker.Contracts;
using LINKK.Broker.Tokens;
using NSubstitute;

namespace LINKK.Broker.Tests;

public sealed class TokenEndpointTests : IClassFixture<BrokerAppFactory>
{
    private readonly BrokerAppFactory _f;
    public TokenEndpointTests(BrokerAppFactory f) => _f = f;

    private HttpClient ClientWithKey(string? key)
    {
        var c = _f.CreateClient();
        if (key is not null) c.DefaultRequestHeaders.Add("X-Api-Key", key);
        return c;
    }

    [Fact]
    public async Task Missing_key_returns_401()
    {
        var resp = await ClientWithKey(null).PostAsJsonAsync("/token",
            new TokenRequest(Guid.NewGuid(), "https://c.sharepoint.com"));
        resp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Unauthorized_tenant_returns_403()
    {
        var resp = await ClientWithKey(BrokerAppFactory.ApiKey).PostAsJsonAsync("/token",
            new TokenRequest(Guid.NewGuid(), "https://c.sharepoint.com"));
        resp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await resp.Content.ReadAsStringAsync()).Should().Contain("tenant_not_authorized");
    }

    [Fact]
    public async Task Authorized_tenant_returns_token()
    {
        var tenant = Guid.NewGuid();
        _f.Authorize(tenant);
        _f.Acquirer.AcquireAsync(tenant, "https://c.sharepoint.com/.default", Arg.Any<CancellationToken>())
            .Returns(new MintedToken("the-token", DateTimeOffset.UnixEpoch.AddHours(1)));

        var resp = await ClientWithKey(BrokerAppFactory.ApiKey).PostAsJsonAsync("/token",
            new TokenRequest(tenant, "https://c.sharepoint.com"));

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await resp.Content.ReadFromJsonAsync<TokenResponse>();
        body!.AccessToken.Should().Be("the-token");
    }

    [Fact]
    public async Task Mint_failure_returns_502()
    {
        var tenant = Guid.NewGuid();
        _f.Authorize(tenant);
        _f.Acquirer.AcquireAsync(tenant, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<MintedToken>(_ => throw new InvalidOperationException("AADSTS700016"));

        var resp = await ClientWithKey(BrokerAppFactory.ApiKey).PostAsJsonAsync("/token",
            new TokenRequest(tenant, "https://c.sharepoint.com"));

        resp.StatusCode.Should().Be(HttpStatusCode.BadGateway);
    }
}
```

- [ ] **Step 4: Run tests to verify they fail**

Run: `cd broker && dotnet test --filter TokenEndpointTests`
Expected: FAIL (contracts/endpoint/DI not present).

- [ ] **Step 5: Implement contracts**

`broker/src/LINKK.Broker/Contracts/TokenContracts.cs`:

```csharp
namespace LINKK.Broker.Contracts;

public sealed record TokenRequest(Guid TenantId, string Resource);
public sealed record TokenResponse(string AccessToken, DateTimeOffset ExpiresOn);
```

- [ ] **Step 6: Implement the endpoint group**

`broker/src/LINKK.Broker/Endpoints/TokenEndpoints.cs`:

```csharp
using LINKK.Broker.Auth;
using LINKK.Broker.Contracts;
using LINKK.Broker.Data;
using LINKK.Broker.Tokens;

namespace LINKK.Broker.Endpoints;

public static class TokenEndpoints
{
    public static void MapTokenEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/token", async (
            TokenRequest req,
            HttpRequest http,
            IApiKeyAuthenticator authn,
            ITenantAuthorizer authz,
            ITokenMinter minter,
            IBrokerStore store,
            IClock clock,
            ILoggerFactory logs,
            CancellationToken ct) =>
        {
            var log = logs.CreateLogger("TokenEndpoint");

            var apiKey = http.Headers["X-Api-Key"].ToString();
            var licensee = await authn.AuthenticateAsync(apiKey, ct);
            if (licensee is null) return Results.Unauthorized();

            if (!await authz.IsAuthorizedAsync(licensee.Id, req.TenantId, ct))
                return Results.Json(new { error = "tenant_not_authorized" }, statusCode: 403);

            MintedToken token;
            try
            {
                token = await minter.MintAsync(req.TenantId, req.Resource, ct);
            }
            catch (ArgumentException ex)
            {
                return Results.Json(new { error = "invalid_resource", detail = ex.Message }, statusCode: 400);
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Mint failed for tenant {Tenant}", req.TenantId);
                return Results.Json(new { error = "mint_failed" }, statusCode: 502);
            }

            await store.AddMintAuditAsync(
                new MintAuditEntry(Guid.NewGuid(), licensee.Id, req.TenantId, req.Resource.TrimEnd('/'), clock.NowUnix),
                ct);

            return Results.Ok(new TokenResponse(token.AccessToken, token.ExpiresOn));
        });
    }
}
```

- [ ] **Step 7: Wire DI + map in `Program.cs`**

Replace `broker/src/LINKK.Broker/Program.cs` with:

```csharp
using System.Data;
using LINKK.Broker;
using LINKK.Broker.Auth;
using LINKK.Broker.Data;
using LINKK.Broker.Endpoints;
using LINKK.Broker.Tokens;
using Microsoft.Data.SqlClient;

var builder = WebApplication.CreateBuilder(args);

var cfg = builder.Configuration;

builder.Services.AddSingleton<IClock, SystemClock>();

// Store — Azure SQL in prod. Connection string "Broker" required outside tests.
builder.Services.AddSingleton<IBrokerStore>(_ =>
{
    var connStr = cfg.GetConnectionString("Broker")
        ?? throw new InvalidOperationException("ConnectionStrings:Broker not configured.");
    return new SqlBrokerStore(() =>
    {
        IDbConnection c = new SqlConnection(connStr);
        c.Open();
        return c;
    });
});

builder.Services.AddSingleton<IApiKeyAuthenticator, ApiKeyAuthenticator>();
builder.Services.AddSingleton<ITenantAuthorizer, TenantAuthorizer>();

// State protector key from config.
builder.Services.AddSingleton<IStateProtector>(_ =>
    new StateProtector(cfg["Broker:StateHmacKeyBase64"]
        ?? throw new InvalidOperationException("Broker:StateHmacKeyBase64 not configured.")));

// Token acquirer — real MSAL adapter; cert provider wired in Task 10.
builder.Services.AddSingleton<ITokenAcquirer>(sp =>
    new MsalTokenAcquirer(
        cfg["Broker:PublisherAppId"] ?? throw new InvalidOperationException("Broker:PublisherAppId not configured."),
        sp.GetRequiredService<ICertificateProvider>().Get));
builder.Services.AddSingleton<ITokenMinter, TokenMinter>();

// Cert provider — Key Vault in prod (Task 10).
builder.Services.AddSingleton<ICertificateProvider, KeyVaultCertificateProvider>();

var app = builder.Build();

app.MapGet("/healthz", () => Results.Text("ok"));
app.MapTokenEndpoints();

app.Run();

public partial class Program { }
```

> This references `ICertificateProvider` / `KeyVaultCertificateProvider` created in Task 10. To keep this task green in isolation, also create the two files now as part of this task (they are listed under Task 10 but the DI line needs them to compile). If implementing strictly task-by-task, create `ICertificateProvider.cs` with the interface and a throwing `KeyVaultCertificateProvider` stub here, then flesh out the Key Vault body in Task 10. The test factory overrides `ITokenAcquirer`, so the stub is never invoked in tests.

`broker/src/LINKK.Broker/Tokens/ICertificateProvider.cs`:

```csharp
using System.Security.Cryptography.X509Certificates;

namespace LINKK.Broker.Tokens;

public interface ICertificateProvider
{
    X509Certificate2 Get();
}
```

`broker/src/LINKK.Broker/Tokens/KeyVaultCertificateProvider.cs` (stub now, real in Task 10):

```csharp
using System.Security.Cryptography.X509Certificates;

namespace LINKK.Broker.Tokens;

public sealed class KeyVaultCertificateProvider : ICertificateProvider
{
    public X509Certificate2 Get()
        => throw new NotImplementedException("Implemented in Task 10 (Key Vault wiring).");
}
```

- [ ] **Step 8: Run tests to verify they pass**

Run: `cd broker && dotnet test --filter TokenEndpointTests`
Expected: PASS (4 tests).

- [ ] **Step 9: Commit**

```bash
git add broker
git commit -m "feat(broker): POST /token endpoint (authn+authz+mint+audit)"
```

---

### Task 8: `/consent/start` + `/consent/callback` endpoints

**Files:**
- Create: `broker/src/LINKK.Broker/Config/BrokerOptions.cs`
- Create: `broker/src/LINKK.Broker/Endpoints/ConsentEndpoints.cs`
- Modify: `broker/src/LINKK.Broker/Program.cs` (bind options, map consent endpoints)
- Test: `broker/tests/LINKK.Broker.Tests/ConsentEndpointTests.cs`

**Interfaces:**
- Consumes: `IApiKeyAuthenticator`, `IStateProtector`, `IBrokerStore`, `IClock`, `BrokerOptions`.
- Produces:
  - `class BrokerOptions { string PublisherAppId; string RedirectUri; string StateHmacKeyBase64; TimeSpan StateMaxAge = 10min; }`
  - `GET /consent/start?role=source|target&host={spHost}` (API key via `X-Api-Key`): validates key + role → builds signed state → 302 redirect to Entra adminconsent URL.
  - `GET /consent/callback?tenant=&admin_consent=&state=`: validates state freshness/signature; on `admin_consent=True` writes `TenantAuthz` and returns 200 HTML; on decline/error returns 400 HTML.

- [ ] **Step 1: Write the failing tests**

`broker/tests/LINKK.Broker.Tests/ConsentEndpointTests.cs`:

```csharp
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
    public async Task Start_rejects_invalid_role()
    {
        var c = NoRedirectClient();
        c.DefaultRequestHeaders.Add("X-Api-Key", BrokerAppFactory.ApiKey);
        var resp = await c.GetAsync("/consent/start?role=bogus&host=https://c.sharepoint.com");
        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Callback_with_valid_state_and_consent_writes_authz()
    {
        // Build a valid state via /consent/start, extract it, then call /callback.
        var c = NoRedirectClient();
        c.DefaultRequestHeaders.Add("X-Api-Key", BrokerAppFactory.ApiKey);
        var start = await c.GetAsync("/consent/start?role=target&host=https://c.sharepoint.com");
        var loc = start.Headers.Location!.ToString();
        var state = System.Web.HttpUtility.ParseQueryString(new Uri(loc).Query)["state"]!;

        var tenant = Guid.NewGuid();
        var cb = await NoRedirectClient().GetAsync(
            $"/consent/callback?tenant={tenant}&admin_consent=True&state={Uri.EscapeDataString(state)}");

        cb.StatusCode.Should().Be(HttpStatusCode.OK);

        var store = (IBrokerStore)_f.Services.GetService(typeof(IBrokerStore))!;
        var authz = await store.FindTenantAuthzAsync(_f.LicenseeId, tenant, default);
        authz.Should().NotBeNull();
        authz!.Role.Should().Be("target");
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
        var state = System.Web.HttpUtility.ParseQueryString(
            new Uri(start.Headers.Location!.ToString()).Query)["state"]!;

        var cb = await NoRedirectClient().GetAsync(
            $"/consent/callback?error=access_denied&state={Uri.EscapeDataString(state)}");
        cb.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }
}
```

> Add `<FrameworkReference Include="Microsoft.AspNetCore.App" />` is implicit via `Sdk.Web` for the API project; the test project uses `System.Web.HttpUtility` from `System.Web.HttpUtility` which is part of the shared framework — if it does not resolve, parse the query manually with `Uri`/`Split`.

- [ ] **Step 2: Run tests to verify they fail**

Run: `cd broker && dotnet test --filter ConsentEndpointTests`
Expected: FAIL (options/endpoints not present).

- [ ] **Step 3: Implement `BrokerOptions`**

`broker/src/LINKK.Broker/Config/BrokerOptions.cs`:

```csharp
namespace LINKK.Broker.Config;

public sealed class BrokerOptions
{
    public string PublisherAppId { get; set; } = "";
    public string RedirectUri { get; set; } = "";
    public string StateHmacKeyBase64 { get; set; } = "";
    public TimeSpan StateMaxAge { get; set; } = TimeSpan.FromMinutes(10);
}
```

- [ ] **Step 4: Implement consent endpoints**

`broker/src/LINKK.Broker/Endpoints/ConsentEndpoints.cs`:

```csharp
using LINKK.Broker.Auth;
using LINKK.Broker.Config;
using LINKK.Broker.Data;
using Microsoft.Extensions.Options;

namespace LINKK.Broker.Endpoints;

public static class ConsentEndpoints
{
    private static readonly string[] ValidRoles = ["source", "target"];

    public static void MapConsentEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/consent/start", async (
            string role,
            string host,
            HttpRequest http,
            IApiKeyAuthenticator authn,
            IStateProtector protector,
            IClock clock,
            IOptions<BrokerOptions> opts,
            CancellationToken ct) =>
        {
            var licensee = await authn.AuthenticateAsync(http.Headers["X-Api-Key"].ToString(), ct);
            if (licensee is null) return Results.Unauthorized();
            if (!ValidRoles.Contains(role)) return Results.BadRequest(new { error = "invalid_role" });
            if (!Uri.TryCreate(host.TrimEnd('/'), UriKind.Absolute, out var hostUri)
                || hostUri.Scheme != Uri.UriSchemeHttps)
                return Results.BadRequest(new { error = "invalid_host" });

            var o = opts.Value;
            var nonce = Guid.NewGuid().ToString("N");
            var state = protector.Protect(new ConsentState(licensee.Id, role, nonce, clock.NowUnix));

            var scope = Uri.EscapeDataString($"{hostUri.GetLeftPart(UriPartial.Authority)}/.default");
            var url =
                "https://login.microsoftonline.com/organizations/v2.0/adminconsent" +
                $"?client_id={Uri.EscapeDataString(o.PublisherAppId)}" +
                $"&redirect_uri={Uri.EscapeDataString(o.RedirectUri)}" +
                $"&scope={scope}" +
                $"&state={Uri.EscapeDataString(state)}";

            return Results.Redirect(url);
        });

        app.MapGet("/consent/callback", async (
            HttpRequest http,
            IStateProtector protector,
            IBrokerStore store,
            IClock clock,
            IOptions<BrokerOptions> opts,
            CancellationToken ct) =>
        {
            var q = http.Query;
            var state = q["state"].ToString();
            var adminConsent = q["admin_consent"].ToString();
            var tenant = q["tenant"].ToString();
            var error = q["error"].ToString();

            if (!protector.TryUnprotect(state, opts.Value.StateMaxAge, clock.NowUnix, out var parsed)
                || parsed is null)
                return Results.Content(Html("Échec : state invalide ou expiré."), "text/html", null, 400);

            if (!string.IsNullOrEmpty(error) || !string.Equals(adminConsent, "True", StringComparison.OrdinalIgnoreCase))
                return Results.Content(Html($"Consentement refusé ou annulé ({error})."), "text/html", null, 400);

            if (!Guid.TryParse(tenant, out var tenantId))
                return Results.Content(Html("Échec : tenant manquant."), "text/html", null, 400);

            await store.UpsertTenantAuthzAsync(parsed.LicenseeId, tenantId, parsed.Role, clock.NowUnix, ct);
            return Results.Content(Html($"Tenant {tenantId} autorisé. Vous pouvez fermer cette fenêtre."), "text/html");
        });
    }

    private static string Html(string body)
        => $"<!doctype html><html><body style='font-family:sans-serif'><p>{body}</p></body></html>";
}
```

- [ ] **Step 5: Bind options + map consent in `Program.cs`**

In `broker/src/LINKK.Broker/Program.cs`, after the existing `AddSingleton<IClock,...>` line add:

```csharp
builder.Services.Configure<LINKK.Broker.Config.BrokerOptions>(cfg.GetSection("Broker"));
```

And after `app.MapTokenEndpoints();` add:

```csharp
app.MapConsentEndpoints();
```

Add `using LINKK.Broker.Config;` is not required (fully-qualified above), but add `app.MapConsentEndpoints();` needs `using LINKK.Broker.Endpoints;` which is already present from Task 7.

- [ ] **Step 6: Run tests to verify they pass**

Run: `cd broker && dotnet test --filter ConsentEndpointTests`
Expected: PASS (6 tests).

- [ ] **Step 7: Commit**

```bash
git add broker
git commit -m "feat(broker): admin-consent start + callback endpoints"
```

---

### Task 9: `/tenants` list + `DELETE /tenants/{id}` (revoke)

**Files:**
- Create: `broker/src/LINKK.Broker/Contracts/TenantContracts.cs`
- Create: `broker/src/LINKK.Broker/Endpoints/TenantEndpoints.cs`
- Modify: `broker/src/LINKK.Broker/Program.cs` (map tenant endpoints)
- Test: `broker/tests/LINKK.Broker.Tests/TenantEndpointTests.cs`

**Interfaces:**
- Consumes: `IApiKeyAuthenticator`, `IBrokerStore`, `IClock`.
- Produces:
  - `record TenantInfo(Guid TenantId, string Role, long ConsentedAtUnix)`
  - `GET /tenants` (X-Api-Key) → 200 `TenantInfo[]` for the licensee; 401 if no key.
  - `DELETE /tenants/{id}` (X-Api-Key) → 204; 401 if no key.

- [ ] **Step 1: Write the failing tests**

`broker/tests/LINKK.Broker.Tests/TenantEndpointTests.cs`:

```csharp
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
```

- [ ] **Step 2: Run tests to verify they fail**

Run: `cd broker && dotnet test --filter TenantEndpointTests`
Expected: FAIL (contracts/endpoints not present).

- [ ] **Step 3: Implement contracts**

`broker/src/LINKK.Broker/Contracts/TenantContracts.cs`:

```csharp
namespace LINKK.Broker.Contracts;

public sealed record TenantInfo(Guid TenantId, string Role, long ConsentedAtUnix);
```

- [ ] **Step 4: Implement endpoints**

`broker/src/LINKK.Broker/Endpoints/TenantEndpoints.cs`:

```csharp
using LINKK.Broker.Auth;
using LINKK.Broker.Contracts;
using LINKK.Broker.Data;

namespace LINKK.Broker.Endpoints;

public static class TenantEndpoints
{
    public static void MapTenantEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/tenants", async (
            HttpRequest http, IApiKeyAuthenticator authn, IBrokerStore store, CancellationToken ct) =>
        {
            var licensee = await authn.AuthenticateAsync(http.Headers["X-Api-Key"].ToString(), ct);
            if (licensee is null) return Results.Unauthorized();

            var rows = await store.ListTenantAuthzAsync(licensee.Id, ct);
            var infos = rows.Select(r => new TenantInfo(r.TenantId, r.Role, r.ConsentedAtUnix)).ToArray();
            return Results.Ok(infos);
        });

        app.MapDelete("/tenants/{id:guid}", async (
            Guid id, HttpRequest http, IApiKeyAuthenticator authn, IBrokerStore store, IClock clock, CancellationToken ct) =>
        {
            var licensee = await authn.AuthenticateAsync(http.Headers["X-Api-Key"].ToString(), ct);
            if (licensee is null) return Results.Unauthorized();

            await store.RevokeTenantAuthzAsync(licensee.Id, id, clock.NowUnix, ct);
            return Results.NoContent();
        });
    }
}
```

- [ ] **Step 5: Map in `Program.cs`**

After `app.MapConsentEndpoints();` add:

```csharp
app.MapTenantEndpoints();
```

- [ ] **Step 6: Run tests to verify they pass**

Run: `cd broker && dotnet test --filter TenantEndpointTests`
Expected: PASS (3 tests).

- [ ] **Step 7: Commit**

```bash
git add broker
git commit -m "feat(broker): GET /tenants + DELETE /tenants/{id} (revoke)"
```

---

### Task 10: Key Vault certificate provider + production config + README

**Files:**
- Modify: `broker/src/LINKK.Broker/Tokens/KeyVaultCertificateProvider.cs` (real implementation)
- Create: `broker/src/LINKK.Broker/Config/KeyVaultOptions.cs`
- Modify: `broker/src/LINKK.Broker/Program.cs` (bind KeyVaultOptions)
- Create: `broker/src/LINKK.Broker/appsettings.json`
- Create: `broker/README.md`
- Test: `broker/tests/LINKK.Broker.Tests/KeyVaultCertificateProviderTests.cs`

**Interfaces:**
- Consumes: `Azure.Identity`, `Azure.Security.KeyVault.Certificates`, `Azure.Security.KeyVault.Secrets`.
- Produces:
  - `class KeyVaultOptions { string VaultUri; string CertificateName; }`
  - `KeyVaultCertificateProvider(IOptions<KeyVaultOptions>)` — loads the cert WITH private key (downloads the backing secret, which contains the PFX) using `DefaultAzureCredential`, caches it in memory.

- [ ] **Step 1: Write the failing test (construction + caching contract)**

Because hitting real Key Vault in a unit test is not possible, test the in-memory caching contract by extracting the cache into a protected seam: `KeyVaultCertificateProvider` takes an injectable `Func<X509Certificate2> loader` internally. Test that `Get()` calls the loader once and caches.

`broker/tests/LINKK.Broker.Tests/KeyVaultCertificateProviderTests.cs`:

```csharp
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using LINKK.Broker.Tokens;

namespace LINKK.Broker.Tests;

public sealed class KeyVaultCertificateProviderTests
{
    private static X509Certificate2 SelfSigned()
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return req.CreateSelfSigned(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1));
    }

    [Fact]
    public void Get_loads_once_and_caches()
    {
        var cert = SelfSigned();
        var calls = 0;
        var provider = KeyVaultCertificateProvider.ForTesting(() => { calls++; return cert; });

        provider.Get().Should().BeSameAs(cert);
        provider.Get().Should().BeSameAs(cert);
        calls.Should().Be(1);
    }
}
```

- [ ] **Step 2: Run test to verify it fails**

Run: `cd broker && dotnet test --filter KeyVaultCertificateProviderTests`
Expected: FAIL (`ForTesting` not defined; `Get` throws NotImplemented).

- [ ] **Step 3: Implement `KeyVaultOptions`**

`broker/src/LINKK.Broker/Config/KeyVaultOptions.cs`:

```csharp
namespace LINKK.Broker.Config;

public sealed class KeyVaultOptions
{
    public string VaultUri { get; set; } = "";
    public string CertificateName { get; set; } = "";
}
```

- [ ] **Step 4: Implement the real provider**

Replace `broker/src/LINKK.Broker/Tokens/KeyVaultCertificateProvider.cs`:

```csharp
using System.Security.Cryptography.X509Certificates;
using Azure.Identity;
using Azure.Security.KeyVault.Secrets;
using LINKK.Broker.Config;
using Microsoft.Extensions.Options;

namespace LINKK.Broker.Tokens;

public sealed class KeyVaultCertificateProvider : ICertificateProvider
{
    private readonly Func<X509Certificate2> _loader;
    private readonly Lazy<X509Certificate2> _cached;

    public KeyVaultCertificateProvider(IOptions<KeyVaultOptions> options)
        : this(() => LoadFromKeyVault(options.Value)) { }

    private KeyVaultCertificateProvider(Func<X509Certificate2> loader)
    {
        _loader = loader;
        _cached = new Lazy<X509Certificate2>(() => _loader());
    }

    public static KeyVaultCertificateProvider ForTesting(Func<X509Certificate2> loader) => new(loader);

    public X509Certificate2 Get() => _cached.Value;

    // The cert's private key lives in the Key Vault *secret* backing the
    // certificate (PFX, base64). Downloading the secret yields a cert WITH
    // private key — required for MSAL client assertions.
    private static X509Certificate2 LoadFromKeyVault(KeyVaultOptions o)
    {
        var secrets = new SecretClient(new Uri(o.VaultUri), new DefaultAzureCredential());
        KeyVaultSecret secret = secrets.GetSecret(o.CertificateName);
        var pfxBytes = Convert.FromBase64String(secret.Value);
        return X509CertificateLoader.LoadPkcs12(
            pfxBytes, password: null,
            keyStorageFlags: X509KeyStorageFlags.EphemeralKeySet);
    }
}
```

> `X509CertificateLoader.LoadPkcs12` is the .NET 9+ replacement for the obsolete `new X509Certificate2(bytes)`. On Linux App Service use `MachineKeySet`/`EphemeralKeySet` as appropriate; `EphemeralKeySet` avoids writing key material to disk.

- [ ] **Step 5: Bind `KeyVaultOptions` in `Program.cs`**

After the `Configure<BrokerOptions>` line add:

```csharp
builder.Services.Configure<LINKK.Broker.Config.KeyVaultOptions>(cfg.GetSection("KeyVault"));
```

- [ ] **Step 6: Create `appsettings.json` (config shape, no secrets)**

`broker/src/LINKK.Broker/appsettings.json`:

```json
{
  "Logging": { "LogLevel": { "Default": "Information", "Microsoft.AspNetCore": "Warning" } },
  "AllowedHosts": "*",
  "ConnectionStrings": {
    "Broker": ""
  },
  "Broker": {
    "PublisherAppId": "",
    "RedirectUri": "https://YOUR-BROKER-HOST/consent/callback",
    "StateHmacKeyBase64": "",
    "StateMaxAge": "00:10:00"
  },
  "KeyVault": {
    "VaultUri": "https://YOUR-VAULT.vault.azure.net/",
    "CertificateName": "linkk-publisher-cert"
  }
}
```

> Secrets (`ConnectionStrings:Broker`, `Broker:StateHmacKeyBase64`) come from App Service configuration / Key Vault references at deploy time, never committed.

- [ ] **Step 7: Create `broker/README.md`**

`broker/README.md`:

```markdown
# LINKK Broker

Token broker for LINKK's app-only multi-tenant auth (Slice 1).

## Run locally
```
cd broker
dotnet run --project src/LINKK.Broker
```
Requires config: `ConnectionStrings:Broker` (Azure SQL or local SQL), `Broker:PublisherAppId`,
`Broker:RedirectUri`, `Broker:StateHmacKeyBase64` (32 random bytes, base64), `KeyVault:VaultUri`,
`KeyVault:CertificateName`. Use user-secrets locally:
```
dotnet user-secrets set "Broker:StateHmacKeyBase64" "$(openssl rand -base64 32)"
```

## Publisher app registration (one-time, editor tenant)
- Multi-tenant (`signInAudience = AzureADMultipleOrgs`).
- API permissions (application): SharePoint `Sites.FullControl.All`, Graph `Sites.Read.All`.
- Upload the public cert; keep the PFX in Key Vault as a secret named `KeyVault:CertificateName`.
- Redirect URI (web): `{RedirectUri}`.
- Recommended: publisher verification (MPN) to avoid the "unverified publisher" consent screen.

## Endpoints
- `GET /healthz`
- `GET /consent/start?role=source|target&host={spHost}` (header `X-Api-Key`) → 302 to admin consent
- `GET /consent/callback` → writes tenant authorization
- `POST /token` (header `X-Api-Key`, body `{tenantId, resource}`) → `{accessToken, expiresOn}`
- `GET /tenants` (header `X-Api-Key`)
- `DELETE /tenants/{id}` (header `X-Api-Key`)

## DB bootstrap
`Schema.EnsureCreated` runs the idempotent DDL. Seed a licensee + API key manually:
```sql
INSERT INTO Licensee(Id,Name,Status,CreatedAtUnix) VALUES ('<guid>','Acme','active', 0);
INSERT INTO ApiKey(Hash,LicenseeId,CreatedAtUnix) VALUES ('<sha256-hex-of-key>','<guid>', 0);
```
```

- [ ] **Step 8: Run the full test suite**

Run: `cd broker && dotnet test`
Expected: PASS (all tasks' tests green).

- [ ] **Step 9: Commit**

```bash
git add broker
git commit -m "feat(broker): Key Vault cert provider + prod config + README"
```

---

## Self-Review

**Spec coverage (spec §4 endpoints, §6 data model, §7 errors, §8 tests):**
- §4 `/consent/start` + `/consent/callback` → Task 8. `/tenants` + `DELETE` → Task 9. `/token` → Task 7. ✓
- §6 data model (Licensee, ApiKey, TenantAuthz, MintAudit) → Task 3. ✓
- §7 errors: tenant_not_authorized 403 → Task 7; cert/KeyVault down → 503 not explicitly returned, but mint failure → 502 (Task 7) and missing config throws at startup; apiKey invalid → 401 (Tasks 7/8/9); AADSTS at mint → 502 (Task 7). **Gap closed:** 503-vs-502 distinction is acceptable for slice 1 — both are server-side mint failures; documented as 502 `mint_failed`.
- §8 tests: broker unit (state, authz, mint, AADSTS mapping) → Tasks 2,5,6,7; integration via WebApplicationFactory → Tasks 7,8,9. ✓
- Cross-tenant authz gate (spec §1 security) → Tasks 6 + 7. ✓
- Signed state ties consent to licensee (spec §3) → Tasks 2 + 8. ✓

**Out of scope confirmed absent:** licensing UI, billing, Power Platform, Sites.Selected, full proxy. ✓

**Placeholder scan:** `KeyVaultCertificateProvider` is a throwing stub after Task 7 but becomes real in Task 10 (noted explicitly, and never invoked in tests because the factory overrides `ITokenAcquirer`). No other placeholders.

**Type consistency:** `IBrokerStore` signatures identical across Tasks 3/4/6/7/8/9. `MintedToken`/`ITokenAcquirer`/`ITokenMinter` consistent Tasks 5/7. `IClock.NowUnix` consistent Tasks 7/8/9. `ConsentState` fields consistent Tasks 2/8. ✓

**Note for Plan 2 (desktop):** the desktop will consume `POST /token` (`TokenRequest`/`TokenResponse`), `GET /consent/start`, `GET /tenants`. Contract is frozen by this plan.
