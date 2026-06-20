# Governance Permissions Pillar Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Tenant-wide permissions reporting — "who has access to what" (forward) + "what can user X access" (reverse) at site + list granularity — collected into the SP0 snapshot and surfaced on the Gouvernance screen.

**Architecture:** A PnP-backed `ISitePermissionGateway` seam feeds an `IPermissionsCollector` that the SP0 `AuditScanService` runs as a new scope; `AuditPermission` rows persist in a new `linkk-audit.db` table (migration 2); pure `PermissionsAggregates` build forward/reverse reports; an `IPermissionsReadService` + a Permissions UI section render them.

**Tech Stack:** .NET 10, C#, PnP.Core, Dapper + Microsoft.Data.Sqlite, xUnit + FluentAssertions + NSubstitute, Avalonia 12 + CommunityToolkit.Mvvm.

## Global Constraints

- Target `net10.0`; non-test projects `TreatWarningsAsErrors=true`; Central Package Management.
- Reuse SP0/SP1 types: `IAuditStore`, `AuditScanRecord`, `CrawlProgress`, `AuditScanService`, `AuditScanScope`, `AuditDbSchema` (`LINKK.Workers.Governance.*`), `IPnPContextProvider` + `TenantConnection`.
- Permission granularity: **site web + list-level** role assignments only — NO per-item. Read-only.
- SQLite GUIDs as TEXT `ToString("D")`; timestamps ISO "O". The audit DB stays the separate `linkk-audit.db`.
- The PnP read pattern is established in `src/App.Workers.Permissions/PermissionsCopyService.cs:61-66` (web) and `:140-145` (list): `RoleAssignments.QueryProperties(ra => ra.PrincipalId, ra => ra.RoleDefinitions.QueryProperties(rd => rd.Name, rd => rd.RoleTypeKind))` + `SiteUsers`/`SiteGroups` to resolve principals. Reuse it; do not invent a new PnP approach.
- French UI copy; English code/comments; `PlaceholderText` not `Watermark`; reuse the SP1 `ItemsControl`+`Grid` table pattern (no DataGrid).
- Pure aggregation + collector (over the seam) are unit-tested; the real PnP gateway + UI are build/smoke-verified.

---

## File Structure

**Create:**
- `src/App.Workers.Governance/Permissions/AuditPermission.cs` — `AuditPermission`, `PermissionScope`, `PrincipalKind`, `SiteRoleAssignment`.
- `src/App.Workers.Governance/Permissions/IPermissionsCollector.cs` + `PermissionsCollector.cs`, `ISitePermissionGateway.cs`.
- `src/App.Workers.Governance/Permissions/PermissionsAggregates.cs` (+ report records `ForwardEntry`/`PrincipalAccess`/`ReverseEntry`/`ResourceAccess`).
- `src/App.Workers.Governance/Permissions/IPermissionsReadService.cs` + `PermissionsReadService.cs` + `PermissionsReport.cs`.
- `src/App.Infrastructure/Governance/SitePermissionGateway.cs` — real PnP gateway.
- `tests/App.Workers.Governance.Tests/PermissionsAggregatesTests.cs`, `PermissionsCollectorTests.cs`, `PermissionsReadServiceTests.cs`, `AuditPermissionsSchemaTests.cs`.

**Modify:**
- `src/App.Infrastructure/Governance/AuditDbSchema.cs` — migration 2 (`AuditPermissions`).
- `src/App.Workers.Governance/Store/IAuditStore.cs` + `AuditStore.cs` — `SavePermissionsAsync`/`GetPermissionsAsync`.
- `src/App.Workers.Governance/Scan/AuditScanScope.cs` + `AuditScanService.cs` — permissions phase.
- `src/App.Desktop/AppHost.cs` (+ `InfrastructureServiceCollectionExtensions.cs`) — DI.
- `src/App.Desktop/ViewModels/GovernanceViewModel.cs` + `Views/GovernanceView.axaml` — Permissions section.
- `src/App.Desktop/App.Desktop.csproj` if a new reference is needed (App.Workers.Permissions pattern already referenced types — confirm).

---

## Task 1: Permission model + schema migration 2 + store

**Files:**
- Create: `src/App.Workers.Governance/Permissions/AuditPermission.cs`
- Modify: `src/App.Infrastructure/Governance/AuditDbSchema.cs`, `src/App.Workers.Governance/Store/IAuditStore.cs` + `AuditStore.cs`
- Test: `tests/App.Workers.Governance.Tests/AuditPermissionsSchemaTests.cs`

**Interfaces:**
- Produces: `record AuditPermission { string SiteId; string SiteUrl; PermissionScope Scope; string ResourcePath; PrincipalKind PrincipalKind; string PrincipalId; string PrincipalName; string RoleName; }`; `enum PermissionScope { Site, List }`; `enum PrincipalKind { User, SharePointGroup, SecurityGroup, Unknown }`; `record SiteRoleAssignment(PermissionScope Scope, string ResourcePath, PrincipalKind PrincipalKind, string PrincipalId, string PrincipalName, IReadOnlyList<string> Roles)`. `IAuditStore.SavePermissionsAsync(Guid scanId, IReadOnlyList<AuditPermission>, ct)` + `GetPermissionsAsync(Guid scanId, ct) -> IReadOnlyList<AuditPermission>`.

- [ ] **Step 1: Write the failing test**

Create `tests/App.Workers.Governance.Tests/AuditPermissionsSchemaTests.cs` — a temp-file `AuditSqliteConnectionFactory` (as `AuditStoreTests` does), then save + get permissions round-trip + assert the `AuditPermissions` table exists and `__SchemaVersion` is ≥ 2:

```csharp
using LINKK.Infrastructure.Governance;
using LINKK.Workers.Governance.Permissions;
using LINKK.Workers.Governance.Store;
using Microsoft.Extensions.Logging.Abstractions;

namespace LINKK.Workers.Governance.Tests;

public sealed class AuditPermissionsSchemaTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"linkk-audit-perm-{Guid.NewGuid():N}.db");
    private AuditStore Make() => new(new AuditSqliteConnectionFactory(NullLogger<AuditSqliteConnectionFactory>.Instance, _dbPath), NullLogger<AuditStore>.Instance);

    [Fact]
    public async Task Permissions_round_trip()
    {
        var store = Make();
        var scanId = await store.CreateScanAsync(Guid.NewGuid(), "Full", default);
        var perm = new AuditPermission
        {
            SiteId = "s1", SiteUrl = "https://x/sites/a", Scope = PermissionScope.Site,
            ResourcePath = "https://x/sites/a", PrincipalKind = PrincipalKind.User,
            PrincipalId = "i:0#.f|membership|jane@x", PrincipalName = "Jane", RoleName = "Full Control",
        };
        await store.SavePermissionsAsync(scanId, [perm], default);

        var got = await store.GetPermissionsAsync(scanId, default);
        got.Should().ContainSingle();
        got[0].PrincipalName.Should().Be("Jane");
        got[0].Scope.Should().Be(PermissionScope.Site);
    }

    public void Dispose() { try { if (File.Exists(_dbPath)) File.Delete(_dbPath); } catch { } }
}
```

- [ ] **Step 2: Run to verify it fails**

Run: `dotnet test tests/App.Workers.Governance.Tests --filter AuditPermissionsSchemaTests`
Expected: FAIL — `AuditPermission` + the store methods + the table don't exist.

- [ ] **Step 3: Create the records**

Create `src/App.Workers.Governance/Permissions/AuditPermission.cs` with the records/enums from the Interfaces block (namespace `LINKK.Workers.Governance.Permissions`).

- [ ] **Step 4: Migration 2**

In `AuditDbSchema.cs`: bump `CurrentVersion` to 2; add `if (current < 2) await ApplyMigration2Async(...)` after the migration-1 call; add `ApplyMigration2Async` creating `AuditPermissions` + the two indexes from the spec. (Model exactly on the SP0 migration-1 method + the `EnsureLatestAsync` version-write that already records `CurrentVersion`.)

- [ ] **Step 5: Store methods**

In `IAuditStore.cs` add the two methods; in `AuditStore.cs` implement them with Dapper (batch INSERT of permissions under one connection; SELECT by ScanId), following the existing `SaveSitesAsync`/`GetSitesAsync` pattern (enums stored/parsed as their `.ToString()`/`Enum.Parse`).

- [ ] **Step 6: Run to verify it passes**

Run: `dotnet test tests/App.Workers.Governance.Tests --filter AuditPermissionsSchemaTests`
Expected: PASS.

- [ ] **Step 7: Commit**

```bash
git add src/App.Workers.Governance/Permissions/AuditPermission.cs src/App.Infrastructure/Governance/AuditDbSchema.cs src/App.Workers.Governance/Store/ tests/App.Workers.Governance.Tests/AuditPermissionsSchemaTests.cs
git commit -m "feat(governance): permission model + schema migration 2 + store round-trip"
```

---

## Task 2: PermissionsAggregates (pure forward/reverse)

**Files:**
- Create: `src/App.Workers.Governance/Permissions/PermissionsAggregates.cs`
- Test: `tests/App.Workers.Governance.Tests/PermissionsAggregatesTests.cs`

**Interfaces:**
- Consumes: `AuditPermission`, `PermissionScope`, `PrincipalKind`.
- Produces: records `ForwardEntry(string ResourcePath, PermissionScope Scope, IReadOnlyList<PrincipalAccess> Principals)`, `PrincipalAccess(string PrincipalName, PrincipalKind Kind, IReadOnlyList<string> Roles)`, `ReverseEntry(string PrincipalName, PrincipalKind Kind, IReadOnlyList<ResourceAccess> Resources)`, `ResourceAccess(string ResourcePath, PermissionScope Scope, IReadOnlyList<string> Roles)`; `static PermissionsAggregates.Forward(perms)`, `Reverse(perms)`, `ReverseFor(perms, string principalQuery)`.

- [ ] **Step 1: Write the failing tests**

Create `tests/App.Workers.Governance.Tests/PermissionsAggregatesTests.cs`:

```csharp
using LINKK.Workers.Governance.Permissions;

namespace LINKK.Workers.Governance.Tests;

public sealed class PermissionsAggregatesTests
{
    private static AuditPermission P(string resource, string principal, string role, PermissionScope scope = PermissionScope.Site) => new()
    { SiteId = "s", SiteUrl = "https://x/sites/a", Scope = scope, ResourcePath = resource,
      PrincipalKind = PrincipalKind.User, PrincipalId = principal, PrincipalName = principal, RoleName = role };

    [Fact]
    public void Forward_groups_by_resource_then_principal_collapsing_roles()
    {
        var perms = new[] { P("R", "jane", "Read"), P("R", "jane", "Edit"), P("R", "bob", "Read") };
        var fwd = PermissionsAggregates.Forward(perms);

        var r = fwd.Should().ContainSingle().Subject;
        r.ResourcePath.Should().Be("R");
        r.Principals.Should().HaveCount(2);
        r.Principals.Single(p => p.PrincipalName == "jane").Roles.Should().BeEquivalentTo("Read", "Edit");
    }

    [Fact]
    public void Reverse_groups_by_principal_then_resource()
    {
        var perms = new[] { P("R1", "jane", "Read"), P("R2", "jane", "Edit"), P("R1", "bob", "Read") };
        var rev = PermissionsAggregates.Reverse(perms);

        rev.Should().HaveCount(2);
        rev.Single(e => e.PrincipalName == "jane").Resources.Should().HaveCount(2);
    }

    [Fact]
    public void ReverseFor_filters_by_substring_case_insensitive()
    {
        var perms = new[] { P("R", "Jane Doe", "Read"), P("R", "Bob", "Read") };
        PermissionsAggregates.ReverseFor(perms, "jane").Should().ContainSingle()
            .Which.PrincipalName.Should().Be("Jane Doe");
        PermissionsAggregates.ReverseFor(perms, "").Should().HaveCount(2);
    }

    [Fact]
    public void Empty_input_is_empty()
    {
        PermissionsAggregates.Forward([]).Should().BeEmpty();
        PermissionsAggregates.Reverse([]).Should().BeEmpty();
    }
}
```

- [ ] **Step 2: Run to verify it fails** — `dotnet test tests/App.Workers.Governance.Tests --filter PermissionsAggregatesTests` → FAIL.

- [ ] **Step 3: Implement**

Create `src/App.Workers.Governance/Permissions/PermissionsAggregates.cs`:

```csharp
namespace LINKK.Workers.Governance.Permissions;

public sealed record PrincipalAccess(string PrincipalName, PrincipalKind Kind, IReadOnlyList<string> Roles);
public sealed record ForwardEntry(string ResourcePath, PermissionScope Scope, IReadOnlyList<PrincipalAccess> Principals);
public sealed record ResourceAccess(string ResourcePath, PermissionScope Scope, IReadOnlyList<string> Roles);
public sealed record ReverseEntry(string PrincipalName, PrincipalKind Kind, IReadOnlyList<ResourceAccess> Resources);

public static class PermissionsAggregates
{
    public static IReadOnlyList<ForwardEntry> Forward(IReadOnlyList<AuditPermission> perms) =>
        perms.GroupBy(p => (p.ResourcePath, p.Scope))
            .Select(rg => new ForwardEntry(rg.Key.ResourcePath, rg.Key.Scope,
                rg.GroupBy(p => (p.PrincipalName, p.PrincipalKind))
                  .Select(pg => new PrincipalAccess(pg.Key.PrincipalName, pg.Key.PrincipalKind,
                      pg.Select(x => x.RoleName).Distinct(StringComparer.Ordinal).ToList()))
                  .ToList()))
            .ToList();

    public static IReadOnlyList<ReverseEntry> Reverse(IReadOnlyList<AuditPermission> perms) =>
        perms.GroupBy(p => (p.PrincipalName, p.PrincipalKind))
            .Select(pg => new ReverseEntry(pg.Key.PrincipalName, pg.Key.PrincipalKind,
                pg.GroupBy(p => (p.ResourcePath, p.Scope))
                  .Select(rg => new ResourceAccess(rg.Key.ResourcePath, rg.Key.Scope,
                      rg.Select(x => x.RoleName).Distinct(StringComparer.Ordinal).ToList()))
                  .ToList()))
            .ToList();

    public static IReadOnlyList<ReverseEntry> ReverseFor(IReadOnlyList<AuditPermission> perms, string? principalQuery)
    {
        var all = Reverse(perms);
        if (string.IsNullOrWhiteSpace(principalQuery)) return all;
        return all.Where(e =>
            e.PrincipalName.Contains(principalQuery, StringComparison.OrdinalIgnoreCase)).ToList();
    }
}
```

- [ ] **Step 4: Run to verify it passes** — PASS (4).
- [ ] **Step 5: Commit**

```bash
git add src/App.Workers.Governance/Permissions/PermissionsAggregates.cs tests/App.Workers.Governance.Tests/PermissionsAggregatesTests.cs
git commit -m "feat(governance): pure permissions forward/reverse aggregates"
```

---

## Task 3: PermissionsCollector (over the gateway seam)

**Files:**
- Create: `src/App.Workers.Governance/Permissions/ISitePermissionGateway.cs`, `IPermissionsCollector.cs`, `PermissionsCollector.cs`
- Test: `tests/App.Workers.Governance.Tests/PermissionsCollectorTests.cs`

**Interfaces:**
- Consumes: `ISitePermissionGateway.GetAsync(TenantConnection, string siteUrl, ct) -> IReadOnlyList<SiteRoleAssignment>`, `AuditPermission`, `CrawlProgress`, the snapshot's `AuditSite` (for SiteId/SiteUrl).
- Produces: `IPermissionsCollector.CollectAsync(TenantConnection, IReadOnlyList<AuditSite> sites, IProgress<CrawlProgress>?, ct) -> IReadOnlyList<AuditPermission>`.

- [ ] **Step 1: Write the failing tests**

Create `tests/App.Workers.Governance.Tests/PermissionsCollectorTests.cs`:

```csharp
using LINKK.Domain;
using LINKK.Workers.Governance.Crawl;
using LINKK.Workers.Governance.Permissions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace LINKK.Workers.Governance.Tests;

public sealed class PermissionsCollectorTests
{
    private static TenantConnection Conn() => new()
    { TenantId = Guid.NewGuid(), TenantDomain = "x.onmicrosoft.com", SiteUrl = new Uri("https://x.sharepoint.com"), AppClientId = Guid.NewGuid() };

    private static AuditSite Site(string url) => new() { SiteId = url, Url = url, Title = url };

    [Fact]
    public async Task Flattens_role_assignments_into_one_row_per_role_across_sites()
    {
        var gw = Substitute.For<ISitePermissionGateway>();
        gw.GetAsync(Arg.Any<TenantConnection>(), "https://x/sites/a", Arg.Any<CancellationToken>())
          .Returns(new[] { new SiteRoleAssignment(PermissionScope.Site, "https://x/sites/a",
              PrincipalKind.User, "jane", "Jane", ["Read", "Edit"]) });
        gw.GetAsync(Arg.Any<TenantConnection>(), "https://x/sites/b", Arg.Any<CancellationToken>())
          .Returns(Array.Empty<SiteRoleAssignment>());

        var c = new PermissionsCollector(gw, NullLogger<PermissionsCollector>.Instance);
        var perms = await c.CollectAsync(Conn(), [Site("https://x/sites/a"), Site("https://x/sites/b")], null, default);

        perms.Should().HaveCount(2);   // Jane×Read + Jane×Edit
        perms.Select(p => p.RoleName).Should().BeEquivalentTo("Read", "Edit");
        perms.All(p => p.PrincipalName == "Jane").Should().BeTrue();
    }

    [Fact]
    public async Task A_failing_site_is_skipped_not_fatal()
    {
        var gw = Substitute.For<ISitePermissionGateway>();
        gw.GetAsync(Arg.Any<TenantConnection>(), "https://x/sites/bad", Arg.Any<CancellationToken>())
          .Returns<Task<IReadOnlyList<SiteRoleAssignment>>>(_ => throw new InvalidOperationException("403"));
        gw.GetAsync(Arg.Any<TenantConnection>(), "https://x/sites/ok", Arg.Any<CancellationToken>())
          .Returns(new[] { new SiteRoleAssignment(PermissionScope.Site, "https://x/sites/ok", PrincipalKind.User, "b", "Bob", ["Read"]) });

        var c = new PermissionsCollector(gw, NullLogger<PermissionsCollector>.Instance);
        var perms = await c.CollectAsync(Conn(), [Site("https://x/sites/bad"), Site("https://x/sites/ok")], null, default);

        perms.Should().ContainSingle().Which.PrincipalName.Should().Be("Bob");
    }
}
```

- [ ] **Step 2: Run to verify it fails** — FAIL.

- [ ] **Step 3: Implement**

Create `ISitePermissionGateway.cs` (interface), `IPermissionsCollector.cs` (interface), and `PermissionsCollector.cs`:

```csharp
using LINKK.Domain;
using LINKK.Workers.Governance.Crawl;
using Microsoft.Extensions.Logging;

namespace LINKK.Workers.Governance.Permissions;

public sealed class PermissionsCollector : IPermissionsCollector
{
    private readonly ISitePermissionGateway _gateway;
    private readonly ILogger<PermissionsCollector> _logger;

    public PermissionsCollector(ISitePermissionGateway gateway, ILogger<PermissionsCollector> logger)
    {
        _gateway = gateway;
        _logger = logger;
    }

    public async Task<IReadOnlyList<AuditPermission>> CollectAsync(
        TenantConnection connection, IReadOnlyList<AuditSite> sites, IProgress<CrawlProgress>? progress, CancellationToken ct)
    {
        var result = new List<AuditPermission>();
        var done = 0;
        foreach (var site in sites)
        {
            ct.ThrowIfCancellationRequested();
            done++;
            progress?.Report(new CrawlProgress { Phase = "Permissions", Done = done, Total = sites.Count, Current = site.Url });
            try
            {
                var assignments = await _gateway.GetAsync(connection, site.Url, ct).ConfigureAwait(false);
                foreach (var a in assignments)
                    foreach (var role in a.Roles)
                        result.Add(new AuditPermission
                        {
                            SiteId = site.SiteId, SiteUrl = site.Url, Scope = a.Scope, ResourcePath = a.ResourcePath,
                            PrincipalKind = a.PrincipalKind, PrincipalId = a.PrincipalId, PrincipalName = a.PrincipalName, RoleName = role,
                        });
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Permission collection failed for site {Url}; skipping", site.Url);
            }
        }
        return result;
    }
}
```

- [ ] **Step 4: Run to verify it passes** — PASS (2).
- [ ] **Step 5: Commit**

```bash
git add src/App.Workers.Governance/Permissions/ISitePermissionGateway.cs src/App.Workers.Governance/Permissions/IPermissionsCollector.cs src/App.Workers.Governance/Permissions/PermissionsCollector.cs tests/App.Workers.Governance.Tests/PermissionsCollectorTests.cs
git commit -m "feat(governance): permissions collector over the site-permission seam"
```

---

## Task 4: Real PnP SitePermissionGateway + DI

**Files:**
- Create: `src/App.Infrastructure/Governance/SitePermissionGateway.cs`
- Modify: `src/App.Desktop/AppHost.cs` (DI)

**Interfaces:**
- Consumes: `IPnPContextProvider`, `ISitePermissionGateway`.
- Produces: `SitePermissionGateway : ISitePermissionGateway` registered in DI.

- [ ] **Step 1: Implement the gateway**

Create `src/App.Infrastructure/Governance/SitePermissionGateway.cs`. READ `src/App.Workers.Permissions/PermissionsCopyService.cs:58-145` for the exact PnP load pattern, then implement `GetAsync(connection, siteUrl, ct)`:
- `var ctx = await _contexts.GetOrCreateAsync(connection, ct)` (NOTE: the provider keys context by connection; this gateway audits the *connected* source site. For SP2, the collector passes the connection + each crawled site URL — if `IPnPContextProvider` cannot create a context for an arbitrary site URL under one connection, the gateway audits `connection`'s own web only and the collector should be given the connection's site. The plan's Task 6 wires the scan to pass the connected site; broad multi-site context creation is a documented limitation to refine later. Implement `GetAsync` to load the context for `connection` and audit its `Web`.)
- Load `web.RoleAssignments.QueryProperties(ra => ra.PrincipalId, ra => ra.RoleDefinitions.QueryProperties(rd => rd.Name, rd => rd.RoleTypeKind))` + `web.SiteUsers`(Id, LoginName, Title, PrincipalType) + `web.SiteGroups`(Id, LoginName, Title) + `web.Lists.QueryProperties(l => l.Title, l => l.HasUniqueRoleAssignments, l => l.RoleAssignments.QueryProperties(...))`.
- For the web and each list with `HasUniqueRoleAssignments`, for each role assignment: resolve the principal from SiteUsers/SiteGroups by `PrincipalId` → name + `PrincipalKind` (map PnP `PrincipalType`: User→User, SharePointGroup→SharePointGroup, SecurityGroup→SecurityGroup, else Unknown); collect role names from `RoleDefinitions` (skip "Limited Access" and where `RoleTypeKind == RoleType.None`). Emit one `SiteRoleAssignment` per principal with its role-name list. ResourcePath = site url (Site scope) or `"{siteUrl}/{list.Title}"` (List scope).
- Catch per-list failures + log; never throw for a single list.

This gateway has NO unit test (live PnP); it is build- + smoke-verified.

- [ ] **Step 2: Register in DI**

In `AppHost.cs`, register `ISitePermissionGateway`→`SitePermissionGateway`, `IPermissionsCollector`→`PermissionsCollector` (singleton), near the other governance registrations. (App.Infrastructure may not reference App.Workers.Governance — if `PermissionsCollector` lives in the worker project, register it in AppHost which references both, like `IAuditStore`.)

- [ ] **Step 3: Build**

Run: `dotnet build LINKK.sln -c Debug` → 0 errors. (Confirm PnP property names compile against PnP.Core; adjust to match `PermissionsCopyService`.)

- [ ] **Step 4: Commit**

```bash
git add src/App.Infrastructure/Governance/SitePermissionGateway.cs src/App.Desktop/AppHost.cs
git commit -m "feat(governance): PnP site-permission gateway + DI"
```

---

## Task 5: PermissionsReadService

**Files:**
- Create: `src/App.Workers.Governance/Permissions/IPermissionsReadService.cs` + `PermissionsReadService.cs` + `PermissionsReport.cs`
- Modify: `src/App.Desktop/AppHost.cs` (DI)
- Test: `tests/App.Workers.Governance.Tests/PermissionsReadServiceTests.cs`

**Interfaces:**
- Consumes: `IAuditStore` (`GetLatestScanAsync`, `GetPermissionsAsync`), `PermissionsAggregates`.
- Produces: `record PermissionsReport { Guid? ScanId; DateTimeOffset? ScannedAt; IReadOnlyList<ForwardEntry> Forward; IReadOnlyList<AuditPermission> Raw; }`; `IPermissionsReadService.GetPermissionsAsync(Guid tenantId, ct) -> PermissionsReport`.

- [ ] **Step 1: Write the failing tests**

Create `tests/App.Workers.Governance.Tests/PermissionsReadServiceTests.cs` (substitute `IAuditStore`): no scan → empty report; a scan → `Forward` built from stored permissions + `Raw` populated. (Mirror `InventoryReadServiceTests`; confirm `AuditScanRecord` positional shape.)

- [ ] **Step 2: Run to verify it fails** — FAIL.

- [ ] **Step 3: Implement**

`PermissionsReadService.GetPermissionsAsync`: `GetLatestScanAsync`; if null → empty report; else `GetPermissionsAsync(scan.Id)` → `Raw`, `PermissionsAggregates.Forward(Raw)` → `Forward`, `ScannedAt = CompletedAt ?? StartedAt`. `ConfigureAwait(false)`.

- [ ] **Step 4: Run to verify it passes** — PASS. Register `IPermissionsReadService` in `AppHost.cs`.
- [ ] **Step 5: Commit**

```bash
git add src/App.Workers.Governance/Permissions/IPermissionsReadService.cs src/App.Workers.Governance/Permissions/PermissionsReadService.cs src/App.Workers.Governance/Permissions/PermissionsReport.cs src/App.Desktop/AppHost.cs tests/App.Workers.Governance.Tests/PermissionsReadServiceTests.cs
git commit -m "feat(governance): permissions read service (forward report)"
```

---

## Task 6: Pipeline integration (scan runs the permissions phase)

**Files:**
- Modify: `src/App.Workers.Governance/Scan/AuditScanScope.cs`, `AuditScanService.cs`
- Modify: `src/App.Desktop/ViewModels/GovernanceViewModel.cs` (run the Full scope)
- Test: `tests/App.Workers.Governance.Tests/AuditScanServiceTests.cs` (extend)

**Interfaces:**
- Produces: `AuditScanScope` gains `Full` (sites + groups + permissions); `AuditScanService` ctor gains `IPermissionsCollector` + the connection's sites are passed to it when scope == Full; `SavePermissionsAsync` called.

- [ ] **Step 1: Extend the failing test**

Add a case to `AuditScanServiceTests`: with scope `Full`, after sites/groups, the substitute `IPermissionsCollector.CollectAsync` is called and `store.SavePermissionsAsync` receives the collected rows; on a permissions error the scan is still marked Failed (same path). Substitute the collector. (Read the current `AuditScanService` ctor + test to extend without breaking the existing 2 cases.)

- [ ] **Step 2: Run to verify it fails** — FAIL (ctor/scope).

- [ ] **Step 3: Implement**

Add `Full` to `AuditScanScope`. `AuditScanService` ctor gains `IPermissionsCollector collector`. In `RunScanAsync`, after saving sites/groups, when `scope == AuditScanScope.Full`: `var perms = await _collector.CollectAsync(connection, catalog.Sites, progress, ct); await _store.SavePermissionsAsync(scanId, perms, ct);` before `CompleteScanAsync`. Failure path unchanged (marks Failed with CancellationToken.None). Update `FactoryAuditScanService` (the per-scan factory in the worker project) to build + pass the collector. In `GovernanceViewModel.RunScanAsync`, pass `AuditScanScope.Full`.

- [ ] **Step 4: Run to verify it passes** — PASS. `dotnet build LINKK.sln -c Debug` → 0 errors.
- [ ] **Step 5: Commit**

```bash
git add src/App.Workers.Governance/Scan/ src/App.Desktop/ViewModels/GovernanceViewModel.cs tests/App.Workers.Governance.Tests/AuditScanServiceTests.cs
git commit -m "feat(governance): scan pipeline runs the permissions phase (Full scope)"
```

---

## Task 7: Permissions UI section

**Files:**
- Modify: `src/App.Desktop/ViewModels/GovernanceViewModel.cs`, `src/App.Desktop/Views/GovernanceView.axaml`

**Interfaces:**
- Consumes: `IPermissionsReadService.GetPermissionsAsync`, `PermissionsAggregates.ReverseFor`.
- Produces: VM permissions state (forward rows + reverse lookup) + a Permissions section in the view.

- [ ] **Step 1: VM**

Add `IPermissionsReadService permissions` ctor dep. Load it in `LoadLatestSnapshotAsync`: build forward display rows (`PermissionRow { ResourcePath, ScopeText, PrincipalName, KindText, RolesText }` — row-projection, pre-formatted, like SP1) into `ObservableCollection<PermissionRow> Permissions` from `report.Forward` (flatten resource→principal→roles into rows); keep `report.Raw` for the reverse lookup. Add `[ObservableProperty] string _principalQuery = ""`; `OnPrincipalQueryChanged` re-runs `PermissionsAggregates.ReverseFor(_raw, value)` and projects into `ObservableCollection<ReverseRow> ReverseResults` (`{ ResourcePath, ScopeText, RolesText }`). `HasPermissions` gate. Keep VM Avalonia-agnostic.

- [ ] **Step 2: View**

Add a "Permissions" section (visible when `HasPermissions`): a forward `ItemsControl` (columns Ressource, Portée, Principal, Type, Rôles) with a filter; and a **reverse lookup** — a `TextBox` (`PlaceholderText="Rechercher un utilisateur…"`, bound `PrincipalQuery`) + a results `ItemsControl` bound to `ReverseResults` (Ressource, Portée, Rôles). Reuse the SP1 table pattern + classes. `PlaceholderText` not `Watermark`.

- [ ] **Step 3: Build + smoke**

Run: `dotnet build LINKK.sln -c Debug` (0 errors, no new warnings). Launch, open Gouvernance: the Permissions section renders empty without a snapshot; typing in the reverse box doesn't error. No startup/XAML exception. Close.

- [ ] **Step 4: Commit**

```bash
git add src/App.Desktop/ViewModels/GovernanceViewModel.cs src/App.Desktop/Views/GovernanceView.axaml
git commit -m "feat(governance): permissions section (forward table + reverse lookup)"
```

---

## Task 8: Full-suite verification

- [ ] **Step 1: Build** — `dotnet build LINKK.sln -c Debug` → 0 errors.
- [ ] **Step 2: Tests** — `dotnet test LINKK.sln -c Debug` → all pass incl. the new permissions tests; `dotnet test broker/tests/LINKK.Broker.Tests` → pass.
- [ ] **Step 3: Smoke** — launch, open Gouvernance, confirm Permissions section + reverse lookup render (empty without a snapshot), DI resolves, no exception.
- [ ] **Step 4: Commit fixups** — `git commit -am "test(governance): permissions verification fixups"` (if needed).

---

## Self-Review Notes

- **Spec coverage:** model+store+migration (T1), aggregates (T2), collector (T3), real gateway+DI (T4), read service (T5), pipeline (T6), UI (T7), verify (T8). All spec components mapped.
- **Testability:** aggregates + collector (over seam) + read service + schema/store are unit-tested; the real PnP gateway + UI are build/smoke-verified — flagged in T4/T7.
- **Type consistency:** `AuditPermission`/`PermissionScope`/`PrincipalKind`/`SiteRoleAssignment`, `ISitePermissionGateway`/`IPermissionsCollector`, the `Forward/Reverse/ReverseFor` records, `IPermissionsReadService`/`PermissionsReport`, the `IAuditStore` permission methods, and `AuditScanScope.Full` are referenced identically across tasks.
- **Flagged verification points:** PnP property names vs `PermissionsCopyService` (T4); `AuditScanRecord` shape + the current `AuditScanService`/`GovernanceViewModel` ctors (T5/T6); the per-connection PnP context limitation (T4 — SP2 audits the connected site; broad multi-site context creation is a documented later refinement).
- **Back-compat:** additive migration 2 (existing snapshot tables unchanged); the scan default scope can stay sites+groups with `Full` opt-in for permissions; no migration/other-pillar code touched.
- **Known limitation:** the per-connection PnP context means SP2 audits the connected site's web + lists; auditing *every* tenant site's permissions under one app-only identity needs per-site context creation (the foundation's broker app-only token is per-resource, so this is feasible but wired as a refinement). Documented, not silently dropped.
