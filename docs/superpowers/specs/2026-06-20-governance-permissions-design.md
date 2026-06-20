# Governance Audit — Tenant Permissions Pillar (Sub-project 2) — Design

**Date:** 2026-06-20
**Status:** Approved (autonomous), pending implementation plan
**Program:** Governance audit suite. Sub-project **2 of 6**, built on SP0 (tenant-crawl
foundation) + SP1 (inventory), both merged.

## Context

SP0 crawls all tenant sites/groups into `linkk-audit.db` snapshots; SP1 reports them.
SP2 adds the headline ShareGate/Syskit capability: **tenant-wide permissions reporting** —
"who has access to what" and the reverse "what can user X access" — at **site and list
granularity**.

The migration code already reads SharePoint per site via `IPnPContextProvider`
(`src/App.Infrastructure/SharePoint/`), which yields an app-only `PnPContext` per connection
(role assignments, role definitions, principals are all reachable). The SP0 scan pipeline
(`IAuditScanService`) and snapshot store (`IAuditStore`) are the integration points.

## Goals (SP2)

- For each site in a snapshot: collect **site-web** role assignments (principal → role) and,
  for each list/library with unique role assignments, its **list-level** role assignments.
- Persist them as `AuditPermission` rows linked to the scan.
- Pure aggregation: **forward** report (resource → principals + roles) and **reverse** report
  (principal → resources + roles).
- A "Permissions" section on the Gouvernance UI: forward table (filterable) + a reverse lookup
  (pick/search a principal → their access).

## Non-goals (SP2)

- **No per-item permissions.** Item-level unique permissions are the expensive tail (millions of
  ACEs); SP2 stops at list granularity. A later refinement can drill into flagged lists.
- No sharing-link / external-user analysis (SP3).
- No remediation (read-only).
- No CSV export yet (cross-cutting, later) — though the stored model makes it trivial.
- No group membership *expansion* into effective users in SP2 — a principal that is a group is
  recorded as the group (its members are resolvable from SP1's group data later); SP2 records the
  direct role assignment as SharePoint reports it.

## Architecture

```
AuditScanService (SP0) ── scope Permissions ──► IPermissionsCollector.CollectAsync(conn, sites, progress)
                                                     │  (App.Workers.Governance/Permissions)
                                                     ├─ ISitePermissionGateway.GetAsync(conn, siteUrl)  ── PnP role assignments (seam)
                                                     └─ → AuditPermission[] ──► IAuditStore.SavePermissionsAsync(scanId, …)
PermissionsAggregates (pure) ── forward / reverse reports
Gouvernance UI ── Permissions section (forward table + reverse lookup)
```

`PermissionsAggregates` is pure (tested). The PnP specifics live behind
`ISitePermissionGateway` (a seam, like the Graph gateways) so the collector's iteration/mapping is
testable with substitutes. The collector plugs into the existing scan pipeline via a new scope.

## Component 1 — Permission model + store

`AuditPermission` (record, `LINKK.Workers.Governance.Permissions`):

```csharp
public sealed record AuditPermission
{
    public required string SiteId { get; init; }      // owning AuditSite.SiteId / site url key
    public required string SiteUrl { get; init; }
    public required PermissionScope Scope { get; init; }   // Site | List
    public required string ResourcePath { get; init; }     // site url, or "<site>/<list title>"
    public required PrincipalKind PrincipalKind { get; init; } // User | SharePointGroup | SecurityGroup | Unknown
    public required string PrincipalId { get; init; }      // login name / object id as SP reports it
    public required string PrincipalName { get; init; }
    public required string RoleName { get; init; }         // "Full Control", "Edit", "Read", …
}
public enum PermissionScope { Site, List }
public enum PrincipalKind { User, SharePointGroup, SecurityGroup, Unknown }
```

`IAuditStore` gains (SP2):
`Task SavePermissionsAsync(Guid scanId, IReadOnlyList<AuditPermission> perms, CancellationToken ct)`
and `Task<IReadOnlyList<AuditPermission>> GetPermissionsAsync(Guid scanId, CancellationToken ct)`.
`AuditDbSchema` migration 2 adds:
```sql
CREATE TABLE AuditPermissions (
  ScanId TEXT NOT NULL REFERENCES AuditScans(Id) ON DELETE CASCADE,
  SiteId TEXT NOT NULL, SiteUrl TEXT NOT NULL, Scope TEXT NOT NULL, ResourcePath TEXT NOT NULL,
  PrincipalKind TEXT NOT NULL, PrincipalId TEXT NOT NULL, PrincipalName TEXT NOT NULL, RoleName TEXT NOT NULL );
CREATE INDEX IX_AuditPermissions_ScanId ON AuditPermissions(ScanId);
CREATE INDEX IX_AuditPermissions_Principal ON AuditPermissions(ScanId, PrincipalId);
```
(Additive migration; existing tables unchanged. `AuditDbSchema.CurrentVersion` → 2.)

## Component 2 — Permission collector (behind a seam)

```csharp
public sealed record SiteRoleAssignment(
    PermissionScope Scope, string ResourcePath, PrincipalKind PrincipalKind,
    string PrincipalId, string PrincipalName, IReadOnlyList<string> Roles);

public interface ISitePermissionGateway
{
    // One site → its web + unique-list role assignments, already flattened.
    Task<IReadOnlyList<SiteRoleAssignment>> GetAsync(TenantConnection connection, string siteUrl, CancellationToken ct);
}

public interface IPermissionsCollector
{
    Task<IReadOnlyList<AuditPermission>> CollectAsync(
        TenantConnection connection, IReadOnlyList<string> siteUrls,
        IProgress<CrawlProgress>? progress, CancellationToken ct);
}
```

`PermissionsCollector` iterates `siteUrls`, calls `ISitePermissionGateway.GetAsync` per site
(throttled via the existing governor; a site failure is logged + recorded as a finding-style skip,
not fatal), flattens each `SiteRoleAssignment` (one row per role) into `AuditPermission`, reports
`CrawlProgress { Phase = "Permissions", Done, Total, Current = siteUrl }`. Pure mapping; the PnP
work is entirely in the gateway.

`SitePermissionGateway` (real, in `App.Infrastructure` next to the PnP providers): uses
`IPnPContextProvider.GetOrCreateAsync(connection)` then loads `web.RoleAssignments`
(member + RoleDefinitionBindings) and, for `web.Lists` where `HasUniqueRoleAssignments`, the list
`RoleAssignments`. Maps each member to `PrincipalKind` (`PrincipalType` User/SharePointGroup/
SecurityGroup) + the bound role definition names, skipping "Limited Access" and hidden system
roles. No unit test (live PnP); covered by build + smoke. Confirm exact PnP.Core property names
against the existing `AssessmentService`/`DiscoveryService` usage.

## Component 3 — Pure aggregation

`PermissionsAggregates` (`LINKK.Workers.Governance.Permissions`):

```csharp
public sealed record ForwardEntry(string ResourcePath, PermissionScope Scope,
    IReadOnlyList<PrincipalAccess> Principals);
public sealed record PrincipalAccess(string PrincipalName, PrincipalKind Kind, IReadOnlyList<string> Roles);
public sealed record ReverseEntry(string PrincipalName, PrincipalKind Kind,
    IReadOnlyList<ResourceAccess> Resources);
public sealed record ResourceAccess(string ResourcePath, PermissionScope Scope, IReadOnlyList<string> Roles);

public static class PermissionsAggregates
{
    public static IReadOnlyList<ForwardEntry> Forward(IReadOnlyList<AuditPermission> perms);   // grouped by resource → principals → roles
    public static IReadOnlyList<ReverseEntry> Reverse(IReadOnlyList<AuditPermission> perms);   // grouped by principal → resources → roles
    public static IReadOnlyList<ReverseEntry> ReverseFor(IReadOnlyList<AuditPermission> perms, string principalQuery); // case-insensitive name/id substring
}
```

Tested: grouping correctness (multiple roles per principal per resource collapse into one
`PrincipalAccess`), reverse grouping, `ReverseFor` substring filter, empty input.

## Component 4 — Read service + UI

- `IPermissionsReadService.GetPermissionsAsync(Guid tenantId, CancellationToken ct)` →
  `PermissionsReport { Guid? ScanId; DateTimeOffset? ScannedAt; IReadOnlyList<ForwardEntry> Forward;
  IReadOnlyList<AuditPermission> Raw; }` (reads latest scan's permissions via `IAuditStore`, builds
  the forward report; reverse is computed on demand from `Raw` via `ReverseFor`). Substitute-tested.
- UI: a **Permissions** section on the Gouvernance screen (or a sibling tab in the "Gouvernance"
  group — the plan decides based on layout): a forward table (Ressource, Portée, Principal, Type,
  Rôles) with a text filter, and a **reverse lookup** — a search box + a results list showing, for
  the matched principal(s), their resources + roles (via `ReverseFor`). Row-projection in the VM
  (pre-formatted strings), reusing the SP1 `ItemsControl` table pattern. French copy.
- DI: register `ISitePermissionGateway`/`SitePermissionGateway`, `IPermissionsCollector`,
  `IPermissionsReadService` (in `AddLinkkGovernance` / `AppHost` as appropriate, mirroring SP1).

## Component 5 — Pipeline integration

Extend `AuditScanScope` with `Permissions` (and a combined default that does sites+groups+
permissions, or keep `SitesAndGroups` and add `Full`). `AuditScanService.RunScanAsync`: when the
scope includes permissions, after persisting sites/groups, call
`IPermissionsCollector.CollectAsync(connection, <site urls from the catalog>, progress, ct)` and
`IAuditStore.SavePermissionsAsync`. Update the completed scan's status; a permissions-phase error
follows the same Failed-recording path. The "Scanner le tenant" button runs the full scope.

## Testing

- **Unit (`tests/App.Workers.Governance.Tests`):**
  - `PermissionsAggregates` — forward grouping (roles collapse per principal/resource), reverse
    grouping, `ReverseFor` substring, empty input.
  - `PermissionsCollector` — substitute `ISitePermissionGateway`: multiple sites aggregate; one
    site's gateway throwing is skipped (logged) without failing the whole collect; progress per
    site; flattening one `SiteRoleAssignment` with N roles → N `AuditPermission` rows.
  - `IPermissionsReadService` — substitute `IAuditStore`: no scan → empty report; a scan → forward
    report built from stored permissions.
  - `AuditDbSchema` migration 2 applies over a v1 DB (adds `AuditPermissions`); `IAuditStore`
    permission round-trip (save → get).
- **VM/UI:** build clean + app smoke (no desktop test project). Confirm the Permissions section
  renders (empty without a snapshot) and the reverse lookup filters.

## Open dependencies / carry-overs

- Tenant-wide permission reads require the broker app-only path + admin consent (SP0 limitation);
  until a broker is deployed the scan yields the clear deferred error and the Permissions UI shows
  the last (empty) snapshot.
- `ISitePermissionGateway` per-site PnP load is the heavy part; the governor + Polly throttle it.
  Very large tenants will be slow — acceptable for a read-only audit; a later refinement can add
  incremental/parallel-bounded crawling.
- Group principals are recorded as groups (not expanded to effective users) in SP2; effective-
  access expansion is a later refinement joining SP1 group membership.
- Item-level unique permissions are out of scope (the expensive tail), deferred.
