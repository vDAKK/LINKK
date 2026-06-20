# Pre-migration Migrability Audit Dashboard — Design

**Date:** 2026-06-20
**Status:** Approved (design), pending implementation plan
**Sub-project:** B of 2 (the other being the compliance Audit Trail, already merged).

## Context

LINKK migrates SharePoint Online sites source → target. A working
`AssessmentService` (`src/App.Workers.Discovery/Assessment/`) already scans a
**selected** set of lists and returns an `AssessmentReport` of
`AssessmentFinding`s across categories (Schema, Content, Permissions,
Performance, Compatibility) and severities (Info, Warning, Error). It is wired
to the existing `AssessmentView` / `AssessmentViewModel` (a working,
selection-scoped detail screen).

Separately, the desktop has an `AuditView` / `AuditViewModel` placeholder — a
"Bientôt" veil over a mocked "Score de migrabilité" dashboard (global score,
volumétrie cards, findings list) in the "Pilotage" nav group. This sub-project
builds that dashboard for real, on top of the existing assessment engine, and
extends the scanner with the few checks the mockup promises that are not yet
covered.

## Goals

- A **whole-site** migrability audit: discover all source lists/libraries, then
  assess them (reusing `AssessmentService`), aggregated into one report.
- A **migrability score** (0–100) = ratio of clean lists to total.
- **Volumétrie** aggregate: items, lists, total bytes.
- Three new scanner checks: Geolocation field, item-level unique permissions,
  custom Power Apps form (best-effort).
- Replace the `AuditView` placeholder with the live dashboard.

## Non-goals

- No change to `AssessmentService`'s selected-scope contract or to the existing
  `AssessmentView` (it keeps serving the selection-scoped detail use case).
- No remediation/auto-fix — the audit is advisory only.
- No persistence of audit results (the run is on-demand; results live in the VM).
- No cross-tenant target assessment — source-site only.

## Architecture

```
AuditViewModel ──► IMigrabilityAuditService.AuditSiteAsync(source, progress, ct)
                          │   (App.Workers.Discovery)
                          ├─ IDiscoveryService.EnumerateListsAsync(source)  ── all lists/libraries
                          ├─ IAssessmentService.ScanAsync(source, allListIds, progress)  ── findings (reused)
                          └─ aggregate → MigrabilityReport (score, volumétrie, findings)
```

A thin orchestrator reuses both existing services; scoring/aggregation is pure
and unit-testable. The scanner extensions live inside `AssessmentService` (where
the per-list/field/item scanning already is).

## Component 1 — Orchestrator + report

New file `src/App.Workers.Discovery/Assessment/IMigrabilityAuditService.cs`:

```csharp
public interface IMigrabilityAuditService
{
    Task<MigrabilityReport> AuditSiteAsync(
        TenantConnection source,
        IProgress<AssessmentProgress>? progress,
        CancellationToken cancellationToken);
}
```

New file `src/App.Workers.Discovery/Assessment/MigrabilityReport.cs`:

```csharp
public sealed record MigrabilityReport
{
    public required int Score { get; init; }            // 0-100
    public required int ListsTotal { get; init; }
    public required int ListsClean { get; init; }       // 0 Error & 0 Warning findings
    public required int ItemsScanned { get; init; }
    public required long TotalBytes { get; init; }       // aggregated library file sizes
    public required bool SizeSampled { get; init; }      // a list hit the 5000-item scan cap
    public required IReadOnlyList<AssessmentFinding> Findings { get; init; }
    public required TimeSpan Duration { get; init; }

    public int Blocking => Findings.Count(f => f.Severity == AssessmentSeverity.Error);
    public int Warnings => Findings.Count(f => f.Severity == AssessmentSeverity.Warning);
}
```

New file `src/App.Workers.Discovery/Assessment/MigrabilityAuditService.cs`
implementing `IMigrabilityAuditService`:

1. `lists = await _discovery.EnumerateListsAsync(source, ct)`; keep
   `Kind is List or Library` with a non-null `ListId`.
2. `report = await _assessment.ScanAsync(source, listIds, progress, ct)` (reused).
3. **Score:** a list is *clean* iff it has zero findings of severity Error or
   Warning (matched by `AssessmentFinding.ListTitle`). `ListsClean` = clean
   lists; `Score = ListsTotal == 0 ? 100 : (int)Math.Round(100.0 * ListsClean / ListsTotal)`.
4. **Volumétrie:** `ItemsScanned` from the report; `TotalBytes` and `SizeSampled`
   are surfaced from the scan — see Component 2 (the scanner already reads
   `File_x0020_Size`; it gains a way to return the aggregate). `ListsTotal` =
   number of discovered list/library entries.
5. Return `MigrabilityReport`.

> Clean-list matching uses `ListTitle`. `AssessmentService` already sets
> `ListTitle` on every finding (falling back to the list GUID string when a list
> is inaccessible). Duplicate titles across a site are possible but rare; the
> score treats same-titled lists as one bucket — acceptable for an advisory
> score. Document this in the implementation.

## Component 2 — Scanner extensions (AssessmentService)

`AssessmentService` gains three checks and a volumétrie aggregate. To return the
aggregate without breaking the existing `AssessmentReport` shape used by
`AssessmentView`, add two fields to `AssessmentReport`:

```csharp
public long TotalBytes { get; init; }      // default 0 — back-compatible
public bool SizeSampled { get; init; }
```

`AssessmentView` ignores them (no change needed); `MigrabilityAuditService`
reads them.

**New checks:**

1. **Geolocation field** — in `ScanListFields`, flag any field with
   `FieldTypeKind == FieldType.Geolocation` as a Warning / Compatibility finding
   ("Champ Géolocalisation non migré"). Skip internal/hidden fields as the
   existing loop already does.

2. **Item-level unique permissions** — in `ScanListItems`, load
   `HasUniqueRoleAssignments` on the sampled items (add it to the item load) and
   count items where it is true. If the count > 0, emit one Warning / Permissions
   finding per list: "N item(s) à permissions uniques" with a hint that
   item-level permissions are not copied by default. Counting is within the
   existing 5000-item sample (note the cap in the detail when the list exceeds
   it).

3. **Custom Power Apps form (best-effort)** — emit an Info / Compatibility
   finding when a list's default form appears customized (Power Apps canvas form
   or column/view JSON formatting). Detection is best-effort from the list
   metadata available via PnP (e.g. a customized `DefaultNewFormUrl`/form
   content type marker); the finding's detail states it is a heuristic. If a
   reliable signal is not available from the already-loaded list properties, load
   the minimal additional property needed; do not add a separate per-item pass.

**Volumétrie aggregate:** `ScanListItems` already reads `File_x0020_Size`. Sum
it into a running total returned up to `ScanAsync`, which sets
`AssessmentReport.TotalBytes`. Set `SizeSampled = true` when any list's
`ItemCount` exceeds the 5000-item scan cap (the size for that list is a
sample-based lower bound).

## Component 3 — UI dashboard (AuditView)

Rewrite `AuditViewModel` and `AuditView.axaml` to present the live dashboard,
replacing the mocked findings and the "Bientôt" veil. Keep the existing design
classes (`page-title`, `page-sub`, `card`, `card-pad`, `eyebrow`, `pill`,
`row`).

`AuditViewModel` (CommunityToolkit.Mvvm, following `AssessmentViewModel`'s
conventions):
- Injects `IMigrabilityAuditService` + `ILogger`.
- `UpdateConnections(TenantConnection? source, ...)` — receives the connected
  source (same wiring the shell uses to push connections into
  `AssessmentViewModel`/`DiscoveryViewModel`).
- `[RelayCommand] RunAuditAsync()` — calls `AuditSiteAsync` with an
  `IProgress<AssessmentProgress>`, populates score/volumétrie/findings; guarded
  by `IsWorking`; failures surface via `ToastBus.Show(..., ToastType.Error)`
  (matching the other VMs).
- Observable properties: `Score`, `ScoreBand` (Bon/À surveiller/À traiter),
  volumétrie strings, `Blocking`, `Warnings`, progress, plus
  `ObservableCollection<AssessmentFinding> Findings` with a severity filter.
- `RequireSource` empty-state when no source is connected ("Connecte un site
  source dans Connexions d'abord").

`AuditView.axaml`:
- 3 cards: **Score** (large number + colour band: ≥80 success, 50–79 warn, <50
  danger), **Volumétrie** (`{items} items · {lists} listes · {size}`, with a "~"
  prefix on size when `SizeSampled`), **Points d'attention** (`{count}` + "dont
  {blocking} bloquant").
- Findings list bound to `Findings` (reuse the `row`/`pill` template from the
  current placeholder), with severity filter chips.
- "Lancer l'audit" button (`RunAuditCommand`) + progress bar bound to progress.
- Empty/loading states.

`AssessmentView`/`AssessmentViewModel` (selection-scoped) are unchanged and
coexist: AuditView = whole-site dashboard, AssessmentView = selection detail.

## Component 4 — Wiring

- Register `IMigrabilityAuditService` in `src/App.Desktop/AppHost.cs` next to the
  existing `IDiscoveryService` / `IAssessmentService` registrations.
- The shell (`ShellViewModel`) already constructs `AuditViewModel` and pushes
  connections to the Pilotage VMs; extend that wiring so `AuditViewModel` gets
  `UpdateConnections` the same way `AssessmentViewModel` does. The "Audit" nav
  entry already exists — drop the "Bientôt" pill.

## Testing

- **Unit `MigrabilityAuditService`** (new `tests/App.Workers.Discovery.Tests` or
  the existing discovery test project, matching where worker tests live):
  substitute `IDiscoveryService` + `IAssessmentService`. Cases: 0 lists → score
  100; all clean → 100; half clean → 50; rounding (1 of 3 clean → 33);
  volumétrie + `SizeSampled` passthrough; findings passthrough; clean-list
  matching by `ListTitle` (a list with only Info findings counts as clean; a
  list with a Warning does not).
- **Unit AssessmentService extensions:** Geolocation field → finding; item
  unique-perms count → finding; custom-form heuristic → finding; `TotalBytes`
  aggregation + `SizeSampled` flag. Follow the existing worker-test pattern for
  faking the PnP context / supplying controlled list+field+item data. If the
  existing tests mock at a seam that does not allow injecting list/field/item
  fixtures, add the minimal seam needed (note it in the plan) rather than
  reaching live SharePoint.
- **VM/UI:** build clean; manual smoke (no desktop test project). Confirm score
  band colours and the source-required empty state.

## Open dependencies

- The custom-Power-Apps-form signal depends on what PnP exposes from the
  already-loaded list properties; the implementation may need one extra property
  load. Detection is explicitly best-effort and labelled as a heuristic in the
  finding text.
- Whole-site scans on large sites reuse the 5000-item-per-list cap, so
  `ItemsScanned` and `TotalBytes` are sampled lower bounds on very large lists —
  surfaced via `SizeSampled` and the existing large-list Info finding.

## Relationship to sub-project A

Independent of the compliance Audit Trail (sub-project A, merged). This
dashboard is pre-migration and read-only; it emits no `AuditEvent`s.
