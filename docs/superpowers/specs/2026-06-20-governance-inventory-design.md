# Governance Audit — Inventory Pillar (Sub-project 1) — Design

**Date:** 2026-06-20
**Status:** Approved (autonomous), pending implementation plan
**Program:** Governance audit suite. Sub-project **1 of 6**, built on the SP0 tenant-crawl
foundation (merged: `App.Workers.Governance`, `linkk-audit.db` snapshots, `IAuditScanService`,
the "Gouvernance" screen).

## Context

SP0 crawls the tenant into a snapshot: `AuditSite` (SiteId, Url, Title, Template, CreatedAt,
StorageUsedBytes?, GroupId, IsTeamsConnected) + `AuditGroup` (GroupId, DisplayName, GroupType,
Visibility, MemberCount?, OwnerCount?, CreatedAt), persisted in `linkk-audit.db` and surfaced
as bare count cards on the "Gouvernance" screen.

SP1 turns that snapshot into a usable **inventory report**: summary cards + sortable/filterable
tables of sites and groups, reading the latest snapshot. It also adds the *cheap, honest*
metadata enrichment the foundation left thin — specifically **group member/owner counts** via a
single batched Graph `$count` pass — and leaves expensive admin-usage enrichment (storage trends,
last-activity) to a later refinement that needs `Reports.Read.All`.

## Goals

- A read model + aggregates over the latest snapshot: totals (sites, groups, storage), Teams-
  connected count, group-type breakdown.
- Inventory UI: summary cards + a **Sites** table and a **Groups** table, each with a text
  filter and column sort, on the "Gouvernance" screen (replacing the bare counts).
- Enrich `AuditGroup.MemberCount`/`OwnerCount` during the crawl via Graph `$count`
  (`ConsistencyLevel: eventual`) — one extra request per page, not per group.

## Non-goals

- No permissions, external-sharing, hygiene, or governance pillars (SP2–5).
- No CSV/Excel export yet (cross-cutting, after SP1 lands data worth exporting).
- No storage/last-activity admin-report enrichment (needs `Reports.Read.All`; later).
- No per-site/per-group drill-down detail pages — table rows only in SP1.

## Architecture

```
Gouvernance UI (GovernanceViewModel)
   ├─ IInventoryReadService.GetLatestInventoryAsync(tenantId)  ── reads latest snapshot → InventoryReport
   │     └─ IAuditStore (SP0) GetLatestScanAsync + GetSites/GetGroups
   └─ InventoryAggregates (pure)  ── totals, storage sum, type breakdown, filter, sort
Crawl enrichment:
   GraphGroupsGateway  ── adds members/owners $count to the groups page query
```

`InventoryAggregates` is pure (testable). `IInventoryReadService` composes the SP0 store. The
crawl enrichment is a focused change to the existing `GraphGroupsGateway`.

## Component 1 — Inventory read model + aggregates

`src/App.Workers.Governance/Inventory/`:

```csharp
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
    public required IReadOnlyDictionary<string, int> GroupsByType { get; init; }  // "Unified" → n
}

public static class InventoryAggregates
{
    public static InventorySummary Summarize(IReadOnlyList<AuditSite> sites, IReadOnlyList<AuditGroup> groups);
    // Case-insensitive substring filter over the user-visible columns:
    public static IReadOnlyList<AuditSite> FilterSites(IReadOnlyList<AuditSite> sites, string? text);
    public static IReadOnlyList<AuditGroup> FilterGroups(IReadOnlyList<AuditGroup> groups, string? text);
}
```

`IInventoryReadService.GetLatestInventoryAsync(Guid tenantId, CancellationToken ct)` →
`InventoryReport`: calls `IAuditStore.GetLatestScanAsync`; if none, returns an empty report
(ScanId null, empty lists, zeroed summary). Otherwise loads sites + groups for that scan and
computes the summary via `InventoryAggregates.Summarize`.

## Component 2 — Crawl enrichment (group counts)

`GraphGroupsGateway.GetGroupsAsync` (SP0) currently leaves `MemberCount`/`OwnerCount` null. Add
`members/$count` + `owners/$count` to the groups query so each group page carries the counts:
request `$count=true` with header `ConsistencyLevel: eventual`, and select the
`members@odata.count` / `owners@odata.count` annotations (or `$expand=members($count=true)` style
as the SDK exposes). Map the resulting counts into `GraphGroupDto.MemberCount`/`OwnerCount`; the
crawler already passes those through to `AuditGroup`. If the SDK/endpoint doesn't return the
annotation cheaply, leave the counts null (honest) and log once — do NOT add a per-group call.
The exact Graph 5.56 mechanism lives only in the gateway; the crawler + its tests are unchanged.

## Component 3 — Inventory UI

Extend `GovernanceViewModel` + `GovernanceView.axaml` (do not create a third screen — the
Gouvernance/Tenant screen becomes the inventory):

- On load / after a scan, call `IInventoryReadService.GetLatestInventoryAsync` and bind:
  - **Summary cards:** Sites, Groupes, Stockage total (formatted bytes), Teams connectés.
  - **Sites table** (Avalonia `DataGrid` or an `ItemsControl` of rows, matching the app's
    existing table style — reuse the findings-table pattern from `AuditTrailView`/`AssessmentView`):
    columns Titre, Url, Modèle, Stockage, Créé le, Teams. Sortable by clicking a header
    (sort state in the VM; re-sort the bound collection). A text `TextBox` (`PlaceholderText`)
    filters via `InventoryAggregates.FilterSites`.
  - **Groups table:** Nom, Type, Visibilité, Membres, Propriétaires, Créé le; same filter/sort.
- Keep the existing "Scanner le tenant" button + progress + source-required + the deferred
  "broker not configured" error toast.
- `ObservableProperty`s: `Summary` fields, `ObservableCollection<AuditSite> Sites`,
  `ObservableCollection<AuditGroup> Groups`, `SiteFilter`/`GroupFilter` strings (re-filter on
  change via `OnXChanged`), sort state. VM stays Avalonia-agnostic; sorting/filtering delegate to
  `InventoryAggregates`.

> A `DataGrid` needs the `Avalonia.Controls.DataGrid` package + theme include. If it is not
> already referenced, prefer reusing the existing `ItemsControl`/`Grid`-row table pattern already
> in the desktop (as `AssessmentView`/`AuditTrailView` do) to avoid a new dependency. The plan
> decides based on what's present.

## Component 4 — Wiring

Register `IInventoryReadService`→`InventoryReadService` in `AddLinkkGovernance`. `GovernanceViewModel`
gains the read service as a ctor dependency (DI already constructs it). No shell/nav change (the
screen already exists).

## Testing

- **Unit (`tests/App.Workers.Governance.Tests`):**
  - `InventoryAggregates.Summarize` — totals, storage sum (nulls treated as 0), Teams count,
    group-type breakdown; empty input → zeroed summary.
  - `FilterSites`/`FilterGroups` — case-insensitive substring over the visible columns; null/empty
    text returns all.
  - `InventoryReadService` — substitute `IAuditStore`: no latest scan → empty report; a scan →
    report with sites/groups + computed summary.
- **VM/UI:** build clean + app smoke (no desktop test project). Confirm the tables render with the
  latest snapshot (empty when no scan) and the filter narrows rows.

## Open dependencies / carry-overs from SP0

- Group member/owner counts depend on Graph `$count`/`ConsistencyLevel: eventual` working under
  the app's permissions; null is the honest fallback.
- `AuditSite.GroupId` (owning group) is null from SP0 (the wrong-field mapping was removed); the
  site→group linkage is not shown in SP1 and is enriched later if needed.
- Storage/last-activity beyond what `getAllSites` returns needs `Reports.Read.All` — deferred.
- The tenant scan remains non-functional until a broker is deployed + admin-consented (SP0
  limitation); the inventory UI shows the last snapshot (empty until a real scan runs).
