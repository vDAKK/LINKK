# Permissions + Identity Migration Pillar — Design

**Date:** 2026-06-20
**Status:** Approved (interactive), pending implementation plan
**Program:** ShareGate-parity migration. Headline gap: faithful cross-tenant migration of
SharePoint permissions, driven by a real identity-resolution layer.

## Context

The migration-side permissions code already exists and is wired, contrary to the "Phase 0
stub" label:

- `IPermissionsCopyService` / `PermissionsCopyService`
  (`src/App.Workers.Permissions/PermissionsCopyService.cs`) implements **site**, **list**, and
  **item-level** role-assignment copy via PnP.Core, with break-inheritance and an OOB-role binding.
- It is invoked from `MigrationViewModel.ApplyOptionalPermissionsAsync`
  (`src/App.Desktop/ViewModels/MigrationViewModel.cs:1731`) behind the `CopySitePermissions`,
  `CopyListPermissions`, `CopyItemPermissions` toggles.
- `MappingService` (`src/App.Workers.Identity/MappingService.cs`) builds a **per-job** principal
  mapping table (`MappingType.User`) by scanning list User-fields + the site associated groups,
  supports manual `SetTargetAsync` and an `AutoResolveAsync` (target `EnsureUserAsync`).

The capability is real but **falls short of ShareGate** in five concrete ways:

1. **PermissionsCopyService ignores the mapping table.** It re-resolves each principal at apply
   time via `EnsureUserAsync(sourceLogin)` (`ResolveTargetPrincipalIdAsync`,
   `PermissionsCopyService.cs:363`). The user-curated, auto-resolved mapping is never consulted, so
   cross-tenant runs (different login claims) drop principals that the mapping table could resolve.
2. **`IdentityResolver` is a stub** (`src/App.Workers.Identity/IdentityResolver.cs`) returning
   `null`; no Graph resolution exists.
3. **SharePoint groups are not recreated.** Group principals are bound by `EnsureUser(loginName)`,
   which cannot recreate an SP group on the target. `MappingService` only scans `MappingType.User`.
4. **Custom permission levels are dropped silently.** `GetRoleDefinitionByTypeAsync`
   (`PermissionsCopyService.cs:376`) matches only OOB roles by `RoleTypeKind`; custom role
   definitions (RoleTypeKind == None) return null and the assignment is skipped.
5. **No audit-trail recording** of permission results, and **no preflight** of how many principals
   are unresolved before the run.

This pillar elevates the existing code to ShareGate parity. It does **not** rewrite the working
read/apply mechanics; it inserts a real resolution layer, group + custom-role migration, mapping
import/export, audit recording, and a preflight.

## Goals

Faithful cross-tenant migration of:

- Site / list / item **role assignments** (already present — re-pointed through the resolver).
- **SharePoint groups**: recreate custom groups on the target and add resolved members; bind their
  role assignments. Map default associated groups (Owners/Members/Visitors) to the target site's
  associated groups instead of recreating them.
- **Custom permission levels** (role definitions): recreate missing ones on the target and bind
  assignments to the matching definition (custom or OOB).

Driven by a **per-job principal mapping table** that:

- Covers Users **and** Groups.
- Is resolved by a layered `IIdentityResolver` (mapping → Graph → SharePoint `EnsureUser`).
- Is **editable** in the Mappings UI, with **CSV import/export** for reuse across jobs.

With **audit-trail recording** of every permissions phase and a **preflight** that reports
principals / groups / custom roles to migrate and the unresolved count before applying.

## Non-goals

- No tenant-wide permissions *reporting* — that is the separate, already-specced governance pillar
  (`2026-06-20-governance-permissions-design.md`, read-only). This pillar is migration (write).
- No **global** (cross-job) mapping store. Mapping stays per-job; CSV import/export covers reuse.
- No sharing-link / external-sharing migration (later).
- No effective-permission flattening: a group is migrated as a group, not expanded into per-user
  direct grants.
- No SharePoint **security-trimmed** item-level perf optimisation beyond the existing 5000-row CAML
  paging (carry-over; see Open dependencies).

## Increments

The pillar ships as three increments, each its own implementation-plan phase. All three are
designed here; the plan sequences them.

- **P1 — Identity core + custom roles.** Real `IIdentityResolver`; mapping table covers groups; CSV
  import/export; `PermissionsCopyService` consumes the resolver + mapping; custom role-definition
  migration. Largest correctness win; ships independently.
- **P2 — Group migration.** Recreate custom SP groups + resolved members; group mapping; associated-
  group mapping.
- **P3 — UX preflight + audit.** Permissions preview, unresolved surfacing, re-run-permissions-only,
  audit-trail recording, end-of-run permissions report.

---

## Component 1 — Identity resolver (P1)

Replace the stub with a layered resolver. New abstraction in `LINKK.Workers.Identity`:

```csharp
public enum ResolutionMethod { Mapping, Graph, EnsureUser, None }

public sealed record PrincipalResolution(
    string? TargetLogin,           // SharePoint login name usable with AddRoleDefinition / member add
    ResolutionMethod Method,
    bool IsGroup);                 // target principal is an SP/security group

public interface IIdentityResolver
{
    // Resolve one source principal (login claim / UPN / mail / group login) to a target login.
    Task<PrincipalResolution> ResolveAsync(
        Job job, MappingType kind, string sourceKey, CancellationToken ct);
}
```

Resolution chain (first non-null wins), inside `IdentityResolver`:

1. **Mapping table** — `IJobStore.FindMappingAsync(job.Id, kind, sourceKey)`; if
   `Status == Resolved` and `TargetKey` non-empty → `(TargetKey, Mapping, isGroup)`.
2. **Graph** — if `IGraphPrincipalGateway` is available (non-null), look up the source principal's
   UPN/mail (for users) or display name / mail-nickname (for groups) on the **target** tenant; on a
   confident single match, persist it back into the mapping table (`Status = Resolved`,
   `Method` recorded in `Note`) and return `(targetLogin, Graph, isGroup)`.
3. **SharePoint `EnsureUser`** — current fallback: `targetCtx.Web.EnsureUserAsync(normalized)`
   (claim-normalised as `MappingService.NormalizeForEnsureUser`). Persist as a resolved mapping.
4. Else `(null, None, …)` → caller treats as unresolved.

`IGraphPrincipalGateway` (seam, real impl in `App.Infrastructure` next to `GraphClientFactory`):

```csharp
public sealed record GraphPrincipalMatch(string ObjectId, string UserPrincipalName, string DisplayName, bool IsGroup);

public interface IGraphPrincipalGateway
{
    Task<GraphPrincipalMatch?> FindUserAsync(TenantConnection target, string upnOrMail, CancellationToken ct);
    Task<GraphPrincipalMatch?> FindGroupAsync(TenantConnection target, string displayNameOrMail, CancellationToken ct);
}
```

Registered only when the broker Graph path is present; otherwise the resolver is constructed with a
null gateway and **skips step 2** (graceful degradation — see Hard dependency). The resolver is the
single chokepoint `PermissionsCopyService` and `GroupMigrator` call; tests substitute the gateway
and the job store.

The legacy `IIdentityResolver.ResolveUserAsync/ResolveGroupAsync` signature is replaced by the
single `ResolveAsync`; `MappingService.AutoResolveAsync` is refactored to call the resolver (so the
"Auto-résoudre" button and the apply path share one code path) and extended to also resolve
`MappingType.Group` mappings.

## Component 2 — Mapping table: groups + CSV (P1)

- `MappingService.ScanListPrincipalsAsync` already creates `MappingType.User` rows. Add **group
  scanning**: collect SP groups referenced by the selected lists' and the site web's role
  assignments (reuse the read in `SitePermissionGateway`, see Component 4) and create
  `MappingType.Group` rows (`Unresolved`, `Note = group title`).
- `AutoResolveAsync` resolves both `User` and `Group` mappings through `IIdentityResolver`.
- **CSV import/export** (new `IMappingPortability` or methods on `MappingService`):
  - Export: `JobId,Type,SourceKey,SourceDisplay,TargetKey,Status` for all job mappings.
  - Import: upsert by `(Type, SourceKey)`; rows with a non-empty `TargetKey` become
    `Status = Manual`. Unknown columns ignored; malformed rows reported, not fatal.
- Persistence is the existing `SqliteJobStore` mapping table; no schema change (Type column already
  distinguishes User/Group).

## Component 3 — Custom role definitions (P1, `RoleDefinitionMigrator`)

New service in `LINKK.Workers.Permissions`:

```csharp
public interface IRoleDefinitionMigrator
{
    // Ensure every custom source role definition exists on target; return a name→targetRoleDef map.
    Task<RoleDefinitionMap> EnsureAsync(TenantConnection source, TenantConnection target, CancellationToken ct);
}
```

- Read source `Web.RoleDefinitions` (Id, Name, Description, RoleTypeKind, BasePermissions).
- A role is **custom** when `RoleTypeKind == None` (OOB levels carry a non-None kind). For each
  custom level missing on target (by Name), create it with the same `BasePermissions`
  (`PermissionKind` set) via PnP.Core `RoleDefinitions.AddAsync`.
- `RoleDefinitionMap` resolves an assignment's bound role to a target definition: **by name** for
  custom levels, **by `RoleTypeKind`** for OOB (current behaviour preserved). Replaces the
  type-only `GetRoleDefinitionByTypeAsync`.
- "Limited Access" and hidden/system levels are excluded from both creation and binding.

## Component 4 — PermissionsCopyService rewrite (P1 wiring, P2 groups)

Read of source assignments is factored behind the same seam the governance pillar defines,
`ISitePermissionGateway` (`App.Infrastructure`), so source reads are shared and substitutable. The
apply side changes:

- Inject `IIdentityResolver`, `IRoleDefinitionMigrator`, and (P2) `IGroupMigrator`.
- Per run, **once**: `EnsureAsync` custom role defs (Component 3); (P2) migrate groups (Component 5);
  build the resolver context for the job.
- For each assignment (site/list/item): resolve the principal via `IIdentityResolver.ResolveAsync`
  (mapping-first); bind via `RoleDefinitionMap` (custom or OOB). Unresolved principals increment the
  `PrincipalsUnresolved` count (already in `PermissionsCopyResult`) and are recorded for the
  preflight/report rather than silently dropped.
- Filter "Limited Access" and system roles. Group principals bind to the **target group login** from
  the group mapping (P2) instead of `EnsureUser`.
- Item-level copy keeps the existing `ItemId`-mapping gate and 5000-row CAML paging.

`PermissionsCopyResult` gains `RoleDefinitionsCreated` and `IReadOnlyList<string> UnresolvedPrincipals`
(names) for the report; existing counters unchanged.

## Component 5 — Group migration (P2, `GroupMigrator`)

```csharp
public sealed record GroupMigrationResult(int GroupsCreated, int GroupsMapped, int MembersAdded, int MembersUnresolved, IReadOnlyList<string> Errors);

public interface IGroupMigrator
{
    Task<GroupMigrationResult> MigrateAsync(Job job, IReadOnlyCollection<string> sourceGroupLogins, CancellationToken ct);
}
```

- Input: the set of source SP group logins referenced by the assignments being copied.
- **Associated groups** (source `AssociatedOwner/Member/VisitorGroup`) → map to the target site's
  corresponding associated groups; record as `MappingType.Group` resolved rows. Not recreated.
- **Custom groups**: if a group mapping already resolves to an existing target group, use it; else
  create the group on target (`Web.SiteGroups.AddAsync(title)`, copy Description/OwnerTitle where
  available), record the mapping.
- **Members**: read source group members; resolve each via `IIdentityResolver` (User kind); add
  resolved users to the target group; count unresolved.
- Idempotent: re-running maps to the existing group and adds only missing members.

## Component 6 — Orchestration, preflight, audit, report (P3)

- **Ordering** in `ApplyOptionalPermissionsAsync`: (1) role definitions, (2) groups+members,
  (3) site, (4) list, (5) item. (1)/(2) run once per job before the per-list loop.
- **Preflight** (`IPermissionsPreflight` or a method returning a summary): without applying, count
  principals (users/groups), custom role defs to create, and **unresolved** principals (resolver in
  dry mode). Surfaced in the UI before the user commits, with a shortcut to the Mappings tab.
- **Re-run permissions only**: a command that re-applies permissions for the current job using the
  now-edited mappings, without re-copying content (idempotent apply).
- **Audit**: each phase records an `AuditEvent` via `IAuditTrail` (reusing the pattern added to
  `MigrationViewModel.RecordMigrationAuditAsync`): `Type = ArtifactMigrated/ArtifactFailed`,
  `Kind = SitePermission/ListPermission/ItemPermission/SharePointGroup`, `CountsJson` with the
  copied/unresolved/skipped/created counters. Surfaces in the Journal d'audit screen.
- **Report**: end-of-run permissions summary appended to the migration log and the job CSV report
  (unresolved principal list so the user knows exactly what to fix).

## UI (Mappings tab — P1 edit/CSV, P3 preflight)

`MappingsView` / `MappingsViewModel` already render the per-job mapping table. Additions:

- Show **Type** (User/Group), resolution **Method** (Mapping/Graph/EnsureUser, recorded in `Note`),
  and an editable target.
- Buttons: **Importer CSV**, **Exporter CSV**, **Auto-résoudre (Graph)** (calls `AutoResolveAsync`).
- A filter for `Unresolved` only.
- (P3) a **preflight banner** in the Migration flow: "N principaux, G groupes, R rôles custom — U
  non résolus" with a link to Mappings and a "Re-résoudre" action.
French copy throughout; reuse existing table/pill styles.

## Data flow

```
Source read (ISitePermissionGateway: web + unique-list/item role assignments, groups, role defs)
  → RoleDefinitionMigrator.EnsureAsync (target custom levels)            [once/run]
  → GroupMigrator.MigrateAsync (target groups + resolved members)        [once/run, P2]
  → per assignment: IIdentityResolver.ResolveAsync (mapping → Graph → EnsureUser)
  → bind RoleDefinitionMap (custom|OOB) on target (site/list/item)
  → IAuditTrail.RecordAsync per phase + report (P3)
```

## Hard dependency / degradation

Graph auto-resolution (Component 1, step 2) needs **Graph tokens for source and target tenants**.
Today only the **broker** path provides Graph; governance registers a `DeferredGraphTokenProvider`
that fails at call time. Therefore:

- `IGraphPrincipalGateway` is **optional** (nullable injection). When the broker Graph path is not
  registered, the resolver omits step 2 and relies on the mapping table + `EnsureUser`. The pillar is
  fully functional without Graph; Graph only raises the auto-resolution hit rate.
- The preflight states clearly whether Graph resolution is active, so a low resolve rate is
  explained rather than mysterious.

## Testing

- **Unit (`tests/App.Workers.Identity.Tests`, `tests/App.Workers.Permissions.Tests`):**
  - `IdentityResolver` chain precedence: mapping wins over Graph wins over EnsureUser; null gateway
    skips Graph; a Graph hit persists the mapping; group vs user kind routing.
  - Mapping CSV round-trip: export then import reproduces rows; malformed row reported not fatal;
    import upsert by `(Type, SourceKey)` sets `Manual`.
  - `RoleDefinitionMigrator`: diff selects only missing custom levels; OOB bound by type, custom by
    name; "Limited Access"/system excluded; `RoleDefinitionMap` lookups.
  - `GroupMigrator` (substitute gateways): associated groups mapped not created; custom group created
    once then reused; members resolved/unresolved counts; idempotent re-run adds only missing members.
  - `PermissionsCopyService` apply (substitute resolver + role map + gateway): mapping-resolved
    principal bound; unresolved counted + listed; custom role bound; group principal bound to mapped
    target group.
- **Seams:** `IGraphPrincipalGateway`, `ISitePermissionGateway`, `IIdentityResolver`,
  `IRoleDefinitionMigrator`, `IGroupMigrator` — all substitutable.
- **Live PnP / Graph:** build clean + app smoke (no live integration test project).

## DI / wiring

- `App.Workers.Identity`: replace `IdentityResolver` registration with the real one (resolver depends
  on `IJobStore`, `IPnPContextProvider`, optional `IGraphPrincipalGateway`).
- `App.Workers.Permissions`: register `IRoleDefinitionMigrator`, `IGroupMigrator`; inject the resolver
  + role migrator into `PermissionsCopyService`.
- `App.Infrastructure`: register `ISitePermissionGateway` (shared with governance), and
  `IGraphPrincipalGateway` **only** when the broker Graph path is present (mirror the governance
  `IGraphTokenProvider` registration guard).
- `MigrationViewModel` / `MappingsViewModel`: inject the preflight + CSV port; wire the new commands.

## Open dependencies / carry-overs

- Tenant Graph reads require the broker app-only path + admin consent (same SP0 limitation as the
  governance pillar). Without it, Graph resolution is inert (documented degradation).
- Item-level permissions remain capped at the existing 5000-row CAML window; paging beyond that is a
  later refinement (shared with the governance item-level deferral).
- Cross-tenant **member visibility**: reading source group membership for closed/security groups may
  require Graph; where SP cannot enumerate members, the group is created and its role bound but
  members are reported unresolved for manual completion.
