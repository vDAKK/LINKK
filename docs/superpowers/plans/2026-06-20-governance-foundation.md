# Governance Foundation (Tenant-Crawl) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Build the tenant-crawl foundation for the governance suite — app-only Graph token via the broker, tenant-wide enumeration of all sites + M365 groups, a dedicated snapshot datastore (`linkk-audit.db`), a scan-orchestration pipeline, and a minimal "Gouvernance" UI.

**Architecture:** A new `App.Workers.Governance` project holds an `ITenantCrawler` (Graph-backed, behind testable gateway seams) and an `IAuditScanService` pipeline that persists each scan as a snapshot via `IAuditStore` into a separate `linkk-audit.db`. The desktop obtains an app-only Graph token from the broker (extended to mint the Graph resource) and exposes a "Gouvernance" scan screen.

**Tech Stack:** .NET 10, C#, Microsoft.Graph 5.56.0 (Kiota SDK), Dapper + Microsoft.Data.Sqlite, xUnit + FluentAssertions + NSubstitute, Avalonia 12 + CommunityToolkit.Mvvm, ASP.NET minimal APIs (broker).

## Global Constraints

- Target `net10.0`; non-test projects `TreatWarningsAsErrors=true` — warning-clean.
- Central Package Management (`Directory.Packages.props`); reference packages without inline versions. `Microsoft.Graph` is 5.56.0 (already central). No new packages.
- Nullable + ImplicitUsings. English code/comments; French UI copy.
- SQLite GUIDs as TEXT (`Guid.ToString("D")`); timestamps ISO `"O"` UTC — match `SqliteJobStore`.
- The governance snapshot DB is a SEPARATE file `linkk-audit.db` (`%LocalAppData%/LINKK/linkk-audit.db`), distinct from migration `linkk.db`.
- Broker endpoints authenticate via `X-Api-Key`. The Graph resource literal is `https://graph.microsoft.com`; the minter must accept it and valid SP hosts, and reject any other resource.
- New nav group is **"Gouvernance"** (distinct from existing "Pilotage" Audit/AuditTrail views).
- Read-only: no write/remediation calls to Graph/SharePoint.

---

## File Structure

**Create (production):**
- `src/App.Workers.Governance/App.Workers.Governance.csproj` — new worker project.
- `src/App.Workers.Governance/Crawl/TenantCatalog.cs` — `TenantCatalog`, `AuditSite`, `AuditGroup`, `CrawlProgress` records.
- `src/App.Workers.Governance/Crawl/ITenantCrawler.cs` + `TenantCrawler.cs` — crawler over gateway seams.
- `src/App.Workers.Governance/Crawl/IGraphGateways.cs` — `IGraphSitesGateway`/`IGraphGroupsGateway` seam DTOs + interfaces.
- `src/App.Workers.Governance/Crawl/GraphGateways.cs` — real `GraphServiceClient`-backed gateways.
- `src/App.Workers.Governance/Scan/IAuditScanService.cs` + `AuditScanService.cs` + `AuditScanScope.cs`.
- `src/App.Workers.Governance/Store/IAuditStore.cs` + `AuditStore.cs` + `AuditScanRecord.cs`.
- `src/App.Infrastructure/Governance/IAuditSqliteConnectionFactory.cs` + `AuditSqliteConnectionFactory.cs` + `AuditDbSchema.cs`.
- `src/App.Infrastructure/Governance/IGraphTokenProvider.cs` + `BrokerGraphTokenProvider.cs` + `IGraphClientFactory.cs` + `GraphClientFactory.cs`.
- `src/App.Desktop/ViewModels/GovernanceViewModel.cs`, `src/App.Desktop/Views/GovernanceView.axaml` (+ `.axaml.cs`).
- `tests/App.Workers.Governance.Tests/App.Workers.Governance.Tests.csproj` + test files.

**Modify:**
- `broker/src/LINKK.Broker/Tokens/TokenMinter.cs` — accept the Graph resource.
- `broker/tests/LINKK.Broker.Tests/` — minter/endpoint test for the Graph scope.
- `src/App.Infrastructure/Broker/IBrokerClient.cs` + `BrokerClient.cs` — a Graph-resource token helper (or reuse `GetTokenAsync` with the Graph resource).
- `src/App.Infrastructure/InfrastructureServiceCollectionExtensions.cs` + `src/App.Desktop/AppHost.cs` — DI.
- `src/App.Desktop/ViewModels/ShellViewModel.cs` — "Gouvernance" nav + `GovernanceViewModel`.
- `LINKK.sln` — add the two new projects.

---

## Task 1: Broker mints the Graph resource

**Files:**
- Modify: `broker/src/LINKK.Broker/Tokens/TokenMinter.cs`
- Test: `broker/tests/LINKK.Broker.Tests/TokenMinterScopeTests.cs`

**Interfaces:**
- Produces: `TokenMinter.MintAsync(tenantId, resource, ct)` builds scope `https://graph.microsoft.com/.default` when `resource == "https://graph.microsoft.com"` (with/without trailing slash), keeps `{spHost}/.default` for valid SP hosts, and throws `ArgumentException` for any other resource.

- [ ] **Step 1: Write the failing test**

Read `TokenMinter.cs` + an existing broker unit test for style. Create `broker/tests/LINKK.Broker.Tests/TokenMinterScopeTests.cs`:

```csharp
using LINKK.Broker.Tokens;
using NSubstitute;

namespace LINKK.Broker.Tests;

public sealed class TokenMinterScopeTests
{
    private static (TokenMinter minter, ITokenAcquirer acq) Make()
    {
        var acq = Substitute.For<ITokenAcquirer>();
        acq.AcquireAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
           .Returns(new MintedToken("tok", DateTimeOffset.UnixEpoch));
        return (new TokenMinter(acq), acq);
    }

    [Fact]
    public async Task Mints_graph_default_scope_for_graph_resource()
    {
        var (m, acq) = Make();
        await m.MintAsync(Guid.NewGuid(), "https://graph.microsoft.com", default);
        await acq.Received().AcquireAsync(Arg.Any<Guid>(), "https://graph.microsoft.com/.default", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Mints_sp_host_default_scope()
    {
        var (m, acq) = Make();
        await m.MintAsync(Guid.NewGuid(), "https://contoso.sharepoint.com", default);
        await acq.Received().AcquireAsync(Arg.Any<Guid>(), "https://contoso.sharepoint.com/.default", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Rejects_arbitrary_resource()
    {
        var (m, _) = Make();
        await Assert.ThrowsAsync<ArgumentException>(() => m.MintAsync(Guid.NewGuid(), "https://evil.example.com/path", default));
    }
}
```

> Confirm `MintedToken`'s constructor shape + `ITokenAcquirer.AcquireAsync` signature from the broker source before running; adjust the substitute if they differ.

- [ ] **Step 2: Run to verify it fails**

Run: `dotnet test broker/tests/LINKK.Broker.Tests --filter TokenMinterScopeTests`
Expected: FAIL — graph resource currently rejected by `BuildScope`.

- [ ] **Step 3: Extend BuildScope**

In `TokenMinter.cs`, change `BuildScope` to special-case the Graph host before the SP-host validation:

```csharp
    private const string GraphResource = "https://graph.microsoft.com";

    private static string BuildScope(string resource)
    {
        if (string.IsNullOrWhiteSpace(resource))
            throw new ArgumentException("resource required", nameof(resource));

        var trimmed = resource.TrimEnd('/');

        if (string.Equals(trimmed, GraphResource, StringComparison.OrdinalIgnoreCase))
            return $"{GraphResource}/.default";

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || uri.AbsolutePath is not ("" or "/"))
        {
            throw new ArgumentException($"resource must be the Graph host or a bare https SP host, got '{resource}'", nameof(resource));
        }
        return $"{trimmed}/.default";
    }
```

Rename the `MintAsync` parameter `spHost`→`resource` for clarity (keep the method signature `MintAsync(Guid tenantId, string resource, CancellationToken ct)` — the `/token` endpoint already passes `req.Resource`).

- [ ] **Step 4: Run to verify it passes**

Run: `dotnet test broker/tests/LINKK.Broker.Tests --filter TokenMinterScopeTests`
Expected: PASS (3). Also run the full broker suite to confirm no regression: `dotnet test broker/tests/LINKK.Broker.Tests`.

- [ ] **Step 5: Commit**

```bash
git add broker/src/LINKK.Broker/Tokens/TokenMinter.cs broker/tests/LINKK.Broker.Tests/TokenMinterScopeTests.cs
git commit -m "feat(broker): mint app-only Graph token resource"
```

---

## Task 2: New governance worker project + catalog records + gateway seam

**Files:**
- Create: `src/App.Workers.Governance/App.Workers.Governance.csproj`
- Create: `src/App.Workers.Governance/Crawl/TenantCatalog.cs`
- Create: `src/App.Workers.Governance/Crawl/IGraphGateways.cs`
- Create: `tests/App.Workers.Governance.Tests/App.Workers.Governance.Tests.csproj`
- Create: `tests/App.Workers.Governance.Tests/CatalogRecordsTests.cs`
- Modify: `LINKK.sln`

**Interfaces:**
- Produces: the records from spec Component 2 (`TenantCatalog`, `AuditSite`, `AuditGroup`, `CrawlProgress`); plus the gateway seam:
  ```csharp
  public sealed record GraphSiteDto(string SiteId, string Url, string Title, string? Template,
      DateTimeOffset? CreatedAt, long? StorageUsedBytes, string? GroupId, bool IsTeamsConnected);
  public sealed record GraphGroupDto(string GroupId, string DisplayName, IReadOnlyList<string> GroupTypes,
      bool SecurityEnabled, string? Visibility, int? MemberCount, int? OwnerCount, DateTimeOffset? CreatedAt,
      IReadOnlyList<string> ResourceProvisioningOptions);
  public interface IGraphSitesGateway { IAsyncEnumerable<GraphSiteDto> GetAllSitesAsync(CancellationToken ct); }
  public interface IGraphGroupsGateway { IAsyncEnumerable<GraphGroupDto> GetGroupsAsync(CancellationToken ct); }
  ```

- [ ] **Step 1: Create the worker project**

Create `src/App.Workers.Governance/App.Workers.Governance.csproj` mirroring `src/App.Workers.Discovery/App.Workers.Discovery.csproj` (read it; copy SDK/PropertyGroup and its ProjectReferences — it references `App.Domain`, `App.Application`, `App.Infrastructure`, plus `Microsoft.Graph` + PnP package refs). Keep only what this project needs: references to `App.Domain`, `App.Application`, `App.Infrastructure`, and `<PackageReference Include="Microsoft.Graph" />`. Create `tests/App.Workers.Governance.Tests/App.Workers.Governance.Tests.csproj` mirroring `tests/App.Workers.Discovery.Tests/App.Workers.Discovery.Tests.csproj`, referencing `App.Workers.Governance`. Add both to the solution:
`dotnet sln LINKK.sln add src/App.Workers.Governance/App.Workers.Governance.csproj tests/App.Workers.Governance.Tests/App.Workers.Governance.Tests.csproj`.

- [ ] **Step 2: Write the failing test**

Create `tests/App.Workers.Governance.Tests/CatalogRecordsTests.cs`:

```csharp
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
```

- [ ] **Step 3: Run to verify it fails**

Run: `dotnet test tests/App.Workers.Governance.Tests`
Expected: FAIL — records don't exist.

- [ ] **Step 4: Create the records + gateway seam**

Create `src/App.Workers.Governance/Crawl/TenantCatalog.cs` with the records exactly as in the spec's Component 2 (`TenantCatalog`, `AuditSite`, `AuditGroup`, `CrawlProgress`). Create `src/App.Workers.Governance/Crawl/IGraphGateways.cs` with the `GraphSiteDto`/`GraphGroupDto` records + `IGraphSitesGateway`/`IGraphGroupsGateway` interfaces from the Interfaces block above. Namespace `LINKK.Workers.Governance.Crawl`.

- [ ] **Step 5: Run to verify it passes**

Run: `dotnet test tests/App.Workers.Governance.Tests`
Expected: PASS.

- [ ] **Step 6: Commit**

```bash
git add src/App.Workers.Governance/ tests/App.Workers.Governance.Tests/ LINKK.sln
git commit -m "feat(governance): worker project + tenant catalog records + gateway seam"
```

---

## Task 3: TenantCrawler (paging, mapping, classification)

**Files:**
- Create: `src/App.Workers.Governance/Crawl/ITenantCrawler.cs` + `TenantCrawler.cs`
- Test: `tests/App.Workers.Governance.Tests/TenantCrawlerTests.cs`

**Interfaces:**
- Consumes: `IGraphSitesGateway`, `IGraphGroupsGateway`, `TenantCatalog`/`AuditSite`/`AuditGroup`/`CrawlProgress`.
- Produces: `interface ITenantCrawler { Task<TenantCatalog> EnumerateAsync(TenantConnection connection, IProgress<CrawlProgress>? progress, CancellationToken ct); }` and `TenantCrawler(IGraphSitesGateway sites, IGraphGroupsGateway groups, ILogger<TenantCrawler> logger)`.

- [ ] **Step 1: Write the failing tests**

Create `tests/App.Workers.Governance.Tests/TenantCrawlerTests.cs`:

```csharp
using LINKK.Domain;
using LINKK.Workers.Governance.Crawl;
using Microsoft.Extensions.Logging.Abstractions;

namespace LINKK.Workers.Governance.Tests;

public sealed class TenantCrawlerTests
{
    private sealed class StubSites(IReadOnlyList<GraphSiteDto> items) : IGraphSitesGateway
    {
        public async IAsyncEnumerable<GraphSiteDto> GetAllSitesAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        { foreach (var i in items) { yield return i; await Task.Yield(); } }
    }
    private sealed class StubGroups(IReadOnlyList<GraphGroupDto> items) : IGraphGroupsGateway
    {
        public async IAsyncEnumerable<GraphGroupDto> GetGroupsAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        { foreach (var i in items) { yield return i; await Task.Yield(); } }
    }

    private static TenantConnection Conn() => new()
    {
        TenantId = Guid.NewGuid(), TenantDomain = "contoso.onmicrosoft.com",
        SiteUrl = new Uri("https://contoso.sharepoint.com"), AppClientId = Guid.NewGuid().ToString(),
    };

    private static GraphSiteDto Site(string id) => new(id, $"https://x/sites/{id}", id, "GROUP#0",
        DateTimeOffset.UnixEpoch, 1024, null, false);

    [Fact]
    public async Task Aggregates_sites_across_pages_and_maps_fields()
    {
        var crawler = new TenantCrawler(new StubSites([Site("a"), Site("b"), Site("c")]),
            new StubGroups([]), NullLogger<TenantCrawler>.Instance);

        var cat = await crawler.EnumerateAsync(Conn(), null, default);

        cat.Sites.Should().HaveCount(3);
        cat.Sites[0].Url.Should().Be("https://x/sites/a");
        cat.Sites[0].StorageUsedBytes.Should().Be(1024);
    }

    [Theory]
    [InlineData(new[] { "Unified" }, false, new string[0], "Unified")]
    [InlineData(new string[0], true, new string[0], "Security")]
    [InlineData(new[] { "Unified" }, false, new[] { "Team" }, "Team")]
    public async Task Classifies_group_type(string[] groupTypes, bool securityEnabled, string[] provisioning, string expected)
    {
        var g = new GraphGroupDto("g", "G", groupTypes, securityEnabled, "Private", 5, 1, DateTimeOffset.UnixEpoch, provisioning);
        var crawler = new TenantCrawler(new StubSites([]), new StubGroups([g]), NullLogger<TenantCrawler>.Instance);

        var cat = await crawler.EnumerateAsync(Conn(), null, default);

        cat.Groups.Should().ContainSingle().Which.GroupType.Should().Be(expected);
    }

    [Fact]
    public async Task Reports_progress_per_phase()
    {
        var seen = new List<string>();
        var progress = new Progress<CrawlProgress>(p => seen.Add(p.Phase));
        var crawler = new TenantCrawler(new StubSites([Site("a")]),
            new StubGroups([new GraphGroupDto("g", "G", ["Unified"], false, "Public", 1, 1, null, [])]),
            NullLogger<TenantCrawler>.Instance);

        await crawler.EnumerateAsync(Conn(), progress, default);
        // progress is delivered asynchronously; allow the synchronization context to drain
        await Task.Delay(50);

        seen.Should().Contain("Sites");
        seen.Should().Contain("Groupes");
    }
}
```

> Confirm `TenantConnection`'s real required members (`TenantId`, `TenantDomain`, `SiteUrl` as `Uri`, `AppClientId`) before running; the prior governance/migration code used exactly these.

- [ ] **Step 2: Run to verify it fails**

Run: `dotnet test tests/App.Workers.Governance.Tests --filter TenantCrawlerTests`
Expected: FAIL — `ITenantCrawler`/`TenantCrawler` missing.

- [ ] **Step 3: Implement the crawler**

Create `src/App.Workers.Governance/Crawl/ITenantCrawler.cs` (interface as above) and `TenantCrawler.cs`:

```csharp
using LINKK.Domain;
using Microsoft.Extensions.Logging;

namespace LINKK.Workers.Governance.Crawl;

public sealed class TenantCrawler : ITenantCrawler
{
    private readonly IGraphSitesGateway _sites;
    private readonly IGraphGroupsGateway _groups;
    private readonly ILogger<TenantCrawler> _logger;

    public TenantCrawler(IGraphSitesGateway sites, IGraphGroupsGateway groups, ILogger<TenantCrawler> logger)
    {
        _sites = sites;
        _groups = groups;
        _logger = logger;
    }

    public async Task<TenantCatalog> EnumerateAsync(
        TenantConnection connection, IProgress<CrawlProgress>? progress, CancellationToken ct)
    {
        var sites = new List<AuditSite>();
        await foreach (var s in _sites.GetAllSitesAsync(ct).ConfigureAwait(false))
        {
            sites.Add(new AuditSite
            {
                SiteId = s.SiteId, Url = s.Url, Title = s.Title, Template = s.Template,
                CreatedAt = s.CreatedAt, StorageUsedBytes = s.StorageUsedBytes,
                GroupId = s.GroupId, IsTeamsConnected = s.IsTeamsConnected,
            });
            progress?.Report(new CrawlProgress { Phase = "Sites", Done = sites.Count, Current = s.Title });
        }

        var groups = new List<AuditGroup>();
        await foreach (var g in _groups.GetGroupsAsync(ct).ConfigureAwait(false))
        {
            groups.Add(new AuditGroup
            {
                GroupId = g.GroupId, DisplayName = g.DisplayName, GroupType = ClassifyGroup(g),
                Visibility = g.Visibility, MemberCount = g.MemberCount, OwnerCount = g.OwnerCount,
                CreatedAt = g.CreatedAt,
            });
            progress?.Report(new CrawlProgress { Phase = "Groupes", Done = groups.Count, Current = g.DisplayName });
        }

        _logger.LogInformation("Tenant crawl: {Sites} sites, {Groups} groups", sites.Count, groups.Count);
        return new TenantCatalog { Sites = sites, Groups = groups };
    }

    private static string ClassifyGroup(GraphGroupDto g)
    {
        if (g.ResourceProvisioningOptions.Any(o => string.Equals(o, "Team", StringComparison.OrdinalIgnoreCase)))
            return "Team";
        if (g.GroupTypes.Any(t => string.Equals(t, "Unified", StringComparison.OrdinalIgnoreCase)))
            return "Unified";
        return g.SecurityEnabled ? "Security" : "Other";
    }
}
```

- [ ] **Step 4: Run to verify it passes**

Run: `dotnet test tests/App.Workers.Governance.Tests --filter TenantCrawlerTests`
Expected: PASS (5 across the theory + facts).

- [ ] **Step 5: Commit**

```bash
git add src/App.Workers.Governance/Crawl/ITenantCrawler.cs src/App.Workers.Governance/Crawl/TenantCrawler.cs tests/App.Workers.Governance.Tests/TenantCrawlerTests.cs
git commit -m "feat(governance): tenant crawler (paging, mapping, group classification)"
```

---

## Task 4: Audit snapshot datastore

**Files:**
- Create: `src/App.Infrastructure/Governance/IAuditSqliteConnectionFactory.cs` + `AuditSqliteConnectionFactory.cs` + `AuditDbSchema.cs`
- Create: `src/App.Workers.Governance/Store/IAuditStore.cs` + `AuditStore.cs` + `AuditScanRecord.cs`
- Test: `tests/App.Workers.Governance.Tests/AuditStoreTests.cs`

**Interfaces:**
- Consumes: `TenantCatalog`/`AuditSite`/`AuditGroup`.
- Produces:
  ```csharp
  public sealed record AuditScanRecord(Guid Id, Guid TenantId, string Scope, DateTimeOffset StartedAt,
      DateTimeOffset? CompletedAt, string Status, int SiteCount, int GroupCount, string? Error);
  public interface IAuditStore
  {
      Task<Guid> CreateScanAsync(Guid tenantId, string scope, CancellationToken ct);
      Task SaveSitesAsync(Guid scanId, IReadOnlyList<AuditSite> sites, CancellationToken ct);
      Task SaveGroupsAsync(Guid scanId, IReadOnlyList<AuditGroup> groups, CancellationToken ct);
      Task CompleteScanAsync(Guid scanId, string status, int siteCount, int groupCount, string? error, CancellationToken ct);
      Task<AuditScanRecord?> GetLatestScanAsync(Guid tenantId, CancellationToken ct);
      Task<IReadOnlyList<AuditSite>> GetSitesAsync(Guid scanId, CancellationToken ct);
      Task<IReadOnlyList<AuditGroup>> GetGroupsAsync(Guid scanId, CancellationToken ct);
  }
  ```

- [ ] **Step 1: Write the failing test**

Create `tests/App.Workers.Governance.Tests/AuditStoreTests.cs`. Use a temp-file DB factory so WAL + a real file path work:

```csharp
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
```

- [ ] **Step 2: Run to verify it fails**

Run: `dotnet test tests/App.Workers.Governance.Tests --filter AuditStoreTests`
Expected: FAIL — factory/store/schema missing.

- [ ] **Step 3: Create the audit DB factory + schema**

Create `src/App.Infrastructure/Governance/AuditSqliteConnectionFactory.cs` + `IAuditSqliteConnectionFactory.cs` by copying `src/App.Infrastructure/Persistence/SqliteConnectionFactory.cs` exactly (interface + class), renaming the types to `AuditSqliteConnectionFactory`/`IAuditSqliteConnectionFactory`, changing the default path to `Path.Combine(localAppData, "LINKK", "linkk-audit.db")`, and calling `AuditDbSchema.EnsureLatestAsync` instead of `SqliteSchema.EnsureLatestAsync`. Create `AuditDbSchema.cs` modeled on `SqliteSchema.cs` (same `__SchemaVersion` mechanism) with `CurrentVersion = 1` and an `ApplyMigration1Async` creating the three tables from the spec's Component 3 (`AuditScans`, `AuditSites`, `AuditGroups` + indexes).

- [ ] **Step 4: Create the store**

Create `src/App.Workers.Governance/Store/AuditScanRecord.cs` (the record) and `AuditStore.cs` implementing `IAuditStore` with Dapper, following `SqliteJobStore` conventions (GUIDs `ToString("D")`, timestamps `"O"`, `INSERT`/`SELECT`, batch insert sites/groups inside one connection). `CreateScanAsync` inserts a `Running` row and returns a new `Guid`. `CompleteScanAsync` updates status/counts/completedAt/error. `GetLatestScanAsync` selects the most recent by `StartedAt` for the tenant.

- [ ] **Step 5: Run to verify it passes**

Run: `dotnet test tests/App.Workers.Governance.Tests --filter AuditStoreTests`
Expected: PASS.

- [ ] **Step 6: Commit**

```bash
git add src/App.Infrastructure/Governance/ src/App.Workers.Governance/Store/ tests/App.Workers.Governance.Tests/AuditStoreTests.cs
git commit -m "feat(governance): snapshot datastore (linkk-audit.db) + audit store"
```

---

## Task 5: AuditScanService pipeline

**Files:**
- Create: `src/App.Workers.Governance/Scan/IAuditScanService.cs` + `AuditScanService.cs` + `AuditScanScope.cs`
- Test: `tests/App.Workers.Governance.Tests/AuditScanServiceTests.cs`

**Interfaces:**
- Consumes: `ITenantCrawler`, `IAuditStore`, `CrawlProgress`.
- Produces: `enum AuditScanScope { SitesAndGroups }`; `interface IAuditScanService { Task<Guid> RunScanAsync(TenantConnection connection, AuditScanScope scope, IProgress<CrawlProgress>? progress, CancellationToken ct); }`.

- [ ] **Step 1: Write the failing tests**

Create `tests/App.Workers.Governance.Tests/AuditScanServiceTests.cs` (substitute crawler + store via NSubstitute):

```csharp
using LINKK.Domain;
using LINKK.Workers.Governance.Crawl;
using LINKK.Workers.Governance.Scan;
using LINKK.Workers.Governance.Store;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace LINKK.Workers.Governance.Tests;

public sealed class AuditScanServiceTests
{
    private static TenantConnection Conn() => new()
    {
        TenantId = Guid.NewGuid(), TenantDomain = "contoso.onmicrosoft.com",
        SiteUrl = new Uri("https://contoso.sharepoint.com"), AppClientId = Guid.NewGuid().ToString(),
    };

    [Fact]
    public async Task Runs_scan_persists_snapshot_and_completes()
    {
        var scanId = Guid.NewGuid();
        var store = Substitute.For<IAuditStore>();
        store.CreateScanAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(scanId);
        var crawler = Substitute.For<ITenantCrawler>();
        crawler.EnumerateAsync(Arg.Any<TenantConnection>(), Arg.Any<IProgress<CrawlProgress>?>(), Arg.Any<CancellationToken>())
            .Returns(new TenantCatalog
            {
                Sites = [new AuditSite { SiteId = "s", Url = "u", Title = "t" }],
                Groups = [new AuditGroup { GroupId = "g", DisplayName = "G", GroupType = "Unified" }],
            });

        var svc = new AuditScanService(crawler, store, NullLogger<AuditScanService>.Instance);
        var result = await svc.RunScanAsync(Conn(), AuditScanScope.SitesAndGroups, null, default);

        result.Should().Be(scanId);
        await store.Received().SaveSitesAsync(scanId, Arg.Is<IReadOnlyList<AuditSite>>(s => s.Count == 1), Arg.Any<CancellationToken>());
        await store.Received().SaveGroupsAsync(scanId, Arg.Is<IReadOnlyList<AuditGroup>>(g => g.Count == 1), Arg.Any<CancellationToken>());
        await store.Received().CompleteScanAsync(scanId, "Completed", 1, 1, null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Marks_scan_failed_on_crawler_error()
    {
        var scanId = Guid.NewGuid();
        var store = Substitute.For<IAuditStore>();
        store.CreateScanAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(scanId);
        var crawler = Substitute.For<ITenantCrawler>();
        crawler.EnumerateAsync(Arg.Any<TenantConnection>(), Arg.Any<IProgress<CrawlProgress>?>(), Arg.Any<CancellationToken>())
            .Returns<Task<TenantCatalog>>(_ => throw new InvalidOperationException("graph 403"));

        var svc = new AuditScanService(crawler, store, NullLogger<AuditScanService>.Instance);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            svc.RunScanAsync(Conn(), AuditScanScope.SitesAndGroups, null, default));

        await store.Received().CompleteScanAsync(scanId, "Failed", 0, 0,
            Arg.Is<string>(e => e.Contains("graph 403")), Arg.Any<CancellationToken>());
    }
}
```

- [ ] **Step 2: Run to verify it fails**

Run: `dotnet test tests/App.Workers.Governance.Tests --filter AuditScanServiceTests`
Expected: FAIL — service missing.

- [ ] **Step 3: Implement the service**

Create `AuditScanScope.cs` (`public enum AuditScanScope { SitesAndGroups }`), `IAuditScanService.cs`, and `AuditScanService.cs`:

```csharp
using LINKK.Domain;
using LINKK.Workers.Governance.Crawl;
using LINKK.Workers.Governance.Store;
using Microsoft.Extensions.Logging;

namespace LINKK.Workers.Governance.Scan;

public sealed class AuditScanService : IAuditScanService
{
    private readonly ITenantCrawler _crawler;
    private readonly IAuditStore _store;
    private readonly ILogger<AuditScanService> _logger;

    public AuditScanService(ITenantCrawler crawler, IAuditStore store, ILogger<AuditScanService> logger)
    {
        _crawler = crawler;
        _store = store;
        _logger = logger;
    }

    public async Task<Guid> RunScanAsync(
        TenantConnection connection, AuditScanScope scope, IProgress<CrawlProgress>? progress, CancellationToken ct)
    {
        var scanId = await _store.CreateScanAsync(connection.TenantId, scope.ToString(), ct).ConfigureAwait(false);
        try
        {
            var catalog = await _crawler.EnumerateAsync(connection, progress, ct).ConfigureAwait(false);
            await _store.SaveSitesAsync(scanId, catalog.Sites, ct).ConfigureAwait(false);
            await _store.SaveGroupsAsync(scanId, catalog.Groups, ct).ConfigureAwait(false);
            await _store.CompleteScanAsync(scanId, "Completed", catalog.Sites.Count, catalog.Groups.Count, null, ct)
                .ConfigureAwait(false);
            _logger.LogInformation("Audit scan {ScanId} completed: {Sites} sites, {Groups} groups",
                scanId, catalog.Sites.Count, catalog.Groups.Count);
            return scanId;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Audit scan {ScanId} failed", scanId);
            await _store.CompleteScanAsync(scanId, "Failed", 0, 0, ex.Message, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }
}
```

- [ ] **Step 4: Run to verify it passes**

Run: `dotnet test tests/App.Workers.Governance.Tests --filter AuditScanServiceTests`
Expected: PASS (2).

- [ ] **Step 5: Commit**

```bash
git add src/App.Workers.Governance/Scan/ tests/App.Workers.Governance.Tests/AuditScanServiceTests.cs
git commit -m "feat(governance): audit scan orchestration pipeline"
```

---

## Task 6: Graph auth + real gateways + DI

**Files:**
- Create: `src/App.Infrastructure/Governance/IGraphTokenProvider.cs` + `BrokerGraphTokenProvider.cs` + `IGraphClientFactory.cs` + `GraphClientFactory.cs`
- Create: `src/App.Workers.Governance/Crawl/GraphGateways.cs`
- Modify: `src/App.Infrastructure/Broker/IBrokerClient.cs` + `BrokerClient.cs`
- Modify: `src/App.Infrastructure/InfrastructureServiceCollectionExtensions.cs`, `src/App.Desktop/AppHost.cs`
- Test: `tests/App.Infrastructure.Tests/BrokerGraphTokenProviderTests.cs`

**Interfaces:**
- Consumes: `IBrokerClient`, `IApiKeyProvider` (existing from the audit-trail signer), `IGraphSitesGateway`/`IGraphGroupsGateway`.
- Produces: `IGraphTokenProvider.GetTokenAsync(TenantConnection, ct) -> string`; `IGraphClientFactory.CreateAsync(TenantConnection, ct) -> GraphServiceClient`; concrete `GraphSitesGateway`/`GraphGroupsGateway` wrapping a `GraphServiceClient`.

- [ ] **Step 1: Extend the broker client (Graph token)**

In `IBrokerClient.cs` add `Task<BrokerTokenResponse> GetGraphTokenAsync(string apiKey, Guid tenantId, CancellationToken ct);`. In `BrokerClient.cs` implement it by posting `{ tenantId, resource = "https://graph.microsoft.com" }` with `X-Api-Key` (mirror `GetTokenAsync` exactly, only the resource differs). Write a test `tests/App.Infrastructure.Tests/BrokerGraphTokenProviderTests.cs` with a `StubHandler` (like `BrokerClientTests`) asserting the posted body carries `https://graph.microsoft.com` and the token parses. Run it RED → implement → GREEN.

- [ ] **Step 2: Graph token provider + client factory**

Create `IGraphTokenProvider` + `BrokerGraphTokenProvider` (reads the stored API key via `IApiKeyProvider`, calls `IBrokerClient.GetGraphTokenAsync`, returns the access token; throws a clear `InvalidOperationException("Graph token unavailable — admin consent / API key?")` when the key is missing). Create `IGraphClientFactory` + `GraphClientFactory.CreateAsync` returning a `GraphServiceClient` built with an `IAuthenticationProvider` that sets `Authorization: Bearer <token>` from `BrokerGraphTokenProvider` (model it on `src/App.Infrastructure/SharePoint/SharedMsalAuthProvider.cs` which already injects a bearer token into a Graph/PnP auth provider). These have no unit test (network/SDK); they are covered by the app smoke. Keep them thin.

- [ ] **Step 3: Real gateways over GraphServiceClient**

Create `src/App.Workers.Governance/Crawl/GraphGateways.cs` with `GraphSitesGateway : IGraphSitesGateway` and `GraphGroupsGateway : IGraphGroupsGateway`, each constructed from a `GraphServiceClient` (obtained via `IGraphClientFactory` for the connection — pass the client in, or pass the factory + connection). Implement:
- `GetAllSitesAsync`: call `graph.Sites.GetAllSites.GetAsGetAllSitesGetResponseAsync(...)` (Graph 5.x `/sites/getAllSites`), page via `@odata.nextLink` using `PageIterator`, `yield return` mapped `GraphSiteDto`. On the SDK throwing for an unavailable endpoint, fall back to `graph.Sites.GetAsync(rc => rc.QueryParameters.Search = "*")` paged.
- `GetGroupsAsync`: `graph.Groups.GetAsync` with `$select` of the needed fields + `PageIterator`; map to `GraphGroupDto` (member/owner counts best-effort — leave null if not cheaply available).

> The exact Graph 5.56 request-builder method names must be confirmed against the SDK; the gateway is the ONE place holding SDK specifics. If a builder name differs, adjust here — the crawler + its tests don't change. These gateways have no unit tests; correctness is verified by the Task 7 app smoke against a real tenant.

- [ ] **Step 4: DI registration**

Register in `App.Infrastructure` (`AddLinkkBroker` or a new `AddLinkkGovernance`) and `AppHost.cs`: `IAuditSqliteConnectionFactory`→`AuditSqliteConnectionFactory` (singleton), `IAuditStore`→`AuditStore`, `IGraphTokenProvider`→`BrokerGraphTokenProvider`, `IGraphClientFactory`→`GraphClientFactory`, `ITenantCrawler`→`TenantCrawler` (its gateway deps built per-scan from the factory — register a small factory or build the crawler with gateways resolved from the client factory; simplest: register `IAuditScanService` with a factory delegate that, given a connection, builds a `GraphServiceClient` → gateways → `TenantCrawler`). Keep the wiring in one cohesive registration method. Reference the new worker project from `App.Desktop`.

- [ ] **Step 5: Build + broker-token test**

Run: `dotnet build LINKK.sln -c Debug` (0 errors). Run `dotnet test tests/App.Infrastructure.Tests --filter BrokerGraphTokenProviderTests` (PASS).

- [ ] **Step 6: Commit**

```bash
git add src/App.Infrastructure/Governance/ src/App.Workers.Governance/Crawl/GraphGateways.cs src/App.Infrastructure/Broker/ src/App.Infrastructure/InfrastructureServiceCollectionExtensions.cs src/App.Desktop/AppHost.cs tests/App.Infrastructure.Tests/BrokerGraphTokenProviderTests.cs
git commit -m "feat(governance): broker Graph token + Graph client factory + real gateways + DI"
```

---

## Task 7: Gouvernance UI + nav

**Files:**
- Create: `src/App.Desktop/ViewModels/GovernanceViewModel.cs`, `src/App.Desktop/Views/GovernanceView.axaml` (+ `.axaml.cs`)
- Modify: `src/App.Desktop/ViewModels/ShellViewModel.cs`, `src/App.Desktop/AppHost.cs`

**Interfaces:**
- Consumes: `IAuditScanService`, `IAuditStore`, `CrawlProgress`, `TenantConnection`, `ToastBus`/`ToastType`.
- Produces: `GovernanceViewModel` with `UpdateConnections(source, target)`, `RunScanCommand`, observable `SiteCount`/`GroupCount`/`LastScanLine`/`IsWorking`/`PercentComplete`/`CurrentPhase`/`HasSource`; `NavTab.Governance` + `GoGovernance()`.

- [ ] **Step 1: Implement the ViewModel**

Create `GovernanceViewModel` following `AuditViewModel`/`AssessmentViewModel` conventions (read them): inject `IAuditScanService` + `IAuditStore` + `ILogger`; `UpdateConnections` sets `_source`/`HasSource`; `[RelayCommand(CanExecute=nameof(CanScan))] RunScanAsync()` runs `RunScanAsync` with a `Progress<CrawlProgress>` (updates `CurrentPhase`/`PercentComplete` — phase-based, percent best-effort from `Done`), then loads counts from `GetLatestScanAsync`; errors via `ToastBus.Show(..., ToastType.Error)`; `try/catch/finally` with `IsWorking`. On construction/load, call `GetLatestScanAsync` to show the last snapshot's counts + timestamp. Keep the VM Avalonia-agnostic.

- [ ] **Step 2: Implement the View**

Create `GovernanceView.axaml` reusing the design classes (`page-title`, `page-sub`, `card`, `card-pad`, `eyebrow`): a "Scanner le tenant" button (`RunScanCommand`, disabled while working / no source), a progress bar + `CurrentPhase` text when working, a source-required hint at `!HasSource`, and two count cards (sites, groupes) + the last-scan timestamp/status. `x:DataType="vm:GovernanceViewModel"`. Minimal code-behind. Use `PlaceholderText` not `Watermark`.

- [ ] **Step 3: Shell nav + DI**

In `ShellViewModel.cs`: add `NavTab.Governance`, a `_governance` field + ctor param, a `GoGovernance()` (`SetContext(NavTab.Governance, "Gouvernance", "Tenant")`, `CurrentPage = _governance`, `_governance.UpdateConnections(_connection.Source, _connection.Target)`), a `Navigate` case, and the nav-list entry under a new "Gouvernance" group (mirror how the "Pilotage" group + its entries are declared). Register `GovernanceViewModel` in `AppHost.cs` where the other VMs are registered. Add the nav button in the sidebar.

- [ ] **Step 4: Build + run smoke**

Run: `dotnet build LINKK.sln -c Debug` (0 errors, no new warnings beyond pre-existing NU1903 + AVLN5001).
Run the app: `dotnet run --project src/App.Desktop/App.Desktop.csproj -c Debug`. Open Gouvernance → Tenant. With no source connected the hint shows and the scan button is disabled. Confirm no startup/XAML exception. Close the app.

- [ ] **Step 5: Commit**

```bash
git add src/App.Desktop/ViewModels/GovernanceViewModel.cs src/App.Desktop/Views/GovernanceView.axaml src/App.Desktop/Views/GovernanceView.axaml.cs src/App.Desktop/ViewModels/ShellViewModel.cs src/App.Desktop/AppHost.cs
git commit -m "feat(governance): Gouvernance scan screen + nav"
```

---

## Task 8: Full-suite verification

**Files:** none.

- [ ] **Step 1: Build the solution** — `dotnet build LINKK.sln -c Debug` → 0 errors.
- [ ] **Step 2: Run the suite** — `dotnet test LINKK.sln -c Debug` → all pass incl. new `App.Workers.Governance.Tests`; `dotnet test broker/tests/LINKK.Broker.Tests` → pass.
- [ ] **Step 3: App smoke** — launch, confirm Gouvernance screen loads, DI resolves `GovernanceViewModel`, no startup exception.
- [ ] **Step 4: Commit any fixups** — `git commit -am "test(governance): foundation verification fixups"` (if needed).

---

## Self-Review Notes

- **Spec coverage:** Graph token (T1, T6), tenant crawler + gateway seam (T2, T3, T6), snapshot datastore (T4), scan pipeline (T5), UI + nav (T7), tests per task + T8. All four spec components mapped.
- **Testability:** the crawler's paging/mapping/classification is tested behind `IGraph*Gateway` seams; the scan service is substitute-tested; the store round-trips on a temp DB; the broker minter + Graph-token client are unit-tested. The real Graph gateways + Graph auth + UI are build/smoke-verified (no live-Graph/desktop test seam) — called out in T6/T7.
- **Type consistency:** `TenantCatalog`/`AuditSite`/`AuditGroup`/`CrawlProgress`, `IGraph*Gateway` + `Graph*Dto`, `ITenantCrawler.EnumerateAsync`, `IAuditStore` members, `IAuditScanService.RunScanAsync`, `AuditScanScope`, `AuditScanRecord` are referenced identically across tasks.
- **Flagged verification points:** `MintedToken`/`ITokenAcquirer` shapes (T1); `TenantConnection` required members (T3/T5 tests); Graph 5.56 request-builder method names (T6 gateways); shell nav property names + ToastBus pattern (T7).
- **Back-compat:** the governance DB is a separate file; no change to migration `linkk.db`, `SqliteSchema`, or existing views. Broker minter change is additive (Graph resource accepted; SP hosts unchanged).
