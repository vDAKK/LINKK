# Governance Inventory Pillar Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Turn the SP0 tenant snapshot into a usable inventory report — summary cards + sortable/filterable Sites and Groups tables on the Gouvernance screen — plus a cheap batched Graph `$count` enrichment for group member/owner counts.

**Architecture:** A pure `InventoryAggregates` (totals, storage, type breakdown, filter) + an `IInventoryReadService` over the SP0 `IAuditStore` produce an `InventoryReport`. `GovernanceViewModel`/`GovernanceView` render it with the existing `ItemsControl`+`Grid` table pattern (no new dependency). `GraphGroupsGateway` is extended with `$count` enrichment.

**Tech Stack:** .NET 10, C#, Microsoft.Graph 5.56.0, xUnit + FluentAssertions + NSubstitute, Avalonia 12 + CommunityToolkit.Mvvm.

## Global Constraints

- Target `net10.0`; non-test projects `TreatWarningsAsErrors=true`; Central Package Management.
- Reuse SP0 types: `AuditSite`, `AuditGroup` (`LINKK.Workers.Governance.Crawl`), `IAuditStore` (`LINKK.Workers.Governance.Store`), `IGraphGroupsGateway`/`GraphGroupDto`.
- No new desktop UI dependency — tables use the existing `ItemsControl` + `Grid ColumnDefinitions` pattern from `src/App.Desktop/Views/AssessmentView.axaml`.
- French UI copy; English code/comments. `PlaceholderText` (not `Watermark`).
- Aggregation/filter logic stays in pure `InventoryAggregates` (unit-tested); UI build/smoke-verified.
- Graph `$count` enrichment lives only in `GraphGroupsGateway`; null counts are the honest fallback (no per-group call).

---

## File Structure

**Create:**
- `src/App.Workers.Governance/Inventory/InventoryReport.cs` — `InventoryReport`, `InventorySummary`.
- `src/App.Workers.Governance/Inventory/InventoryAggregates.cs` — pure `Summarize`/`FilterSites`/`FilterGroups`.
- `src/App.Workers.Governance/Inventory/IInventoryReadService.cs` + `InventoryReadService.cs`.
- `tests/App.Workers.Governance.Tests/InventoryAggregatesTests.cs`, `InventoryReadServiceTests.cs`.

**Modify:**
- `src/App.Workers.Governance/Crawl/GraphGateways.cs` — `$count` enrichment in `GraphGroupsGateway`.
- `src/App.Infrastructure/InfrastructureServiceCollectionExtensions.cs` — register `IInventoryReadService`.
- `src/App.Desktop/ViewModels/GovernanceViewModel.cs` — inventory state + load via read service.
- `src/App.Desktop/Views/GovernanceView.axaml` — summary cards + Sites/Groups tables + filters.

---

## Task 1: Inventory read model + pure aggregates

**Files:**
- Create: `src/App.Workers.Governance/Inventory/InventoryReport.cs`, `InventoryAggregates.cs`
- Test: `tests/App.Workers.Governance.Tests/InventoryAggregatesTests.cs`

**Interfaces:**
- Consumes: `AuditSite`, `AuditGroup`.
- Produces: `InventoryReport` { `Guid? ScanId`, `DateTimeOffset? ScannedAt`, `IReadOnlyList<AuditSite> Sites`, `IReadOnlyList<AuditGroup> Groups`, `InventorySummary Summary` }; `InventorySummary` { `int SiteCount`, `int GroupCount`, `long TotalStorageBytes`, `int TeamsConnectedCount`, `IReadOnlyDictionary<string,int> GroupsByType` }; `static InventoryAggregates.Summarize(sites, groups) -> InventorySummary`, `FilterSites(sites, string? text) -> IReadOnlyList<AuditSite>`, `FilterGroups(groups, string? text) -> IReadOnlyList<AuditGroup>`.

- [ ] **Step 1: Write the failing tests**

Create `tests/App.Workers.Governance.Tests/InventoryAggregatesTests.cs`:

```csharp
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
```

- [ ] **Step 2: Run to verify it fails**

Run: `dotnet test tests/App.Workers.Governance.Tests --filter InventoryAggregatesTests`
Expected: FAIL — types missing.

- [ ] **Step 3: Create the records**

Create `src/App.Workers.Governance/Inventory/InventoryReport.cs`:

```csharp
using LINKK.Workers.Governance.Crawl;

namespace LINKK.Workers.Governance.Inventory;

public sealed record InventoryReport
{
    public required Guid? ScanId { get; init; }
    public required DateTimeOffset? ScannedAt { get; init; }
    public required IReadOnlyList<AuditSite> Sites { get; init; }
    public required IReadOnlyList<AuditGroup> Groups { get; init; }
    public required InventorySummary Summary { get; init; }
}

public sealed record InventorySummary
{
    public required int SiteCount { get; init; }
    public required int GroupCount { get; init; }
    public required long TotalStorageBytes { get; init; }
    public required int TeamsConnectedCount { get; init; }
    public required IReadOnlyDictionary<string, int> GroupsByType { get; init; }
}
```

- [ ] **Step 4: Create the aggregates**

Create `src/App.Workers.Governance/Inventory/InventoryAggregates.cs`:

```csharp
using LINKK.Workers.Governance.Crawl;

namespace LINKK.Workers.Governance.Inventory;

/// <summary>Pure inventory math over a snapshot — no I/O, unit-testable.</summary>
public static class InventoryAggregates
{
    public static InventorySummary Summarize(IReadOnlyList<AuditSite> sites, IReadOnlyList<AuditGroup> groups) => new()
    {
        SiteCount = sites.Count,
        GroupCount = groups.Count,
        TotalStorageBytes = sites.Sum(s => s.StorageUsedBytes ?? 0L),
        TeamsConnectedCount = sites.Count(s => s.IsTeamsConnected),
        GroupsByType = groups
            .GroupBy(g => g.GroupType, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal),
    };

    public static IReadOnlyList<AuditSite> FilterSites(IReadOnlyList<AuditSite> sites, string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return sites;
        return sites.Where(s =>
            Contains(s.Title, text) || Contains(s.Url, text) || Contains(s.Template, text)).ToList();
    }

    public static IReadOnlyList<AuditGroup> FilterGroups(IReadOnlyList<AuditGroup> groups, string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return groups;
        return groups.Where(g =>
            Contains(g.DisplayName, text) || Contains(g.GroupType, text) || Contains(g.Visibility, text)).ToList();
    }

    private static bool Contains(string? value, string text) =>
        value is not null && value.Contains(text, StringComparison.OrdinalIgnoreCase);
}
```

- [ ] **Step 5: Run to verify it passes**

Run: `dotnet test tests/App.Workers.Governance.Tests --filter InventoryAggregatesTests`
Expected: PASS (4).

- [ ] **Step 6: Commit**

```bash
git add src/App.Workers.Governance/Inventory/InventoryReport.cs src/App.Workers.Governance/Inventory/InventoryAggregates.cs tests/App.Workers.Governance.Tests/InventoryAggregatesTests.cs
git commit -m "feat(governance): inventory report model + pure aggregates"
```

---

## Task 2: InventoryReadService

**Files:**
- Create: `src/App.Workers.Governance/Inventory/IInventoryReadService.cs`, `InventoryReadService.cs`
- Test: `tests/App.Workers.Governance.Tests/InventoryReadServiceTests.cs`

**Interfaces:**
- Consumes: `IAuditStore` (`GetLatestScanAsync(tenantId) -> AuditScanRecord?`, `GetSitesAsync(scanId)`, `GetGroupsAsync(scanId)`), `InventoryAggregates`, `InventoryReport`.
- Produces: `interface IInventoryReadService { Task<InventoryReport> GetLatestInventoryAsync(Guid tenantId, CancellationToken ct); }`.

- [ ] **Step 1: Write the failing tests**

Create `tests/App.Workers.Governance.Tests/InventoryReadServiceTests.cs`:

```csharp
using LINKK.Workers.Governance.Crawl;
using LINKK.Workers.Governance.Inventory;
using LINKK.Workers.Governance.Store;
using NSubstitute;

namespace LINKK.Workers.Governance.Tests;

public sealed class InventoryReadServiceTests
{
    [Fact]
    public async Task No_scan_returns_empty_report()
    {
        var store = Substitute.For<IAuditStore>();
        store.GetLatestScanAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns((AuditScanRecord?)null);

        var report = await new InventoryReadService(store).GetLatestInventoryAsync(Guid.NewGuid(), default);

        report.ScanId.Should().BeNull();
        report.Sites.Should().BeEmpty();
        report.Summary.SiteCount.Should().Be(0);
    }

    [Fact]
    public async Task Scan_returns_report_with_summary()
    {
        var tenant = Guid.NewGuid();
        var scanId = Guid.NewGuid();
        var store = Substitute.For<IAuditStore>();
        store.GetLatestScanAsync(tenant, Arg.Any<CancellationToken>())
            .Returns(new AuditScanRecord(scanId, tenant, "SitesAndGroups", DateTimeOffset.UnixEpoch,
                DateTimeOffset.UnixEpoch, "Completed", 1, 1, null));
        store.GetSitesAsync(scanId, Arg.Any<CancellationToken>())
            .Returns(new[] { new AuditSite { SiteId = "s", Url = "u", Title = "S", StorageUsedBytes = 100, IsTeamsConnected = true } });
        store.GetGroupsAsync(scanId, Arg.Any<CancellationToken>())
            .Returns(new[] { new AuditGroup { GroupId = "g", DisplayName = "G", GroupType = "Unified" } });

        var report = await new InventoryReadService(store).GetLatestInventoryAsync(tenant, default);

        report.ScanId.Should().Be(scanId);
        report.Sites.Should().ContainSingle();
        report.Summary.TotalStorageBytes.Should().Be(100);
        report.Summary.TeamsConnectedCount.Should().Be(1);
        report.Summary.GroupsByType["Unified"].Should().Be(1);
    }
}
```

> Confirm the real `AuditScanRecord` constructor/positional shape from `src/App.Workers.Governance/Store/AuditScanRecord.cs` before running; adjust the test literal if the field order differs.

- [ ] **Step 2: Run to verify it fails**

Run: `dotnet test tests/App.Workers.Governance.Tests --filter InventoryReadServiceTests`
Expected: FAIL — service missing.

- [ ] **Step 3: Implement**

Create `IInventoryReadService.cs` (interface) and `InventoryReadService.cs`:

```csharp
using LINKK.Workers.Governance.Store;

namespace LINKK.Workers.Governance.Inventory;

public sealed class InventoryReadService : IInventoryReadService
{
    private readonly IAuditStore _store;
    public InventoryReadService(IAuditStore store) => _store = store;

    public async Task<InventoryReport> GetLatestInventoryAsync(Guid tenantId, CancellationToken ct)
    {
        var scan = await _store.GetLatestScanAsync(tenantId, ct).ConfigureAwait(false);
        if (scan is null)
        {
            return new InventoryReport
            {
                ScanId = null, ScannedAt = null, Sites = [], Groups = [],
                Summary = InventoryAggregates.Summarize([], []),
            };
        }

        var sites = await _store.GetSitesAsync(scan.Id, ct).ConfigureAwait(false);
        var groups = await _store.GetGroupsAsync(scan.Id, ct).ConfigureAwait(false);
        return new InventoryReport
        {
            ScanId = scan.Id,
            ScannedAt = scan.CompletedAt ?? scan.StartedAt,
            Sites = sites,
            Groups = groups,
            Summary = InventoryAggregates.Summarize(sites, groups),
        };
    }
}
```

- [ ] **Step 4: Run to verify it passes**

Run: `dotnet test tests/App.Workers.Governance.Tests --filter InventoryReadServiceTests`
Expected: PASS (2).

- [ ] **Step 5: Commit**

```bash
git add src/App.Workers.Governance/Inventory/IInventoryReadService.cs src/App.Workers.Governance/Inventory/InventoryReadService.cs tests/App.Workers.Governance.Tests/InventoryReadServiceTests.cs
git commit -m "feat(governance): inventory read service over the audit store"
```

---

## Task 3: Group count enrichment + DI

**Files:**
- Modify: `src/App.Workers.Governance/Crawl/GraphGateways.cs` (GraphGroupsGateway)
- Modify: `src/App.Infrastructure/InfrastructureServiceCollectionExtensions.cs`

**Interfaces:**
- Produces: `IInventoryReadService`→`InventoryReadService` registered in `AddLinkkGovernance`; `GraphGroupsGateway` populates `GraphGroupDto.MemberCount`/`OwnerCount` when Graph returns the `$count` annotations.

- [ ] **Step 1: Register the read service**

In `AddLinkkGovernance` (`InfrastructureServiceCollectionExtensions.cs`), after the audit store registration, add:

```csharp
        services.AddSingleton<LINKK.Workers.Governance.Inventory.IInventoryReadService,
            LINKK.Workers.Governance.Inventory.InventoryReadService>();
```

- [ ] **Step 2: Enrich group counts (gateway-only)**

In `GraphGroupsGateway.GetGroupsAsync` (`GraphGateways.cs`), set the groups request to ask for counts: add `ConsistencyLevel: eventual` header and `$count=true`, and request the member/owner counts the way Graph 5.56 exposes them (e.g. `$expand=members($count=true),owners($count=true)` is not supported; use the `members@odata.count`/`owners@odata.count` annotations available when `$count=true` + `ConsistencyLevel: eventual`, reading them off the returned group entities' `AdditionalData`). Map any retrieved counts into `GraphGroupDto.MemberCount`/`OwnerCount`. If the annotations aren't present, leave them null and `_logger.LogDebug` once. Do NOT add a per-group `members/$count` call. This is gateway-only; the crawler + its tests are unchanged.

> Confirm the exact Graph 5.56 mechanism for collection counts on `/groups` against the SDK. If counts cannot be obtained without per-group calls, leave both null (the inventory UI shows "—") and note it in the report — do NOT add N calls. The pillar's value (the tables) does not depend on counts being populated.

- [ ] **Step 3: Build + tests**

Run: `dotnet build LINKK.sln -c Debug` (0 errors). Run `dotnet test tests/App.Workers.Governance.Tests` (all pass — gateway change has no unit test; the read/aggregate tests are unaffected).

- [ ] **Step 4: Commit**

```bash
git add src/App.Workers.Governance/Crawl/GraphGateways.cs src/App.Infrastructure/InfrastructureServiceCollectionExtensions.cs
git commit -m "feat(governance): batched group $count enrichment + register inventory read service"
```

---

## Task 4: Inventory UI on the Gouvernance screen

**Files:**
- Modify: `src/App.Desktop/ViewModels/GovernanceViewModel.cs`
- Modify: `src/App.Desktop/Views/GovernanceView.axaml`

**Interfaces:**
- Consumes: `IInventoryReadService.GetLatestInventoryAsync`, `InventoryAggregates.FilterSites/FilterGroups`, `AuditSite`, `AuditGroup`.
- Produces: `GovernanceViewModel` gains `IInventoryReadService` ctor dep, `ObservableCollection<AuditSite> Sites`, `ObservableCollection<AuditGroup> Groups`, summary observable props (`SiteCountText`/`GroupCountText`/`StorageText`/`TeamsText`), `SiteFilter`/`GroupFilter` strings re-filtering on change, and loads the inventory after a scan / on connection.

- [ ] **Step 1: Extend the ViewModel**

Read the current `GovernanceViewModel.cs`. Add `IInventoryReadService inventory` as a ctor parameter (DI already builds the VM; the new dep is registered). Replace the bare count fields with inventory state: keep `SiteCount`/`GroupCount` if present, add `StorageText` (formatted via the same byte-formatter pattern used in `AuditViewModel.FormatBytes` — copy it), `TeamsCount`, `ObservableCollection<AuditSite> Sites`, `ObservableCollection<AuditGroup> Groups`, kept full lists `_allSites`/`_allGroups`, and `[ObservableProperty] string _siteFilter`/`_groupFilter`. After a scan completes and in the existing `LoadLatestSnapshotAsync`, call `inventory.GetLatestInventoryAsync(tenantId, ct)`, populate the summary + `_allSites`/`_allGroups`, and apply the current filters (`InventoryAggregates.FilterSites/FilterGroups`) into the observable collections. Add `partial void OnSiteFilterChanged(string)` / `OnGroupFilterChanged(string)` that re-apply the filter. Keep the VM Avalonia-agnostic; sorting may be deferred to a follow-up (filtering is the SP1 must-have) — if adding sort, keep the sort state + comparison in the VM, not the view.

- [ ] **Step 2: Extend the View**

In `GovernanceView.axaml`: keep the scan button + progress + source hint. Add (visible when a snapshot exists): four summary cards (Sites, Groupes, Stockage total, Teams connectés) using the `card`/`card-pad`/`eyebrow` classes; a **Sites** section with a filter `TextBox` (`PlaceholderText="Filtrer les sites…"`, bound to `SiteFilter`) and an `ItemsControl` bound to `Sites` using the header-row + row `Grid ColumnDefinitions` pattern from `AssessmentView.axaml` (columns: Titre, Modèle, Stockage, Créé le, Teams); a **Groupes** section with its filter (`GroupFilter`) + an `ItemsControl` bound to `Groups` (columns: Nom, Type, Visibilité, Membres, Propriétaires, Créé le). Use `PlaceholderText` not `Watermark`. For Teams/booleans show a check glyph or "Oui/Non" via a converter that already exists (`BoolToBrushConverter`/`EnumToBoolConverter` — reuse, don't invent).

- [ ] **Step 3: Build + smoke**

Run: `dotnet build LINKK.sln -c Debug` (0 errors, no new warnings). Run the app, open Gouvernance: with no snapshot the tables are empty + the source/scan UI shows; typing in a filter box narrows the (empty) list without error. Confirm no startup/XAML exception. Close the app.

- [ ] **Step 4: Commit**

```bash
git add src/App.Desktop/ViewModels/GovernanceViewModel.cs src/App.Desktop/Views/GovernanceView.axaml
git commit -m "feat(governance): inventory tables + summary on the Gouvernance screen"
```

---

## Task 5: Full-suite verification

**Files:** none.

- [ ] **Step 1: Build** — `dotnet build LINKK.sln -c Debug` → 0 errors.
- [ ] **Step 2: Tests** — `dotnet test LINKK.sln -c Debug` → all pass incl. the new inventory tests; `dotnet test broker/tests/LINKK.Broker.Tests` → pass.
- [ ] **Step 3: Smoke** — launch, open Gouvernance, confirm the inventory tables + filters render (empty without a snapshot), DI resolves, no exception.
- [ ] **Step 4: Commit fixups** — `git commit -am "test(governance): inventory verification fixups"` (if needed).

---

## Self-Review Notes

- **Spec coverage:** read model + aggregates (T1), read service (T2), `$count` enrichment + DI (T3), inventory UI (T4), verification (T5). All spec components mapped.
- **Testability:** `InventoryAggregates` + `InventoryReadService` are unit-tested (substitute store); the gateway `$count` enrichment + UI are build/smoke-verified (no live-Graph/desktop test seam) — called out in T3/T4.
- **Type consistency:** `InventoryReport`/`InventorySummary`, `InventoryAggregates.Summarize/FilterSites/FilterGroups`, `IInventoryReadService.GetLatestInventoryAsync`, and the reused SP0 `AuditSite`/`AuditGroup`/`IAuditStore`/`GraphGroupDto` are referenced identically across tasks.
- **Flagged verification points:** `AuditScanRecord` positional shape (T2 test); Graph 5.56 `$count` mechanism (T3 gateway); `GovernanceViewModel` current shape + the byte-formatter + reused converters (T4).
- **Back-compat:** no schema change (reuses SP0 tables); the gateway change only populates previously-null counts; no migration/other-pillar code touched.
