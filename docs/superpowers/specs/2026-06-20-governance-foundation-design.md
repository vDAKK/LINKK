# Governance Audit — Foundation Tenant-Crawl (Sub-project 0) — Design

**Date:** 2026-06-20
**Status:** Approved (design), pending implementation plan
**Program:** Governance audit suite (ShareGate Protect / Syskit Point-style), built as
modules inside the LINKK desktop app. This is sub-project **0 of 6**: the shared
foundation every later pillar (Inventory, Permissions, External sharing, Hygiene,
Active governance) builds on.

## Context

LINKK is a .NET 10 / Avalonia desktop SharePoint migration tool. The user wants a
tenant-wide governance/audit capability comparable to ShareGate Protect and Syskit
Point: inventory of all sites/Teams/groups, tenant-wide permissions reporting,
external-sharing audit, hygiene/lifecycle, and active governance — integrated as
desktop modules that scan the connected tenant **app-only**, store results locally,
and surface reports in the UI.

The whole suite is too large for one spec. It is decomposed into sub-projects with a
dependency order; this spec covers **only the foundation** that the rest reuse:
app-only Graph auth, tenant-wide enumeration of sites + groups, a dedicated snapshot
datastore, and a scan-orchestration pipeline with a minimal "Gouvernance" UI.

Existing infra this reuses:
- **Broker app-only tokens.** `LINKK.Broker` mints app-only tokens via MSAL
  `AcquireTokenForClient` (`TokenMinter`/`MsalTokenAcquirer`), currently restricted to
  a bare SharePoint host resource (`{host}/.default`). The app registration already
  provisions `Sites.FullControl.All` + `User.Read.All` + `Group.Read.All` application
  permissions (see `tools/AppRegistration.Provisioner`).
- **Desktop broker client.** `IBrokerClient.GetTokenAsync(apiKey, tenantId, spHost)`
  → access token; `BrokerClient` posts `{ tenantId, resource }` with `X-Api-Key`.
- **SQLite + Dapper** via `ISqliteConnectionFactory` / `SqliteSchema` (migration job
  state lives in `linkk.db`).
- **Graph + PnP.Core** clients; **ThrottlingGovernor** + Polly for rate control.

> Naming: the desktop already has `AuditView` (pre-migration migrability dashboard)
> and `AuditTrailView` (compliance trail). This governance suite uses a NEW nav group
> **"Gouvernance"** to avoid collision.

## Goals (sub-project 0 only)

- Obtain an app-only **Microsoft Graph** token for the connected tenant via the broker.
- Enumerate **all** site collections + sub-sites and all M365 groups/Teams in the
  tenant into an in-memory `TenantCatalog`.
- Persist each scan as a timestamped **snapshot** in a dedicated `linkk-audit.db`.
- Provide an `IAuditScanService.RunScanAsync(...)` pipeline (throttled, cancellable,
  progress-reporting) that later pillars plug collectors into.
- A minimal **"Gouvernance"** screen: trigger a scan, watch progress, see the latest
  snapshot's site/group counts.

## Non-goals (sub-project 0)

- No permissions crawl, external-sharing, hygiene, or governance policies (those are
  sub-projects 1–5).
- No CSV/Excel export or scheduling yet (cross-cutting, later).
- No incremental/delta scans — each run is a full snapshot. Delta is a later concern.
- No write/remediation operations — read-only.

## Architecture

```
Gouvernance UI ─► IAuditScanService.RunScanAsync(conn, scope, progress, ct)
                        │  (App.Workers.Governance)
                        ├─ IGraphTokenProvider.GetTokenAsync(conn)  ── app-only Graph token (broker)
                        ├─ ITenantCrawler.EnumerateAsync(conn, progress)  ── sites + groups via Graph
                        └─ IAuditStore.SaveSnapshotAsync(scan, catalog)   ── linkk-audit.db (snapshot)
```

New project **`src/App.Workers.Governance`** (mirrors `App.Workers.Discovery`), so the
governance crawl is isolated from migration workers and can grow its own collectors.

## Component 1 — App-only Graph token

- **Broker:** extend the mint path so a request can target the **Graph** resource, not
  only a SharePoint host. `TokenMinter.MintAsync` currently builds `{spHost}/.default`
  and rejects anything that isn't a bare https SP host. Add support for the literal
  resource `https://graph.microsoft.com` → scope `https://graph.microsoft.com/.default`.
  Keep the existing SP-host validation for SP resources; branch on whether the
  requested resource is the Graph host. The `/token` endpoint + `TokenRequest` already
  carry a `Resource` string — no contract change, just minter logic + a guard so only
  the known Graph host and valid SP hosts are accepted (reject arbitrary resources).
- **Desktop:** `IGraphTokenProvider.GetTokenAsync(TenantConnection conn, ct)` →
  `string` access token, implemented over `IBrokerClient` by requesting
  `resource = "https://graph.microsoft.com"`. Reuses the stored API key (the same
  `IApiKeyProvider`/secret-store mechanism the audit-trail signer used).
- A thin `IGraphClientFactory.CreateAsync(conn, ct)` returns a `GraphServiceClient`
  whose auth provider injects the broker Graph token as a bearer header (a delegating
  `IAuthenticationProvider`/`DelegateAuthenticationProvider`-style shim). Lives in
  `App.Infrastructure` next to the existing SharePoint auth shims.

## Component 2 — Tenant crawler

`src/App.Workers.Governance/Crawl/`:

```csharp
public interface ITenantCrawler
{
    Task<TenantCatalog> EnumerateAsync(
        TenantConnection connection, IProgress<CrawlProgress>? progress, CancellationToken ct);
}

public sealed record TenantCatalog
{
    public required IReadOnlyList<AuditSite> Sites { get; init; }
    public required IReadOnlyList<AuditGroup> Groups { get; init; }
}

public sealed record AuditSite
{
    public required string SiteId { get; init; }       // Graph site id (host,siteGuid,webGuid)
    public required string Url { get; init; }
    public required string Title { get; init; }
    public string? Template { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? LastActivityAt { get; init; }
    public long? StorageUsedBytes { get; init; }
    public bool IsTeamsConnected { get; init; }
    public string? GroupId { get; init; }              // owning M365 group, if any
}

public sealed record AuditGroup
{
    public required string GroupId { get; init; }
    public required string DisplayName { get; init; }
    public required string GroupType { get; init; }     // Unified (M365) / Security / Team
    public string? Visibility { get; init; }            // Public / Private
    public int? MemberCount { get; init; }
    public int? OwnerCount { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
}

public sealed record CrawlProgress
{
    public required string Phase { get; init; }         // "Sites" | "Groupes"
    public required int Done { get; init; }
    public int? Total { get; init; }
    public string? Current { get; init; }
}
```

`TenantCrawler` (Graph-backed):
- **Sites:** `GET /sites/getAllSites` (app-only, paged via `@odata.nextLink`) — the
  modern tenant-wide enumeration; map each to `AuditSite`. If `getAllSites` is
  unavailable, fall back to `GET /sites?search=*` (paged), logging the degraded mode.
  Storage/last-activity that aren't on the site object are left null in sub-project 0
  (enriched later from admin reports).
- **Groups:** `GET /groups` paged, `$select` the needed fields; classify
  `Unified`/`Security` from `groupTypes`/`securityEnabled`; `Team` when the group has a
  Teams resource (best-effort from `resourceProvisioningOptions`). Member/owner counts
  via `$count` or a follow-up `members/$count` (use `ConsistencyLevel: eventual`).
- Throttled through the existing governor; 429/Retry-After honored via Polly. Cancels
  cooperatively; reports `CrawlProgress` per page.

## Component 3 — Snapshot datastore

A **separate** SQLite database `linkk-audit.db` (not the migration `linkk.db`), so
governance snapshots — which grow large across later pillars — never contend with job
state. Mirror the existing factory/schema pattern:

- `IAuditSqliteConnectionFactory` / `AuditSqliteConnectionFactory` (own `DatabasePath`
  = `%LocalAppData%/LINKK/linkk-audit.db`, WAL, `EnsureLatestAsync`).
- `AuditDbSchema` migration 1:
  ```sql
  CREATE TABLE AuditScans (
    Id TEXT PRIMARY KEY, TenantId TEXT NOT NULL, Scope TEXT NOT NULL,
    StartedAt TEXT NOT NULL, CompletedAt TEXT NULL, Status TEXT NOT NULL,
    SiteCount INTEGER NOT NULL DEFAULT 0, GroupCount INTEGER NOT NULL DEFAULT 0,
    Error TEXT NULL );
  CREATE TABLE AuditSites (
    ScanId TEXT NOT NULL REFERENCES AuditScans(Id) ON DELETE CASCADE,
    SiteId TEXT NOT NULL, Url TEXT NOT NULL, Title TEXT NOT NULL, Template TEXT NULL,
    CreatedAt TEXT NULL, LastActivityAt TEXT NULL, StorageUsedBytes INTEGER NULL,
    IsTeamsConnected INTEGER NOT NULL DEFAULT 0, GroupId TEXT NULL );
  CREATE INDEX IX_AuditSites_ScanId ON AuditSites(ScanId);
  CREATE TABLE AuditGroups (
    ScanId TEXT NOT NULL REFERENCES AuditScans(Id) ON DELETE CASCADE,
    GroupId TEXT NOT NULL, DisplayName TEXT NOT NULL, GroupType TEXT NOT NULL,
    Visibility TEXT NULL, MemberCount INTEGER NULL, OwnerCount INTEGER NULL,
    CreatedAt TEXT NULL );
  CREATE INDEX IX_AuditGroups_ScanId ON AuditGroups(ScanId);
  ```
- `IAuditStore` in `App.Application` (or `App.Workers.Governance` if it stays
  governance-local): `CreateScanAsync`, `SaveSitesAsync`, `SaveGroupsAsync`,
  `CompleteScanAsync`, `GetLatestScanAsync(tenantId)`, `GetSites/GroupsAsync(scanId)`.
  GUIDs as TEXT `ToString("D")`, timestamps ISO `"O"` — matching the migration store.

## Component 4 — Scan orchestration + UI

```csharp
public interface IAuditScanService
{
    Task<Guid> RunScanAsync(
        TenantConnection connection, AuditScanScope scope,
        IProgress<CrawlProgress>? progress, CancellationToken ct);
}
public enum AuditScanScope { SitesAndGroups }   // extended by later pillars
```

`AuditScanService`:
1. `CreateScanAsync` → new `AuditScans` row, status `Running`.
2. `ITenantCrawler.EnumerateAsync` → catalog (progress relayed).
3. `SaveSitesAsync` / `SaveGroupsAsync`; `CompleteScanAsync(status=Completed, counts)`.
4. On exception: `CompleteScanAsync(status=Failed, error)`; rethrow only if the caller
   needs it — the VM surfaces failures via toast, the scan row records the error.

UI: new nav group **"Gouvernance"** (in the shell, after "Pilotage"), one screen
`GovernanceViewModel` / `GovernanceView`:
- "Scanner le tenant" button (disabled when no source connected or while scanning),
  progress bar + `CrawlProgress.Phase`/`Current`, source-required empty state.
- After a scan (or on load via `GetLatestScanAsync`): two count cards — sites, groups —
  and the scan timestamp/status. The rich tables/reports come in sub-projects 1+.
- Errors via `ToastBus` (matching the other VMs).

DI: register the Graph token provider + client factory (App.Infrastructure), the audit
SQLite factory + store, the crawler + scan service (App.Workers.Governance), and the
`GovernanceViewModel` (AppHost), plus shell nav wiring.

## Testing

- **Unit (`tests/App.Workers.Governance.Tests`, new project):**
  - `TenantCrawler` Graph paging + mapping — abstract the Graph calls behind a thin
    seam (e.g. an `IGraphSitesGateway`/`IGraphGroupsGateway` returning plain DTOs) so
    the crawler's paging/mapping/classification logic is testable with substitutes,
    without a live `GraphServiceClient`. Cases: multi-page site enumeration aggregates;
    group-type classification (Unified/Security/Team); progress emitted per page;
    `getAllSites`→`search` fallback path.
  - `AuditScanService`: substitutes crawler + store; asserts a scan row is created,
    sites/groups saved, status Completed with correct counts; on crawler exception the
    scan is marked Failed with the error.
- **Integration (`tests/App.Infrastructure.Tests` or the governance test project):**
  `AuditDbSchema` migration applies on a `:memory:`/temp DB; `IAuditStore` round-trips a
  snapshot (create → save sites/groups → complete → read latest).
- **Broker (`broker/tests/LINKK.Broker.Tests`):** the minter returns a
  `graph.microsoft.com/.default` scope for the Graph resource and still produces the SP
  `{host}/.default` scope for SP hosts; arbitrary/unknown resources are rejected.
- **VM/UI:** build clean + app-startup smoke (no desktop test project).

## Open dependencies / risks

- **Admin consent.** Tenant-wide app-only reads require the customer tenant admin to
  grant the app registration's `Sites.FullControl.All` + `User.Read.All` +
  `Group.Read.All` (and later `Sites.Read.All`/`AuditLog.Read.All`). The app reg
  provisioner already lists these; the consent flow must cover the app-only grant
  (admin consent URL), distinct from the existing delegated SP consent. Sub-project 0
  assumes consent is in place; if a Graph call returns 403, the scan fails with a clear
  "admin consent required" message.
- **`getAllSites` availability/perms.** It needs `Sites.Read.All` (app). If the app reg
  has `Sites.FullControl.All` but not `Sites.Read.All`, confirm `getAllSites` works
  under FullControl or add `Sites.Read.All` to the provisioner. The `search=*` fallback
  covers gaps but is less complete.
- **Graph SDK version.** Reuse the `Microsoft.Graph` version already in
  `Directory.Packages.props`; the crawler's gateway seam isolates SDK specifics.

## Program build order (context — later sub-projects are specced separately)

0. Foundation (this spec) → 1. Inventory (enrich + report sites/groups) →
2. Tenant permissions → 3. External sharing/guests → 4. Hygiene/lifecycle →
5. Active governance. Reports/export/scheduling are cross-cutting, layered on once
there is data worth exporting (earliest after sub-project 1).
