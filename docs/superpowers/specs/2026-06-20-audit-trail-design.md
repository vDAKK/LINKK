# Compliance Audit Trail — Design

**Date:** 2026-06-20
**Status:** Approved (design), pending implementation plan
**Sub-project:** A of 2 (the other being the pre-migration Assessment module).

## Context

LINKK migrates SharePoint Online content (lists, libraries, items, files,
pages, permissions, groups) source → target, intra- and cross-tenant. The
job orchestrator (`App.Application/Jobs/JobOrchestrator.cs`) runs artifacts
through workers in parallel and tracks per-artifact state in SQLite.

The SQLite schema (`App.Infrastructure/Persistence/SqliteSchema.cs`,
migration 1) already declares an `AuditEvents` table, but **nothing writes to
or reads from it** — there is no audit interface, no emission in the
orchestrator, no reader, no UI. This sub-project wires up a compliance-grade
audit trail on top of that anticipated table.

> Naming note: a separate, unrelated `AuditView` / `AuditViewModel` exists in
> the desktop project. That is the **pre-migration Assessment** module (site
> migrability scoring) — sub-project B, designed separately. This trail uses a
> distinct view (`AuditTrailView` / "Journal d'audit") to avoid collision.

## Goals

- Record migration events into a tamper-evident, append-only trail.
- Make the verbosity configurable **per job** (`ErrorsOnly` / `Summary` / `Full`).
- Provide a consultation UI with filtering + an integrity indicator.
- Export the trail (CSV or JSON), with an optional cryptographic signature
  produced via the broker's existing KeyVault certificate.

## Non-goals

- No per-artifact audit by default (volume control via levels; `Full` is opt-in).
- No remote/centralised audit store — single-user desktop tool, local SQLite.
- No editing/redaction of audit events (append-only by design).

## Architecture overview

```
JobOrchestrator ──emit(gated by AuditLevel)──► IAuditTrail (App.Application)
                                                     │
                                          SqliteAuditTrail (App.Infrastructure)
                                                     │  serialized append (SemaphoreSlim)
                                                     ▼
                                          AuditEvents table (hash-chained, append-only)
                                                     ▲
        AuditTrailView / AuditTrailViewModel ────────┘  query / verify / export
                                                     │
                                          POST /audit/sign (broker, KeyVault cert)  ◄─ signed export only
```

## Component 1 — Domain model

`App.Domain`:

```csharp
public enum AuditLevel { ErrorsOnly, Summary, Full }

public enum AuditEventType
{
    JobStarted, JobCompleted, JobFailed, JobPaused, JobCancelled,
    ArtifactMigrated, ArtifactSkipped, ArtifactFailed, PhaseSummary,
}

public enum AuditOutcome { Success, Skipped, Failure, Info }

public sealed record AuditEvent
{
    public long Seq { get; init; }                 // monotonic order, set on append
    public required DateTimeOffset Timestamp { get; init; }
    public Guid? JobId { get; init; }
    public Guid? ArtifactId { get; init; }
    public required AuditEventType Type { get; init; }
    public required AuditOutcome Outcome { get; init; }
    public ArtifactKind? Kind { get; init; }
    public string? SourcePath { get; init; }
    public string? TargetPath { get; init; }
    public required string Message { get; init; }
    public string? Exception { get; init; }
    public string? CountsJson { get; init; }       // PhaseSummary: {migrated,skipped,failed}
    public required string Actor { get; init; }     // delegated account / executing tenant
    public string PrevHash { get; init; } = "";     // set on append
    public string Hash { get; init; } = "";         // set on append
}
```

`JobOptions` gains `public AuditLevel AuditLevel { get; init; } = AuditLevel.Summary;`.

## Component 2 — Integrity (hash chain)

- Canonical serialization of the event's semantic fields (everything except
  `Seq`, `PrevHash`, `Hash`) → UTF-8 bytes in a fixed field order.
- `Hash = SHA256(PrevHash ‖ canonicalBytes)`, hex-encoded.
- `PrevHash` = `Hash` of the previous event by `Seq`; genesis `PrevHash` = 64 zeros.
- **Append is serialized** with a `SemaphoreSlim(1,1)` inside `SqliteAuditTrail`,
  because the orchestrator executes artifacts in parallel (`MaxParallelism`) and
  the chain must stay linear. Each append: read current tail hash, compute new
  hash, INSERT, all under the semaphore.
- Table is **append-only**: the code performs only INSERT and SELECT — never
  UPDATE or DELETE on `AuditEvents`.
- `VerifyAsync` walks rows ordered by `Seq`, recomputes each hash, and reports
  the first break (if any). Run automatically when the trail view opens, and on
  demand via a "Vérifier l'intégrité" button.

## Component 3 — Interface + persistence

`App.Application`:

```csharp
public interface IAuditTrail
{
    Task RecordAsync(AuditEvent e, CancellationToken ct);
    Task<IReadOnlyList<AuditEvent>> QueryAsync(AuditQuery filter, CancellationToken ct);
    Task<ChainVerification> VerifyAsync(CancellationToken ct);
    Task<AuditExport> ExportAsync(AuditQuery filter, ExportFormat fmt, bool signed, CancellationToken ct);
}

public sealed record AuditQuery
{
    public Guid? JobId { get; init; }
    public AuditEventType? Type { get; init; }
    public AuditOutcome? Outcome { get; init; }
    public DateTimeOffset? From { get; init; }
    public DateTimeOffset? To { get; init; }
    public int Skip { get; init; }
    public int Take { get; init; } = 100;
}

public sealed record ChainVerification(bool Intact, long? FirstBrokenSeq, long Count);
public enum ExportFormat { Csv, Json }
public sealed record AuditExport(ExportFormat Format, byte[] Content, string SuggestedFileName, bool Signed);
```

`App.Infrastructure`:

- `SqliteAuditTrail : IAuditTrail` — implements append (hash chain + semaphore),
  query (filter + pagination), verify, export.
- **Schema migration 2** extends `AuditEvents` with columns: `Type`, `Outcome`,
  `Kind`, `SourcePath`, `TargetPath`, `CountsJson`, `Actor`, `PrevHash`, `Hash`.
  The existing `Id INTEGER PRIMARY KEY AUTOINCREMENT` column **is** `Seq` (mapped
  to `AuditEvent.Seq`) — no separate Seq column is added. Plus
  indexes `IX_AuditEvents_Type`, `IX_AuditEvents_Timestamp` (and keep
  `IX_AuditEvents_JobId`). The existing `Level`/`Message`/`Exception` columns are
  retained (`Message`, `Exception` reused; `Level` mapped from `Outcome`).
- Registered in `InfrastructureServiceCollectionExtensions`.

## Component 4 — Emission points (orchestrator)

`JobOrchestrator` injects `IAuditTrail`. Gating by `job.Options.AuditLevel`:

| Event | ErrorsOnly | Summary | Full | Where in orchestrator |
|---|---|---|---|---|
| `JobStarted` | ✓ | ✓ | ✓ | top of `StartJobAsync` |
| `JobCompleted` | ✓ | ✓ | ✓ | end of `StartJobAsync` |
| `JobFailed`/`Paused`/`Cancelled` | ✓ | ✓ | ✓ | respective handlers |
| `ArtifactFailed` | ✓ | ✓ | ✓ | `ExecuteArtifactAsync` when `FinalState == Failed` |
| `PhaseSummary` (per `ArtifactKind`, counts) | — | ✓ | ✓ | end of `StartJobAsync`, aggregated |
| `ArtifactMigrated` / `ArtifactSkipped` | — | — | ✓ | `ExecuteArtifactAsync` per outcome |

`Actor` is sourced from the executing delegated identity (the connection's
account). Emission is best-effort: an audit write failure is logged but does
**not** fail the migration (the trail records availability gaps rather than
blocking work).

## Component 5 — Signed export

- Export builds the filtered event list, serializes to CSV or JSON.
- **JSON signed envelope:**
  ```json
  {
    "events": [ ... ],
    "exportedAt": "2026-06-20T...Z",
    "count": 1234,
    "firstHash": "…", "lastHash": "…",
    "signature": "base64(RS256)",
    "certThumbprint": "…",
    "algorithm": "RS256"
  }
  ```
- Signature covers the digest `SHA256(firstHash ‖ lastHash ‖ count)`.
- **New broker endpoint** `POST /audit/sign` (LINKK.Broker) accepts the digest,
  signs with the KeyVault certificate via the existing `ICertificateProvider`,
  returns `{ signature, certThumbprint, algorithm }`. Authenticated with the same
  API-key scheme as the other broker endpoints.
- Verification is offline: recompute the digest from the events, verify the
  signature against the public certificate.
- **Degradation:** if the broker is unreachable, export proceeds **unsigned**
  with a user-visible warning. CSV export is never signed (signature lives only
  in the JSON envelope).

## Component 6 — UI

- New `AuditTrailView` + `AuditTrailViewModel` ("Journal d'audit"), placed in the
  "Pilotage" navigation group alongside the assessment `AuditView`.
- Paginated, filterable list (job, level/type, outcome, date range), following
  the existing card/pill/row styling.
- Header shows the chain integrity badge (✓ intègre / ✗ altéré au Seq N) from
  `VerifyAsync`.
- Buttons: **Export CSV**, **Export JSON**, **Export JSON signé**. Signed export
  surfaces the broker-unreachable warning when it degrades.

## Testing

- **Unit:** hash-chain append + `VerifyAsync` (intact, single-tamper detection,
  deletion detection); level gating produces the expected event set per level;
  canonical serialization is stable.
- **Concurrency:** parallel `RecordAsync` calls yield a linear, intact chain.
- **Integration (`App.Infrastructure.Tests`):** migration 2 applies cleanly over
  a migration-1 DB; query filters + pagination; export round-trips and a signed
  envelope verifies against a test certificate (broker sign endpoint faked).
- **Orchestrator:** emission points fire with correct types/outcomes for a job
  run with mixed artifact results, at each level.

## Open dependencies

- Broker `/audit/sign` endpoint + a public-cert distribution path for offline
  verification (thumbprint embedded; public cert retrievable from broker).
- `Actor` value plumbing from the active connection into the orchestrator.

## Order

Sub-project A (this trail) is built first — fully scoped, foundational, smaller.
Sub-project B (pre-migration Assessment) is brainstormed and specced separately
afterward.
