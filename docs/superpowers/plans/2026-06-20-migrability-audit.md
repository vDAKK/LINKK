# Pre-migration Migrability Audit Dashboard — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Build the whole-site migrability dashboard behind the existing `AuditView` placeholder — a 0–100 score, volumétrie, and findings — on top of the existing assessment engine, with three new scanner checks.

**Architecture:** A thin `IMigrabilityAuditService` orchestrator (in `App.Workers.Discovery`) discovers all source lists via `IDiscoveryService`, assesses them via the reused `IAssessmentService`, and aggregates into a `MigrabilityReport`. Scoring and each new scanner check are extracted as **pure static helpers** so they are unit-testable without faking the PnP SDK context. `AuditViewModel`/`AuditView` are rewritten as the live dashboard.

**Tech Stack:** .NET 10, C#, PnP.Core (existing scan code), xUnit + FluentAssertions + NSubstitute, Avalonia 12 + CommunityToolkit.Mvvm.

## Global Constraints

- Target `net10.0`; non-test projects `TreatWarningsAsErrors=true` — code must be warning-clean.
- Central Package Management is on (`Directory.Packages.props`) — no inline versions in csproj; reference packages by `<PackageReference Include="..." />` (version comes from the central file). No new packages are needed.
- Nullable + ImplicitUsings enabled. Code identifiers/comments in English; UI copy in French (match existing views).
- Reuse existing types: `AssessmentFinding`, `AssessmentSeverity` (Info/Warning/Error), `AssessmentCategory` (Schema/Content/Permissions/Performance/Compatibility), `AssessmentProgress`, `AssessmentReport`, `DiscoveredItem`, `TenantConnection`.
- Score = `ListsTotal == 0 ? 100 : round(100 * ListsClean / ListsTotal)`; a list is *clean* iff it has zero findings of severity Error or Warning (Info does not dirty a list).
- The audit is read-only and advisory; it emits no `AuditEvent`s and persists nothing.
- The existing `AssessmentService` selected-scope contract and `AssessmentView` must keep working unchanged (new `AssessmentReport` fields are additive with defaults).

---

## File Structure

**Create:**
- `src/App.Workers.Discovery/Assessment/MigrabilityReport.cs` — the aggregate report record.
- `src/App.Workers.Discovery/Assessment/IMigrabilityAuditService.cs` — orchestrator interface.
- `src/App.Workers.Discovery/Assessment/MigrabilityScoring.cs` — pure scoring helpers.
- `src/App.Workers.Discovery/Assessment/MigrabilityAuditService.cs` — orchestrator implementation.
- `src/App.Workers.Discovery/Assessment/AssessmentChecks.cs` — pure decision helpers for the three new checks.
- `tests/App.Workers.Discovery.Tests/App.Workers.Discovery.Tests.csproj` — new unit test project.
- `tests/App.Workers.Discovery.Tests/MigrabilityScoringTests.cs`
- `tests/App.Workers.Discovery.Tests/MigrabilityAuditServiceTests.cs`
- `tests/App.Workers.Discovery.Tests/AssessmentChecksTests.cs`

**Modify:**
- `src/App.Workers.Discovery/Assessment/AssessmentReport.cs` — add `TotalBytes`, `SizeSampled`.
- `src/App.Workers.Discovery/Assessment/AssessmentService.cs` — wire the three new checks (via `AssessmentChecks`) + volumétrie aggregation.
- `src/App.Desktop/AppHost.cs` — register `IMigrabilityAuditService`.
- `src/App.Desktop/ViewModels/AuditViewModel.cs` — rewrite as the dashboard VM.
- `src/App.Desktop/Views/AuditView.axaml` — rewrite as the live dashboard.
- `src/App.Desktop/Views/AuditView.axaml.cs` — unchanged unless code-behind needed (keep minimal).
- `src/App.Desktop/ViewModels/ShellViewModel.cs` — push the source connection into `AuditViewModel` on navigation.
- `LINKK.sln` — add the new test project.

---

## Task 1: MigrabilityReport + scoring helpers

**Files:**
- Create: `src/App.Workers.Discovery/Assessment/MigrabilityReport.cs`
- Create: `src/App.Workers.Discovery/Assessment/MigrabilityScoring.cs`
- Create: `tests/App.Workers.Discovery.Tests/App.Workers.Discovery.Tests.csproj`
- Create: `tests/App.Workers.Discovery.Tests/MigrabilityScoringTests.cs`
- Modify: `LINKK.sln`

**Interfaces:**
- Consumes: `AssessmentFinding`, `AssessmentSeverity` (existing, `LINKK.Workers.Discovery.Assessment`).
- Produces:
  - `record MigrabilityReport { int Score; int ListsTotal; int ListsClean; int ItemsScanned; long TotalBytes; bool SizeSampled; IReadOnlyList<AssessmentFinding> Findings; TimeSpan Duration; int Blocking; int Warnings; }`
  - `static class MigrabilityScoring` with `int CleanLists(IReadOnlyList<AssessmentFinding> findings, int listsTotal)` and `int Score(int listsTotal, int listsClean)`.

- [ ] **Step 1: Create the test project**

Create `tests/App.Workers.Discovery.Tests/App.Workers.Discovery.Tests.csproj` (mirror `tests/App.Application.Tests/App.Application.Tests.csproj` — open that file and copy its structure, changing only the project reference). It must reference the production project:

```xml
<Project Sdk="Microsoft.NET.Sdk">

  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <IsPackable>false</IsPackable>
    <IsTestProject>true</IsTestProject>
  </PropertyGroup>

  <ItemGroup>
    <PackageReference Include="Microsoft.NET.Test.Sdk" />
    <PackageReference Include="xunit" />
    <PackageReference Include="xunit.runner.visualstudio" />
    <PackageReference Include="FluentAssertions" />
    <PackageReference Include="NSubstitute" />
    <PackageReference Include="coverlet.collector" />
  </ItemGroup>

  <ItemGroup>
    <ProjectReference Include="..\..\src\App.Workers.Discovery\App.Workers.Discovery.csproj" />
  </ItemGroup>

</Project>
```

> Verify the exact `<PackageReference>` set + any `GlobalUsings`/`Using` items against `tests/App.Application.Tests/App.Application.Tests.csproj` and copy them verbatim (e.g. if that project has `<Using Include="FluentAssertions" />` or an `ImplicitUsings` global, replicate it so `Should()` and `[Fact]` resolve). Add the project to the solution: `dotnet sln LINKK.sln add tests/App.Workers.Discovery.Tests/App.Workers.Discovery.Tests.csproj`.

- [ ] **Step 2: Write the failing tests**

Create `tests/App.Workers.Discovery.Tests/MigrabilityScoringTests.cs`:

```csharp
using LINKK.Workers.Discovery.Assessment;

namespace LINKK.Workers.Discovery.Tests;

public sealed class MigrabilityScoringTests
{
    private static AssessmentFinding F(string list, AssessmentSeverity sev) => new()
    {
        Severity = sev,
        Category = AssessmentCategory.Schema,
        ListTitle = list,
        Title = "t",
        Detail = "d",
    };

    [Fact]
    public void CleanLists_counts_lists_without_error_or_warning()
    {
        var findings = new List<AssessmentFinding>
        {
            F("A", AssessmentSeverity.Error),
            F("B", AssessmentSeverity.Warning),
            F("C", AssessmentSeverity.Info),   // Info does not dirty
        };
        // 5 lists total; A and B are dirty; C + two unflagged lists are clean = 3
        MigrabilityScoring.CleanLists(findings, listsTotal: 5).Should().Be(3);
    }

    [Fact]
    public void CleanLists_dedupes_multiple_findings_on_same_list()
    {
        var findings = new List<AssessmentFinding>
        {
            F("A", AssessmentSeverity.Error),
            F("A", AssessmentSeverity.Warning),
        };
        MigrabilityScoring.CleanLists(findings, listsTotal: 2).Should().Be(1);
    }

    [Fact]
    public void CleanLists_never_negative()
    {
        var findings = new List<AssessmentFinding> { F("A", AssessmentSeverity.Error), F("B", AssessmentSeverity.Error) };
        MigrabilityScoring.CleanLists(findings, listsTotal: 1).Should().Be(0);
    }

    [Theory]
    [InlineData(0, 0, 100)]   // no lists → perfect
    [InlineData(4, 4, 100)]   // all clean
    [InlineData(4, 2, 50)]    // half
    [InlineData(3, 1, 33)]    // rounding
    [InlineData(3, 2, 67)]    // rounding
    public void Score_is_clean_ratio_rounded(int total, int clean, int expected)
    {
        MigrabilityScoring.Score(total, clean).Should().Be(expected);
    }
}
```

- [ ] **Step 3: Run to verify it fails**

Run: `dotnet test tests/App.Workers.Discovery.Tests`
Expected: FAIL — `MigrabilityReport` / `MigrabilityScoring` do not exist (compile error).

- [ ] **Step 4: Create the report record**

Create `src/App.Workers.Discovery/Assessment/MigrabilityReport.cs`:

```csharp
namespace LINKK.Workers.Discovery.Assessment;

/// <summary>
/// Whole-site migrability audit result: a migrability score plus volumétrie and
/// the full set of per-list findings (reused from the selection-scoped engine).
/// Advisory only — the migration can still run.
/// </summary>
public sealed record MigrabilityReport
{
    public required int Score { get; init; }            // 0-100, ratio of clean lists
    public required int ListsTotal { get; init; }
    public required int ListsClean { get; init; }       // zero Error & zero Warning findings
    public required int ItemsScanned { get; init; }
    public required long TotalBytes { get; init; }       // aggregated library file sizes
    public required bool SizeSampled { get; init; }      // a list hit the 5000-item scan cap
    public required IReadOnlyList<AssessmentFinding> Findings { get; init; }
    public required TimeSpan Duration { get; init; }

    public int Blocking => Findings.Count(f => f.Severity == AssessmentSeverity.Error);
    public int Warnings => Findings.Count(f => f.Severity == AssessmentSeverity.Warning);
}
```

- [ ] **Step 5: Create the scoring helpers**

Create `src/App.Workers.Discovery/Assessment/MigrabilityScoring.cs`:

```csharp
namespace LINKK.Workers.Discovery.Assessment;

/// <summary>
/// Pure migrability-score math. Kept free of I/O so it is unit-testable without
/// the PnP SDK. The score is the share of "clean" lists — lists with no Error or
/// Warning finding (Info does not count against a list).
/// </summary>
public static class MigrabilityScoring
{
    /// <summary>
    /// Clean lists = total minus the number of distinct lists carrying at least
    /// one Error or Warning finding. Clamped to [0, listsTotal].
    /// </summary>
    public static int CleanLists(IReadOnlyList<AssessmentFinding> findings, int listsTotal)
    {
        var dirty = findings
            .Where(f => f.Severity is AssessmentSeverity.Error or AssessmentSeverity.Warning)
            .Select(f => f.ListTitle)
            .Distinct(StringComparer.Ordinal)
            .Count();
        var clean = listsTotal - dirty;
        return clean < 0 ? 0 : clean;
    }

    public static int Score(int listsTotal, int listsClean) =>
        listsTotal == 0 ? 100 : (int)Math.Round(100.0 * listsClean / listsTotal, MidpointRounding.AwayFromZero);
}
```

- [ ] **Step 6: Run to verify it passes**

Run: `dotnet test tests/App.Workers.Discovery.Tests`
Expected: PASS (8 tests).

- [ ] **Step 7: Commit**

```bash
git add src/App.Workers.Discovery/Assessment/MigrabilityReport.cs src/App.Workers.Discovery/Assessment/MigrabilityScoring.cs tests/App.Workers.Discovery.Tests/ LINKK.sln
git commit -m "feat(audit): migrability report + pure scoring helpers"
```

---

## Task 2: MigrabilityAuditService orchestrator

**Files:**
- Create: `src/App.Workers.Discovery/Assessment/IMigrabilityAuditService.cs`
- Create: `src/App.Workers.Discovery/Assessment/MigrabilityAuditService.cs`
- Test: `tests/App.Workers.Discovery.Tests/MigrabilityAuditServiceTests.cs`

**Interfaces:**
- Consumes: `IDiscoveryService.EnumerateListsAsync(TenantConnection, ct) -> IReadOnlyList<DiscoveredItem>`; `IAssessmentService.ScanAsync(TenantConnection, IReadOnlyCollection<Guid>, IProgress<AssessmentProgress>?, ct) -> AssessmentReport`; `MigrabilityScoring`; `MigrabilityReport`. `DiscoveredItem` has `Kind` (`DiscoveredItemKind.List`/`Library`), `ListId` (`Guid?`).
- Produces: `interface IMigrabilityAuditService { Task<MigrabilityReport> AuditSiteAsync(TenantConnection source, IProgress<AssessmentProgress>? progress, CancellationToken ct); }`.

- [ ] **Step 1: Write the failing tests**

Create `tests/App.Workers.Discovery.Tests/MigrabilityAuditServiceTests.cs`:

```csharp
using LINKK.Domain;
using LINKK.Workers.Discovery;
using LINKK.Workers.Discovery.Assessment;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace LINKK.Workers.Discovery.Tests;

public sealed class MigrabilityAuditServiceTests
{
    private static TenantConnection Conn() => new()
    {
        TenantId = Guid.NewGuid(),
        SiteUrl = "https://x.sharepoint.com/sites/s",
        DisplayName = "s",
    };

    private static DiscoveredItem List(string title, Guid id) => new()
    {
        Title = title, Url = "u", Kind = DiscoveredItemKind.List, ListId = id, ItemCount = 1,
    };

    private static AssessmentFinding F(string list, AssessmentSeverity sev) => new()
    {
        Severity = sev, Category = AssessmentCategory.Schema, ListTitle = list, Title = "t", Detail = "d",
    };

    private static (MigrabilityAuditService svc, IAssessmentService assess) Build(
        IReadOnlyList<DiscoveredItem> discovered, AssessmentReport report)
    {
        var discovery = Substitute.For<IDiscoveryService>();
        discovery.EnumerateListsAsync(Arg.Any<TenantConnection>(), Arg.Any<CancellationToken>())
            .Returns(discovered);
        var assess = Substitute.For<IAssessmentService>();
        assess.ScanAsync(Arg.Any<TenantConnection>(), Arg.Any<IReadOnlyCollection<Guid>>(),
                Arg.Any<IProgress<AssessmentProgress>?>(), Arg.Any<CancellationToken>())
            .Returns(report);
        return (new MigrabilityAuditService(discovery, assess, NullLogger<MigrabilityAuditService>.Instance), assess);
    }

    private static AssessmentReport Report(IReadOnlyList<AssessmentFinding> findings,
        int lists, int items, long bytes, bool sampled) => new()
    {
        Findings = findings, ListsScanned = lists, ItemsScanned = items,
        Duration = TimeSpan.FromSeconds(1), TotalBytes = bytes, SizeSampled = sampled,
    };

    [Fact]
    public async Task Audits_all_discovered_lists_and_scores_by_clean_ratio()
    {
        var a = Guid.NewGuid(); var b = Guid.NewGuid(); var c = Guid.NewGuid(); var d = Guid.NewGuid();
        var discovered = new[] { List("A", a), List("B", b), List("C", c), List("D", d) };
        var findings = new[] { F("A", AssessmentSeverity.Error), F("B", AssessmentSeverity.Warning) };
        var (svc, assess) = Build(discovered, Report(findings, lists: 4, items: 10, bytes: 2048, sampled: false));

        var result = await svc.AuditSiteAsync(Conn(), null, default);

        result.ListsTotal.Should().Be(4);
        result.ListsClean.Should().Be(2);    // C, D clean
        result.Score.Should().Be(50);
        result.ItemsScanned.Should().Be(10);
        result.TotalBytes.Should().Be(2048);
        result.SizeSampled.Should().BeFalse();
        result.Findings.Should().HaveCount(2);

        // Only list/library ids with a ListId are forwarded to the scan.
        await assess.Received(1).ScanAsync(Arg.Any<TenantConnection>(),
            Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.Count == 4),
            Arg.Any<IProgress<AssessmentProgress>?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Empty_site_scores_100()
    {
        var (svc, _) = Build([], Report([], lists: 0, items: 0, bytes: 0, sampled: false));
        var result = await svc.AuditSiteAsync(Conn(), null, default);
        result.Score.Should().Be(100);
        result.ListsTotal.Should().Be(0);
    }

    [Fact]
    public async Task Skips_discovered_entries_without_a_list_id()
    {
        var a = Guid.NewGuid();
        var discovered = new[]
        {
            List("A", a),
            new DiscoveredItem { Title = "ct", Url = "u", Kind = DiscoveredItemKind.ContentType }, // no ListId
        };
        var (svc, assess) = Build(discovered, Report([], lists: 1, items: 0, bytes: 0, sampled: false));

        var result = await svc.AuditSiteAsync(Conn(), null, default);

        result.ListsTotal.Should().Be(1);
        await assess.Received(1).ScanAsync(Arg.Any<TenantConnection>(),
            Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.Count == 1 && ids.Contains(a)),
            Arg.Any<IProgress<AssessmentProgress>?>(), Arg.Any<CancellationToken>());
    }
}
```

> Confirm `TenantConnection`'s real required properties before running (the
> orchestrator never reads them, but the test must construct a valid instance).
> `AssessmentService` history shows `TenantConnection` has `TenantId`, `SiteUrl`,
> `DisplayName` — adjust if the real record differs.

- [ ] **Step 2: Run to verify it fails**

Run: `dotnet test tests/App.Workers.Discovery.Tests --filter MigrabilityAuditServiceTests`
Expected: FAIL — `IMigrabilityAuditService` / `MigrabilityAuditService` do not exist. (Also requires `AssessmentReport.TotalBytes`/`SizeSampled` — if those aren't added yet, this test references them; add the report fields here as part of making it compile, OR sequence Task 3's report-field step first. **Decision:** add the two `AssessmentReport` fields in this task's Step 3 so the orchestrator + its test compile; Task 3 only wires the scanner to populate them.)

- [ ] **Step 3: Add the report fields (additive, back-compatible)**

In `src/App.Workers.Discovery/Assessment/AssessmentReport.cs`, add to the `AssessmentReport` record (after `Duration`):

```csharp
    public long TotalBytes { get; init; }
    public bool SizeSampled { get; init; }
```

(They default to `0`/`false`, so the existing `AssessmentService.ScanAsync` and `AssessmentView` keep compiling unchanged.)

- [ ] **Step 4: Create the interface**

Create `src/App.Workers.Discovery/Assessment/IMigrabilityAuditService.cs`:

```csharp
using LINKK.Domain;

namespace LINKK.Workers.Discovery.Assessment;

public interface IMigrabilityAuditService
{
    /// <summary>
    /// Discovers every list/library on the source site and assesses them, returning
    /// a whole-site migrability report (score, volumétrie, findings). Advisory only.
    /// </summary>
    Task<MigrabilityReport> AuditSiteAsync(
        TenantConnection source,
        IProgress<AssessmentProgress>? progress,
        CancellationToken cancellationToken);
}
```

- [ ] **Step 5: Implement the orchestrator**

Create `src/App.Workers.Discovery/Assessment/MigrabilityAuditService.cs`:

```csharp
using System.Diagnostics;
using LINKK.Domain;
using Microsoft.Extensions.Logging;

namespace LINKK.Workers.Discovery.Assessment;

public sealed class MigrabilityAuditService : IMigrabilityAuditService
{
    private readonly IDiscoveryService _discovery;
    private readonly IAssessmentService _assessment;
    private readonly ILogger<MigrabilityAuditService> _logger;

    public MigrabilityAuditService(
        IDiscoveryService discovery,
        IAssessmentService assessment,
        ILogger<MigrabilityAuditService> logger)
    {
        _discovery = discovery;
        _assessment = assessment;
        _logger = logger;
    }

    public async Task<MigrabilityReport> AuditSiteAsync(
        TenantConnection source,
        IProgress<AssessmentProgress>? progress,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();

        var discovered = await _discovery.EnumerateListsAsync(source, cancellationToken).ConfigureAwait(false);
        var listIds = discovered
            .Where(d => d.Kind is DiscoveredItemKind.List or DiscoveredItemKind.Library && d.ListId is not null)
            .Select(d => d.ListId!.Value)
            .ToList();

        var listsTotal = listIds.Count;

        var report = await _assessment
            .ScanAsync(source, listIds, progress, cancellationToken)
            .ConfigureAwait(false);

        var clean = MigrabilityScoring.CleanLists(report.Findings, listsTotal);
        var score = MigrabilityScoring.Score(listsTotal, clean);

        _logger.LogInformation(
            "Migrability audit: lists={Lists} clean={Clean} score={Score} items={Items} bytes={Bytes} sampled={Sampled}",
            listsTotal, clean, score, report.ItemsScanned, report.TotalBytes, report.SizeSampled);

        return new MigrabilityReport
        {
            Score = score,
            ListsTotal = listsTotal,
            ListsClean = clean,
            ItemsScanned = report.ItemsScanned,
            TotalBytes = report.TotalBytes,
            SizeSampled = report.SizeSampled,
            Findings = report.Findings,
            Duration = stopwatch.Elapsed,
        };
    }
}
```

- [ ] **Step 6: Run to verify it passes**

Run: `dotnet test tests/App.Workers.Discovery.Tests`
Expected: PASS (Task 1's 8 + these 3 = 11 tests).

- [ ] **Step 7: Commit**

```bash
git add src/App.Workers.Discovery/Assessment/IMigrabilityAuditService.cs src/App.Workers.Discovery/Assessment/MigrabilityAuditService.cs src/App.Workers.Discovery/Assessment/AssessmentReport.cs tests/App.Workers.Discovery.Tests/MigrabilityAuditServiceTests.cs
git commit -m "feat(audit): whole-site migrability audit orchestrator"
```

---

## Task 3: Scanner extensions (pure check helpers + wiring + volumétrie)

**Files:**
- Create: `src/App.Workers.Discovery/Assessment/AssessmentChecks.cs`
- Modify: `src/App.Workers.Discovery/Assessment/AssessmentService.cs`
- Test: `tests/App.Workers.Discovery.Tests/AssessmentChecksTests.cs`

**Interfaces:**
- Consumes: `AssessmentFinding`, `AssessmentSeverity`, `AssessmentCategory`, `PnP.Core.Model.SharePoint.FieldType`.
- Produces: `static class AssessmentChecks` with:
  - `AssessmentFinding? GeolocationField(string listTitle, string fieldTitle, string internalName, FieldType kind)`
  - `AssessmentFinding? UniquePermissions(string listTitle, int uniqueItemCount, int itemCount, int scanCap)`
  - `AssessmentFinding? CustomForm(string listTitle, bool formCustomized)`

- [ ] **Step 1: Write the failing tests**

Create `tests/App.Workers.Discovery.Tests/AssessmentChecksTests.cs`:

```csharp
using LINKK.Workers.Discovery.Assessment;
using PnP.Core.Model.SharePoint;

namespace LINKK.Workers.Discovery.Tests;

public sealed class AssessmentChecksTests
{
    [Fact]
    public void GeolocationField_flags_geolocation_as_warning()
    {
        var f = AssessmentChecks.GeolocationField("Sites", "Position", "Position", FieldType.Geolocation);
        f.Should().NotBeNull();
        f!.Severity.Should().Be(AssessmentSeverity.Warning);
        f.Category.Should().Be(AssessmentCategory.Compatibility);
        f.ListTitle.Should().Be("Sites");
    }

    [Fact]
    public void GeolocationField_ignores_other_types()
    {
        AssessmentChecks.GeolocationField("L", "T", "T", FieldType.Text).Should().BeNull();
    }

    [Fact]
    public void UniquePermissions_flags_when_count_positive()
    {
        var f = AssessmentChecks.UniquePermissions("Docs", uniqueItemCount: 240, itemCount: 1000, scanCap: 5000);
        f.Should().NotBeNull();
        f!.Severity.Should().Be(AssessmentSeverity.Warning);
        f.Category.Should().Be(AssessmentCategory.Permissions);
        f.Detail.Should().Contain("240");
    }

    [Fact]
    public void UniquePermissions_null_when_none()
    {
        AssessmentChecks.UniquePermissions("Docs", 0, 1000, 5000).Should().BeNull();
    }

    [Fact]
    public void UniquePermissions_notes_sampling_when_list_exceeds_cap()
    {
        var f = AssessmentChecks.UniquePermissions("Big", uniqueItemCount: 5, itemCount: 12000, scanCap: 5000);
        f!.Detail.Should().Contain("échantillon");
    }

    [Fact]
    public void CustomForm_flags_when_customized()
    {
        var f = AssessmentChecks.CustomForm("Requests", formCustomized: true);
        f.Should().NotBeNull();
        f!.Severity.Should().Be(AssessmentSeverity.Info);
        f.Category.Should().Be(AssessmentCategory.Compatibility);
    }

    [Fact]
    public void CustomForm_null_when_not_customized()
    {
        AssessmentChecks.CustomForm("Requests", formCustomized: false).Should().BeNull();
    }
}
```

- [ ] **Step 2: Run to verify it fails**

Run: `dotnet test tests/App.Workers.Discovery.Tests --filter AssessmentChecksTests`
Expected: FAIL — `AssessmentChecks` does not exist.

- [ ] **Step 3: Create the pure check helpers**

Create `src/App.Workers.Discovery/Assessment/AssessmentChecks.cs`:

```csharp
using PnP.Core.Model.SharePoint;

namespace LINKK.Workers.Discovery.Assessment;

/// <summary>
/// Pure decision helpers for the migrability scanner. Each returns a finding or
/// null from plain inputs, so the scan rules are unit-testable without a live
/// PnP context. The scan loop in <see cref="AssessmentService"/> extracts the
/// raw values and calls these.
/// </summary>
public static class AssessmentChecks
{
    public static AssessmentFinding? GeolocationField(
        string listTitle, string fieldTitle, string internalName, FieldType kind)
    {
        if (kind != FieldType.Geolocation)
        {
            return null;
        }
        return new AssessmentFinding
        {
            Severity = AssessmentSeverity.Warning,
            Category = AssessmentCategory.Compatibility,
            ListTitle = listTitle,
            Title = "Champ Géolocalisation non migré",
            Detail = $"Le champ « {fieldTitle} » ({internalName}) est de type Géolocalisation, non pris en charge par la migration.",
            Hint = "Exporte les coordonnées séparément ou recrée le champ côté cible après migration.",
        };
    }

    public static AssessmentFinding? UniquePermissions(
        string listTitle, int uniqueItemCount, int itemCount, int scanCap)
    {
        if (uniqueItemCount <= 0)
        {
            return null;
        }
        var sampled = itemCount > scanCap;
        var detail = sampled
            ? $"{uniqueItemCount} item(s) à permissions uniques détectés dans l'échantillon ({scanCap} premiers items sur {itemCount})."
            : $"{uniqueItemCount} item(s) à permissions uniques.";
        return new AssessmentFinding
        {
            Severity = AssessmentSeverity.Warning,
            Category = AssessmentCategory.Permissions,
            ListTitle = listTitle,
            Title = "Permissions uniques au niveau item",
            Detail = detail,
            Hint = "Les permissions au niveau item ne sont pas copiées par défaut ; vérifie si elles doivent être recréées côté cible.",
        };
    }

    public static AssessmentFinding? CustomForm(string listTitle, bool formCustomized)
    {
        if (!formCustomized)
        {
            return null;
        }
        return new AssessmentFinding
        {
            Severity = AssessmentSeverity.Info,
            Category = AssessmentCategory.Compatibility,
            ListTitle = listTitle,
            Title = "Formulaire personnalisé détecté",
            Detail = "Cette liste semble utiliser un formulaire personnalisé (Power Apps ou mise en forme JSON). Détection heuristique.",
            Hint = "Les formulaires personnalisés ne sont pas migrés ; recrée-les côté cible si nécessaire.",
        };
    }
}
```

- [ ] **Step 4: Run to verify it passes**

Run: `dotnet test tests/App.Workers.Discovery.Tests --filter AssessmentChecksTests`
Expected: PASS (7 tests).

- [ ] **Step 5: Wire the checks + volumétrie into AssessmentService**

Edit `src/App.Workers.Discovery/Assessment/AssessmentService.cs`. The exact PnP property names below must be confirmed against the file's existing usage and PnP.Core's `IList`/`IField`/`IListItem` API; adjust if a name differs, but keep the decision logic in `AssessmentChecks`.

1. **Geolocation** — in `ScanListFields`, after the existing `UnsupportedFieldTypes` block, add:

```csharp
            var geo = AssessmentChecks.GeolocationField(list.Title, f.Title, f.InternalName, f.FieldTypeKind);
            if (geo is not null)
            {
                findings.Add(geo);
            }
```

2. **Item unique permissions** — in the list load (the `GetByIdAsync` field/property list) the items are loaded separately via `LoadItemsByCamlQueryAsync`. Load `HasUniqueRoleAssignments` on items: change the CAML/load so each item exposes `HasUniqueRoleAssignments` (PnP: add it to the loaded fields, e.g. via `list.LoadListDataAsStreamAsync`/an item `QueryProperties` include — match how items are currently materialized). In `ScanListItems`, count items where `item.HasUniqueRoleAssignments` is true, then after the loop:

```csharp
        var perm = AssessmentChecks.UniquePermissions(list.Title, uniquePermCount, (int)list.ItemCount, 5000);
        if (perm is not null)
        {
            findings.Add(perm);
        }
```

> If `HasUniqueRoleAssignments` is not reliably loadable per item without a
> separate expensive call, keep the count within the already-loaded sample only
> and document the limit in the finding (the helper already notes sampling). Do
> NOT add a per-item network round-trip.

3. **Custom form (best-effort)** — in `ScanListMetadata`, derive a `formCustomized` bool from a list property available on the already-loaded `IList` (e.g. a non-default form content type / a `ContentTypesEnabled` + customized form marker; pick the most reliable signal PnP exposes from the already-loaded properties — if none is available without an extra load, load the single minimal property needed). Then:

```csharp
        var form = AssessmentChecks.CustomForm(list.Title, formCustomized);
        if (form is not null)
        {
            findings.Add(form);
        }
```

4. **Volumétrie** — `ScanListItems` already reads `File_x0020_Size`. Sum sizes into a `long` and return it (change `ScanListItems` to also output the per-list byte total, e.g. return a small tuple/struct or accumulate via an `out`/ref running total threaded through `ScanAsync`). In `ScanAsync`, accumulate `totalBytes` across lists and set `sizeSampled = true` whenever a scanned list's `ItemCount > 5000`. Set them on the returned `AssessmentReport`:

```csharp
        var report = new AssessmentReport
        {
            Findings = findings,
            ListsScanned = sourceListIds.Count,
            ItemsScanned = itemsScanned,
            Duration = stopwatch.Elapsed,
            TotalBytes = totalBytes,
            SizeSampled = sizeSampled,
        };
```

- [ ] **Step 6: Build to verify wiring compiles**

Run: `dotnet build src/App.Workers.Discovery/App.Workers.Discovery.csproj -c Debug`
Expected: Build succeeded, 0 errors, no new warnings.

Run the full project tests again to confirm helpers still pass and nothing regressed:
Run: `dotnet test tests/App.Workers.Discovery.Tests`
Expected: PASS (all 18 tests: 8 + 3 + 7).

> The scan-loop wiring itself (reading live PnP properties) is verified by the
> build + the orchestrator integration + the Task 6 manual smoke — it is not
> unit-tested because it requires a live PnP context. The decision logic it calls
> IS unit-tested via `AssessmentChecks`.

- [ ] **Step 7: Commit**

```bash
git add src/App.Workers.Discovery/Assessment/AssessmentChecks.cs src/App.Workers.Discovery/Assessment/AssessmentService.cs tests/App.Workers.Discovery.Tests/AssessmentChecksTests.cs
git commit -m "feat(audit): geolocation/item-perms/custom-form checks + volumétrie aggregate"
```

---

## Task 4: Register IMigrabilityAuditService in DI

**Files:**
- Modify: `src/App.Desktop/AppHost.cs:67-68`

**Interfaces:**
- Produces: `IMigrabilityAuditService` resolvable from the desktop host.

- [ ] **Step 1: Add the registration**

In `src/App.Desktop/AppHost.cs`, immediately after the existing line
`builder.Services.AddSingleton<IAssessmentService, AssessmentService>();`, add:

```csharp
        builder.Services.AddSingleton<IMigrabilityAuditService, MigrabilityAuditService>();
```

Ensure the namespace `LINKK.Workers.Discovery.Assessment` is imported at the top of the file (the `IAssessmentService` registration already lives there, so the using is present — confirm).

- [ ] **Step 2: Build to verify**

Run: `dotnet build src/App.Desktop/App.Desktop.csproj -c Debug`
Expected: Build succeeded, 0 errors.

- [ ] **Step 3: Commit**

```bash
git add src/App.Desktop/AppHost.cs
git commit -m "feat(audit): register migrability audit service in DI"
```

---

## Task 5: AuditView dashboard + shell wiring

**Files:**
- Modify: `src/App.Desktop/ViewModels/AuditViewModel.cs` (full rewrite)
- Modify: `src/App.Desktop/Views/AuditView.axaml` (full rewrite)
- Modify: `src/App.Desktop/ViewModels/ShellViewModel.cs` (push source connection to `_audit`)

**Interfaces:**
- Consumes: `IMigrabilityAuditService.AuditSiteAsync`, `MigrabilityReport`, `AssessmentFinding`, `AssessmentProgress`, `TenantConnection`, `ToastBus`/`ToastType`.
- Produces: `AuditViewModel` with `UpdateConnections(TenantConnection? source, TenantConnection? target)`, `RunAuditCommand`, observable `Score`/`ScoreBand`/`VolumetrieLine`/`AttentionLine`/`IsWorking`/`PercentComplete`/`HasSource`, and `ObservableCollection<AssessmentFinding> Findings`.

- [ ] **Step 1: Rewrite the ViewModel**

Replace the entire contents of `src/App.Desktop/ViewModels/AuditViewModel.cs`. Follow `AssessmentViewModel`'s conventions (read it first for the exact `IsWorking`/`Progress<AssessmentProgress>`/try-catch-finally/`ToastBus` patterns):

```csharp
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LINKK.Domain;
using LINKK.Workers.Discovery.Assessment;
using Microsoft.Extensions.Logging;

namespace LINKK.Desktop.ViewModels;

/// <summary>
/// Whole-site migrability dashboard. Discovers + assesses the connected source
/// site and shows a score, volumétrie, and findings. Advisory only.
/// </summary>
public sealed partial class AuditViewModel : ViewModelBase
{
    private readonly IMigrabilityAuditService _audit;
    private readonly ILogger<AuditViewModel> _logger;

    private TenantConnection? _source;

    [ObservableProperty] private int _score;
    [ObservableProperty] private string _scoreBand = "—";
    [ObservableProperty] private string _volumetrieLine = "";
    [ObservableProperty] private string _attentionLine = "";
    [ObservableProperty] private bool _isWorking;
    [ObservableProperty] private double _percentComplete;
    [ObservableProperty] private string _currentList = "";
    [ObservableProperty] private bool _hasSource;
    [ObservableProperty] private bool _hasResult;

    public ObservableCollection<AssessmentFinding> Findings { get; } = [];

    public AuditViewModel(IMigrabilityAuditService audit, ILogger<AuditViewModel> logger)
    {
        _audit = audit;
        _logger = logger;
    }

    public void UpdateConnections(TenantConnection? source, TenantConnection? target)
    {
        _source = source;
        HasSource = source is not null;
        RunAuditCommand.NotifyCanExecuteChanged();
    }

    private bool CanRunAudit() => !IsWorking && _source is not null;

    [RelayCommand(CanExecute = nameof(CanRunAudit))]
    private async Task RunAuditAsync()
    {
        if (_source is null)
        {
            return;
        }

        IsWorking = true;
        PercentComplete = 0;
        HasResult = false;
        Findings.Clear();

        var progress = new Progress<AssessmentProgress>(p =>
        {
            CurrentList = p.CurrentList;
            PercentComplete = p.TotalLists > 0 ? (p.CurrentIndex / (double)p.TotalLists) * 100.0 : 0;
        });

        try
        {
            var report = await _audit.AuditSiteAsync(_source, progress, CancellationToken.None).ConfigureAwait(true);

            Score = report.Score;
            ScoreBand = report.Score >= 80 ? "Bon" : report.Score >= 50 ? "À surveiller" : "À traiter";
            var size = FormatBytes(report.TotalBytes, report.SizeSampled);
            VolumetrieLine = $"{report.ItemsScanned} items · {report.ListsTotal} listes · {size}";
            AttentionLine = $"{report.Warnings + report.Blocking} point(s) — dont {report.Blocking} bloquant(s)";

            foreach (var f in report.Findings
                         .OrderBy(x => (int)x.Severity)
                         .ThenBy(x => x.Category)
                         .ThenBy(x => x.ListTitle))
            {
                Findings.Add(f);
            }
            HasResult = true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Migrability audit failed");
            ToastBus.Show($"Échec de l'audit : {ex.Message}", ToastType.Error);
        }
        finally
        {
            IsWorking = false;
            PercentComplete = 100;
        }
    }

    private static string FormatBytes(long bytes, bool sampled)
    {
        string[] units = ["o", "Ko", "Mo", "Go", "To"];
        double size = bytes;
        int unit = 0;
        while (size >= 1024 && unit < units.Length - 1)
        {
            size /= 1024;
            unit++;
        }
        var prefix = sampled ? "~" : "";
        return $"{prefix}{size:0.#} {units[unit]}";
    }
}
```

> Confirm `ViewModelBase` and the `ToastBus.Show(string, ToastType)` signature
> against `AssessmentViewModel`/`ShellViewModel` usage; match them exactly. If
> `ToastBus` is accessed differently (instance vs static), follow the real
> pattern.

- [ ] **Step 2: Rewrite the View**

Replace `src/App.Desktop/Views/AuditView.axaml` with the live dashboard. Reuse the design classes already in the file (`page-title`, `page-sub`, `card`, `card-pad`, `eyebrow`, `pill`, `row`) and the existing `Findings` row template. Keep `x:DataType="vm:AuditViewModel"`. Structure:

- Page head: `page-title` "Audit" + `page-sub` (drop the "Bientôt" pill).
- A "Lancer l'audit" `Button` bound to `RunAuditCommand` (disabled while `IsWorking` or no source); a source-required hint visible when `!HasSource`.
- A `ProgressBar` bound to `PercentComplete` + `CurrentList` text, visible when `IsWorking`.
- A 3-column `Grid` of cards, visible when `HasResult`:
  - Score: `{Binding Score}` large + `{Binding ScoreBand}`, colour by band (use the existing `SuccessFg`/`WarnFg`/danger resources via a converter or `Classes.success`/`Classes.warn`/`Classes.danger` bound to band — follow how the audit-trail badge or existing pills choose colour).
  - Volumétrie: `{Binding VolumetrieLine}`.
  - Points d'attention: `{Binding AttentionLine}`.
- Findings `ItemsControl`/`Border` bound to `Findings` reusing the current `row`/`pill` `DataTemplate` (severity → pill colour; the placeholder already had a finding template — adapt it to `AssessmentFinding`'s `Severity`/`Title`/`Detail`/`ListTitle`).

> Use `PlaceholderText` (not the obsolete `Watermark`) if you add any `TextBox`.
> Do not introduce new AVLN5001 warnings.

- [ ] **Step 3: Wire the source connection in the shell**

In `src/App.Desktop/ViewModels/ShellViewModel.cs`, find `GoAudit()` (it currently does `SetContext(NavTab.Audit, "Pilotage", "Audit")` and `CurrentPage = _audit;`). Add a connection push before showing the page, mirroring how `GoMigration`/`_migration.UpdateConnections(_connection.Source, _connection.Target)` is done:

```csharp
        _audit.UpdateConnections(_connection.Source, _connection.Target);
```

> Confirm the exact source/target property names on the connection VM
> (`_connection.Source`/`_connection.Target`) from the existing
> `_migration.UpdateConnections(...)` call site and match them.

- [ ] **Step 4: Build + run smoke**

Run: `dotnet build LINKK.sln -c Debug`
Expected: Build succeeded, 0 errors, no NEW warnings (pre-existing NU1903 + AVLN5001 only).

Run the app: `dotnet run --project src/App.Desktop/App.Desktop.csproj -c Debug`
Manually: open Pilotage → Audit. With no source connected, the "source requise" hint shows and "Lancer l'audit" is disabled. (With a source connected, clicking runs the audit and populates the cards + findings.) Confirm no startup/XAML exception. Close the app.

- [ ] **Step 5: Commit**

```bash
git add src/App.Desktop/ViewModels/AuditViewModel.cs src/App.Desktop/Views/AuditView.axaml src/App.Desktop/ViewModels/ShellViewModel.cs
git commit -m "feat(audit): live migrability dashboard (AuditView) + shell wiring"
```

---

## Task 6: Full-suite verification

**Files:** none (verification only).

- [ ] **Step 1: Build the solution**

Run: `dotnet build LINKK.sln -c Debug`
Expected: Build succeeded, 0 errors. Pre-existing NU1903 (SQLitePCLRaw) + AVLN5001 (Watermark) warnings may remain; no NEW warnings.

- [ ] **Step 2: Run the whole suite**

Run: `dotnet test LINKK.sln -c Debug`
Expected: all tests pass, including the new `App.Workers.Discovery.Tests` (18) and the prior audit-trail + baseline suites.

- [ ] **Step 3: Manual end-to-end smoke**

Launch the app, connect a source site, open Pilotage → Audit, click "Lancer l'audit":
- progress bar advances per list;
- score card shows a number + band colour;
- volumétrie shows items · listes · size (with "~" if a large list was sampled);
- findings list populates, ordered by severity.
Confirm the score band colour matches the value (≥80 green, 50–79 amber, <50 red).

- [ ] **Step 4: Commit any fixups**

```bash
git add -A
git commit -m "test(audit): migrability dashboard verification fixups"
```

---

## Self-Review Notes

- **Spec coverage:** orchestrator + report (T1–2), score = clean ratio (T1), volumétrie + 3 new checks (T3), DI (T4), dashboard UI + whole-site wiring (T5), testing (each task + T6). All spec components mapped.
- **Testability:** scoring + the three checks are pure helpers with direct unit tests; the orchestrator is tested with substituted `IDiscoveryService`/`IAssessmentService`; the live-PnP scan-loop wiring and the UI are build- + smoke-verified (no PnP/desktop test seam exists — called out explicitly in T3/T5).
- **Type consistency:** `MigrabilityReport`, `IMigrabilityAuditService.AuditSiteAsync`, `MigrabilityScoring.CleanLists/Score`, `AssessmentChecks.GeolocationField/UniquePermissions/CustomForm`, and the additive `AssessmentReport.TotalBytes/SizeSampled` are referenced identically across tasks.
- **Flagged verification points (read the real file before writing):** exact PnP `IList`/`IField`/`IListItem` property names for the scan wiring (T3); `TenantConnection` required props (T2 test); `ToastBus`/`ViewModelBase` patterns and the connection property names (T5).
- **Back-compat:** `AssessmentReport`'s new fields default to `0`/`false`, so `AssessmentService`'s existing return and `AssessmentView` keep working with no change.
