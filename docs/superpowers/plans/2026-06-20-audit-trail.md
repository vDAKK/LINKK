# Compliance Audit Trail Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Wire the dormant `AuditEvents` table into a tamper-evident, append-only compliance audit trail with per-job verbosity, a consultation UI, and signed export.

**Architecture:** The `JobOrchestrator` emits `AuditEvent`s (gated by `JobOptions.AuditLevel`) through an `IAuditTrail` interface. `SqliteAuditTrail` appends them as a SHA-256 hash chain under a single-writer semaphore (append-only). A new `AuditTrailView` queries, verifies, and exports the trail; signed export uses a new broker `/audit/sign` endpoint backed by the existing KeyVault certificate.

**Tech Stack:** .NET 10, C#, Dapper + Microsoft.Data.Sqlite, xUnit + FluentAssertions + NSubstitute, Avalonia 12 + CommunityToolkit.Mvvm, ASP.NET minimal APIs (broker).

## Global Constraints

- Target framework `net10.0`; `TreatWarningsAsErrors=true` for non-test projects (tests have it off). Code must compile warning-clean.
- Central Package Management is on (`Directory.Packages.props`) — no inline package versions in csproj; add a `PackageVersion` centrally if a new package is needed (none expected).
- Nullable enabled, `ImplicitUsings` enabled.
- SQLite GUIDs are stored as `TEXT` via `Guid.ToString("D")` (see `SqliteJobStore`); follow that convention.
- Audit table is **append-only**: production code issues only `INSERT`/`SELECT` against `AuditEvents` — never `UPDATE`/`DELETE`.
- French is the UI copy language (match existing views); code identifiers and comments in English.
- Broker endpoints authenticate via the `X-Api-Key` header (see `TokenEndpoints`).

---

## File Structure

**Create:**
- `src/App.Domain/AuditEvent.cs` — `AuditEvent` record.
- `src/App.Domain/AuditCanonical.cs` — pure canonical-serialization + hash + chain helpers.
- `src/App.Application/Audit/IAuditTrail.cs` — interface + `AuditQuery`, `ChainVerification`, `ExportFormat`, `AuditExport`.
- `src/App.Application/Audit/IAuditSigner.cs` — signing abstraction (broker-backed).
- `src/App.Infrastructure/Persistence/SqliteAuditTrail.cs` — `IAuditTrail` impl.
- `src/App.Infrastructure/Audit/BrokerAuditSigner.cs` — `IAuditSigner` over `IBrokerClient`.
- `broker/src/LINKK.Broker/Endpoints/AuditEndpoints.cs` — `/audit/sign`.
- `broker/src/LINKK.Broker/Contracts/AuditContracts.cs` — sign request/response DTOs.
- `src/App.Desktop/ViewModels/AuditTrailViewModel.cs` — trail VM.
- `src/App.Desktop/Views/AuditTrailView.axaml` (+`.axaml.cs`) — trail view.
- `tests/App.Domain.Tests/AuditCanonicalTests.cs`
- `tests/App.Infrastructure.Tests/SqliteAuditTrailTests.cs`
- `tests/App.Infrastructure.Tests/BrokerAuditSignerTests.cs`
- `tests/App.Application.Tests/JobOrchestratorAuditTests.cs`
- `broker/tests/LINKK.Broker.Tests/AuditEndpointTests.cs`

**Modify:**
- `src/App.Domain/Enums.cs` — add `AuditLevel`, `AuditEventType`, `AuditOutcome`.
- `src/App.Domain/Job.cs` — add `AuditLevel` to `JobOptions`.
- `src/App.Infrastructure/Persistence/SqliteSchema.cs` — migration 2.
- `src/App.Infrastructure/InfrastructureServiceCollectionExtensions.cs` — register `IAuditTrail`, `IAuditSigner`.
- `src/App.Application/Jobs/JobOrchestrator.cs` — inject + emit.
- `src/App.Application/Jobs/IJobStore.cs` — (unchanged) reference only.
- `broker/src/LINKK.Broker/Program.cs` — `app.MapAuditEndpoints()`.
- `src/App.Infrastructure/Broker/IBrokerClient.cs` + `BrokerClient.cs` — add `SignAuditAsync`.
- `src/App.Desktop/ViewModels/ShellViewModel.cs` — add `NavTab.AuditTrail`, `GoAuditTrail`, ctor param.

---

## Task 1: Domain enums + AuditLevel on JobOptions

**Files:**
- Modify: `src/App.Domain/Enums.cs`
- Modify: `src/App.Domain/Job.cs:18-40` (the `JobOptions` record)
- Test: `tests/App.Domain.Tests/AuditCanonicalTests.cs` (created in Task 2; this task's behavior is covered by a tiny default-value test added here)

**Interfaces:**
- Produces: `enum AuditLevel { ErrorsOnly, Summary, Full }`, `enum AuditEventType { JobStarted, JobCompleted, JobFailed, JobPaused, JobCancelled, ArtifactMigrated, ArtifactSkipped, ArtifactFailed, PhaseSummary }`, `enum AuditOutcome { Success, Skipped, Failure, Info }`, and `JobOptions.AuditLevel` (default `Summary`).

- [ ] **Step 1: Write the failing test**

Create `tests/App.Domain.Tests/AuditEnumsTests.cs`:

```csharp
using LINKK.Domain;

namespace LINKK.Domain.Tests;

public sealed class AuditEnumsTests
{
    [Fact]
    public void JobOptions_default_audit_level_is_Summary()
    {
        var opts = new JobOptions();
        opts.AuditLevel.Should().Be(AuditLevel.Summary);
    }

    [Fact]
    public void AuditLevel_has_three_levels()
    {
        Enum.GetValues<AuditLevel>().Should()
            .BeEquivalentTo([AuditLevel.ErrorsOnly, AuditLevel.Summary, AuditLevel.Full]);
    }
}
```

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test tests/App.Domain.Tests --filter AuditEnumsTests`
Expected: FAIL — `AuditLevel` / `JobOptions.AuditLevel` do not exist (compile error).

- [ ] **Step 3: Add the enums**

Append to `src/App.Domain/Enums.cs`:

```csharp
public enum AuditLevel
{
    ErrorsOnly,
    Summary,
    Full,
}

public enum AuditEventType
{
    JobStarted,
    JobCompleted,
    JobFailed,
    JobPaused,
    JobCancelled,
    ArtifactMigrated,
    ArtifactSkipped,
    ArtifactFailed,
    PhaseSummary,
}

public enum AuditOutcome
{
    Success,
    Skipped,
    Failure,
    Info,
}
```

- [ ] **Step 4: Add the property**

In `src/App.Domain/Job.cs`, inside `JobOptions`, add after `MaxRequestsPerSecond`:

```csharp
    public AuditLevel AuditLevel { get; init; } = AuditLevel.Summary;
```

- [ ] **Step 5: Run test to verify it passes**

Run: `dotnet test tests/App.Domain.Tests --filter AuditEnumsTests`
Expected: PASS (2 tests).

- [ ] **Step 6: Commit**

```bash
git add src/App.Domain/Enums.cs src/App.Domain/Job.cs tests/App.Domain.Tests/AuditEnumsTests.cs
git commit -m "feat(audit): domain enums + JobOptions.AuditLevel"
```

---

## Task 2: AuditEvent record + canonical hashing

**Files:**
- Create: `src/App.Domain/AuditEvent.cs`
- Create: `src/App.Domain/AuditCanonical.cs`
- Test: `tests/App.Domain.Tests/AuditCanonicalTests.cs`

**Interfaces:**
- Consumes: enums from Task 1, `ArtifactKind` (existing in `Enums.cs`).
- Produces:
  - `record AuditEvent` with: `long Seq`, `DateTimeOffset Timestamp`, `Guid? JobId`, `Guid? ArtifactId`, `AuditEventType Type`, `AuditOutcome Outcome`, `ArtifactKind? Kind`, `string? SourcePath`, `string? TargetPath`, `string Message`, `string? Exception`, `string? CountsJson`, `string Actor`, `string PrevHash`, `string Hash`.
  - `static class AuditCanonical` with:
    - `string Canonical(AuditEvent e)` — deterministic string of semantic fields (excludes `Seq`, `PrevHash`, `Hash`).
    - `string ComputeHash(string prevHash, AuditEvent e)` — `SHA256(prevHash + "\n" + Canonical(e))` as lowercase hex.
    - `const string GenesisHash` — 64 zero chars.

- [ ] **Step 1: Write the failing tests**

Create `tests/App.Domain.Tests/AuditCanonicalTests.cs`:

```csharp
using LINKK.Domain;

namespace LINKK.Domain.Tests;

public sealed class AuditCanonicalTests
{
    private static AuditEvent Sample(string message = "m") => new()
    {
        Timestamp = new DateTimeOffset(2026, 6, 20, 10, 0, 0, TimeSpan.Zero),
        JobId = Guid.Parse("11111111-1111-1111-1111-111111111111"),
        Type = AuditEventType.JobStarted,
        Outcome = AuditOutcome.Info,
        Message = message,
        Actor = "user@contoso",
    };

    [Fact]
    public void Canonical_excludes_seq_prev_and_hash()
    {
        var a = Sample();
        var b = a with { Seq = 999, PrevHash = "deadbeef", Hash = "cafe" };
        AuditCanonical.Canonical(a).Should().Be(AuditCanonical.Canonical(b));
    }

    [Fact]
    public void Canonical_changes_when_a_semantic_field_changes()
    {
        AuditCanonical.Canonical(Sample("one"))
            .Should().NotBe(AuditCanonical.Canonical(Sample("two")));
    }

    [Fact]
    public void ComputeHash_is_deterministic_and_hex64()
    {
        var e = Sample();
        var h1 = AuditCanonical.ComputeHash(AuditCanonical.GenesisHash, e);
        var h2 = AuditCanonical.ComputeHash(AuditCanonical.GenesisHash, e);
        h1.Should().Be(h2);
        h1.Should().MatchRegex("^[0-9a-f]{64}$");
    }

    [Fact]
    public void ComputeHash_depends_on_prev_hash()
    {
        var e = Sample();
        AuditCanonical.ComputeHash(AuditCanonical.GenesisHash, e)
            .Should().NotBe(AuditCanonical.ComputeHash("ff".PadRight(64, 'f'), e));
    }
}
```

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test tests/App.Domain.Tests --filter AuditCanonicalTests`
Expected: FAIL — `AuditEvent` / `AuditCanonical` do not exist.

- [ ] **Step 3: Create the record**

Create `src/App.Domain/AuditEvent.cs`:

```csharp
namespace LINKK.Domain;

public sealed record AuditEvent
{
    public long Seq { get; init; }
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
    public string? CountsJson { get; init; }
    public required string Actor { get; init; }
    public string PrevHash { get; init; } = "";
    public string Hash { get; init; } = "";
}
```

- [ ] **Step 4: Create the hashing helper**

Create `src/App.Domain/AuditCanonical.cs`:

```csharp
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace LINKK.Domain;

/// <summary>
/// Pure, deterministic canonicalization + hash-chain primitives for the audit
/// trail. Kept free of I/O so the integrity logic is unit-testable in isolation.
/// </summary>
public static class AuditCanonical
{
    public const string GenesisHash = "0000000000000000000000000000000000000000000000000000000000000000";

    /// <summary>
    /// Deterministic representation of an event's SEMANTIC fields. Excludes
    /// Seq/PrevHash/Hash (chain bookkeeping). Field order is fixed; any change
    /// here is a breaking change to existing chains.
    /// </summary>
    public static string Canonical(AuditEvent e)
    {
        var sb = new StringBuilder();
        Append(sb, e.Timestamp.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        Append(sb, e.JobId?.ToString("D"));
        Append(sb, e.ArtifactId?.ToString("D"));
        Append(sb, e.Type.ToString());
        Append(sb, e.Outcome.ToString());
        Append(sb, e.Kind?.ToString());
        Append(sb, e.SourcePath);
        Append(sb, e.TargetPath);
        Append(sb, e.Message);
        Append(sb, e.Exception);
        Append(sb, e.CountsJson);
        Append(sb, e.Actor);
        return sb.ToString();

        static void Append(StringBuilder sb, string? value) => sb.Append(value ?? " ").Append('\u001F');
    }

    public static string ComputeHash(string prevHash, AuditEvent e)
    {
        var payload = prevHash + "\n" + Canonical(e);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexStringLower(bytes);
    }
}
```

- [ ] **Step 5: Run test to verify it passes**

Run: `dotnet test tests/App.Domain.Tests --filter AuditCanonicalTests`
Expected: PASS (4 tests).

- [ ] **Step 6: Commit**

```bash
git add src/App.Domain/AuditEvent.cs src/App.Domain/AuditCanonical.cs tests/App.Domain.Tests/AuditCanonicalTests.cs
git commit -m "feat(audit): AuditEvent record + canonical hash-chain primitives"
```

---

## Task 3: Schema migration 2 (extend AuditEvents)

**Files:**
- Modify: `src/App.Infrastructure/Persistence/SqliteSchema.cs`
- Test: `tests/App.Infrastructure.Tests/SqliteAuditSchemaTests.cs`

**Interfaces:**
- Consumes: existing `SqliteSchema.EnsureLatestAsync`.
- Produces: `AuditEvents` table with added columns `Type, Outcome, Kind, SourcePath, TargetPath, CountsJson, Actor, PrevHash, Hash`; `__SchemaVersion` advances to 2. The existing `Id INTEGER PRIMARY KEY AUTOINCREMENT` is the `Seq`.

- [ ] **Step 1: Write the failing test**

Create `tests/App.Infrastructure.Tests/SqliteAuditSchemaTests.cs`:

```csharp
using Dapper;
using LINKK.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

namespace LINKK.Infrastructure.Tests;

public sealed class SqliteAuditSchemaTests
{
    [Fact]
    public async Task Migration2_adds_hashchain_columns_to_AuditEvents()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        await SqliteSchema.EnsureLatestAsync(conn, default);

        var cols = (await conn.QueryAsync<string>(
            "SELECT name FROM pragma_table_info('AuditEvents')")).ToHashSet();

        cols.Should().Contain(["Type", "Outcome", "Kind", "SourcePath",
            "TargetPath", "CountsJson", "Actor", "PrevHash", "Hash"]);

        var version = await conn.ExecuteScalarAsync<long>(
            "SELECT MAX(Version) FROM __SchemaVersion");
        version.Should().Be(2);
    }
}
```

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test tests/App.Infrastructure.Tests --filter SqliteAuditSchemaTests`
Expected: FAIL — version is 1, columns missing.

- [ ] **Step 3: Implement migration 2**

In `src/App.Infrastructure/Persistence/SqliteSchema.cs`:

1. Change `private const int CurrentVersion = 1;` to `= 2;`.
2. After the `if (current < 1) { ApplyMigration1Async... }` block, add:

```csharp
        if (current < 2)
        {
            await ApplyMigration2Async(connection, cancellationToken).ConfigureAwait(false);
        }
```

3. Add the method (alter table adds the trail columns; existing `Id` is reused as `Seq`):

```csharp
    private static async Task ApplyMigration2Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            ALTER TABLE AuditEvents ADD COLUMN Type        TEXT NOT NULL DEFAULT 'Info';
            ALTER TABLE AuditEvents ADD COLUMN Outcome     TEXT NOT NULL DEFAULT 'Info';
            ALTER TABLE AuditEvents ADD COLUMN Kind        TEXT NULL;
            ALTER TABLE AuditEvents ADD COLUMN SourcePath  TEXT NULL;
            ALTER TABLE AuditEvents ADD COLUMN TargetPath  TEXT NULL;
            ALTER TABLE AuditEvents ADD COLUMN CountsJson  TEXT NULL;
            ALTER TABLE AuditEvents ADD COLUMN Actor       TEXT NOT NULL DEFAULT '';
            ALTER TABLE AuditEvents ADD COLUMN PrevHash    TEXT NOT NULL DEFAULT '';
            ALTER TABLE AuditEvents ADD COLUMN Hash        TEXT NOT NULL DEFAULT '';
            CREATE INDEX IF NOT EXISTS IX_AuditEvents_Type ON AuditEvents(Type);
            CREATE INDEX IF NOT EXISTS IX_AuditEvents_Timestamp ON AuditEvents(Timestamp);
            """;
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
```

> Note: the existing `__SchemaVersion` writer in `EnsureLatestAsync` already
> `INSERT`s `CurrentVersion` after migrations run, so it will record 2.

- [ ] **Step 4: Run test to verify it passes**

Run: `dotnet test tests/App.Infrastructure.Tests --filter SqliteAuditSchemaTests`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/App.Infrastructure/Persistence/SqliteSchema.cs tests/App.Infrastructure.Tests/SqliteAuditSchemaTests.cs
git commit -m "feat(audit): schema migration 2 — hash-chain columns on AuditEvents"
```

---

## Task 4: IAuditTrail contract + SqliteAuditTrail append & verify

**Files:**
- Create: `src/App.Application/Audit/IAuditTrail.cs`
- Create: `src/App.Infrastructure/Persistence/SqliteAuditTrail.cs`
- Test: `tests/App.Infrastructure.Tests/SqliteAuditTrailTests.cs`

**Interfaces:**
- Consumes: `ISqliteConnectionFactory`, `AuditEvent`, `AuditCanonical`.
- Produces:
  ```csharp
  public interface IAuditTrail
  {
      Task RecordAsync(AuditEvent e, CancellationToken ct);
      Task<IReadOnlyList<AuditEvent>> QueryAsync(AuditQuery filter, CancellationToken ct);
      Task<ChainVerification> VerifyAsync(CancellationToken ct);
      Task<AuditExport> ExportAsync(AuditQuery filter, ExportFormat fmt, bool signed, CancellationToken ct);
  }
  public sealed record AuditQuery { public Guid? JobId; public AuditEventType? Type; public AuditOutcome? Outcome; public DateTimeOffset? From; public DateTimeOffset? To; public int Skip; public int Take = 100; }
  public sealed record ChainVerification(bool Intact, long? FirstBrokenSeq, long Count);
  public enum ExportFormat { Csv, Json }
  public sealed record AuditExport(ExportFormat Format, byte[] Content, string SuggestedFileName, bool Signed);
  ```
  (Query/Export implemented in Tasks 4b/4c; this task implements `RecordAsync` + `VerifyAsync` and throws `NotSupportedException` from the other two as placeholders to be replaced.)

- [ ] **Step 1: Write the failing tests**

Create `tests/App.Infrastructure.Tests/SqliteAuditTrailTests.cs`:

```csharp
using LINKK.Application.Audit;
using LINKK.Domain;
using LINKK.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace LINKK.Infrastructure.Tests;

public sealed class SqliteAuditTrailTests
{
    // One shared in-memory DB per trail: keep a connection open so :memory: persists.
    private static async Task<(SqliteAuditTrail trail, SqliteConnection keepAlive)> MakeAsync()
    {
        var keepAlive = new SqliteConnection("Data Source=file:audit?mode=memory&cache=shared");
        await keepAlive.OpenAsync();
        var factory = new InMemorySqliteConnectionFactory("file:audit?mode=memory&cache=shared");
        await using (var c = await factory.OpenAsync(default))
            await SqliteSchema.EnsureLatestAsync(c, default);
        return (new SqliteAuditTrail(factory, NullLogger<SqliteAuditTrail>.Instance), keepAlive);
    }

    private static AuditEvent Evt(string msg, AuditOutcome outcome = AuditOutcome.Info) => new()
    {
        Timestamp = DateTimeOffset.UnixEpoch,
        Type = AuditEventType.JobStarted,
        Outcome = outcome,
        Message = msg,
        Actor = "tester",
    };

    [Fact]
    public async Task Record_then_Verify_reports_intact_chain()
    {
        var (trail, keep) = await MakeAsync();
        await using var _ = keep;
        await trail.RecordAsync(Evt("a"), default);
        await trail.RecordAsync(Evt("b"), default);
        await trail.RecordAsync(Evt("c"), default);

        var v = await trail.VerifyAsync(default);
        v.Intact.Should().BeTrue();
        v.Count.Should().Be(3);
        v.FirstBrokenSeq.Should().BeNull();
    }

    [Fact]
    public async Task Verify_detects_tampering()
    {
        var (trail, keep) = await MakeAsync();
        await using var _ = keep;
        await trail.RecordAsync(Evt("a"), default);
        await trail.RecordAsync(Evt("b"), default);

        // Tamper directly via SQL (simulating an attacker editing the file).
        await using (var conn = new SqliteConnection("Data Source=file:audit?mode=memory&cache=shared"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE AuditEvents SET Message = 'EVIL' WHERE Id = 1";
            await cmd.ExecuteNonQueryAsync();
        }

        var v = await trail.VerifyAsync(default);
        v.Intact.Should().BeFalse();
        v.FirstBrokenSeq.Should().Be(1);
    }

    [Fact]
    public async Task Parallel_records_produce_linear_intact_chain()
    {
        var (trail, keep) = await MakeAsync();
        await using var _ = keep;
        await Task.WhenAll(Enumerable.Range(0, 50)
            .Select(i => trail.RecordAsync(Evt($"e{i}"), default)));

        var v = await trail.VerifyAsync(default);
        v.Intact.Should().BeTrue();
        v.Count.Should().Be(50);
    }
}
```

> This task also needs a tiny test double `InMemorySqliteConnectionFactory`.
> Add it in the same file (or a shared test helper):
>
> ```csharp
> internal sealed class InMemorySqliteConnectionFactory(string connStr) : ISqliteConnectionFactory
> {
>     public string DatabasePath => connStr;
>     public async Task<SqliteConnection> OpenAsync(CancellationToken ct)
>     {
>         var c = new SqliteConnection(connStr);
>         await c.OpenAsync(ct);
>         return c;
>     }
> }
> ```

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test tests/App.Infrastructure.Tests --filter SqliteAuditTrailTests`
Expected: FAIL — `IAuditTrail` / `SqliteAuditTrail` do not exist.

- [ ] **Step 3: Create the interface + DTOs**

Create `src/App.Application/Audit/IAuditTrail.cs`:

```csharp
using LINKK.Domain;

namespace LINKK.Application.Audit;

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

- [ ] **Step 4: Implement RecordAsync + VerifyAsync**

Create `src/App.Infrastructure/Persistence/SqliteAuditTrail.cs`:

```csharp
using Dapper;
using LINKK.Application.Audit;
using LINKK.Domain;
using Microsoft.Extensions.Logging;

namespace LINKK.Infrastructure.Persistence;

public sealed class SqliteAuditTrail : IAuditTrail
{
    private readonly ISqliteConnectionFactory _factory;
    private readonly ILogger<SqliteAuditTrail> _logger;
    private readonly SemaphoreSlim _appendLock = new(1, 1);

    public SqliteAuditTrail(ISqliteConnectionFactory factory, ILogger<SqliteAuditTrail> logger)
    {
        _factory = factory;
        _logger = logger;
    }

    public async Task RecordAsync(AuditEvent e, CancellationToken ct)
    {
        await _appendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await _factory.OpenAsync(ct).ConfigureAwait(false);
            var prevHash = await conn.ExecuteScalarAsync<string?>(
                "SELECT Hash FROM AuditEvents ORDER BY Id DESC LIMIT 1").ConfigureAwait(false)
                ?? AuditCanonical.GenesisHash;

            var hash = AuditCanonical.ComputeHash(prevHash, e);

            await conn.ExecuteAsync(
                """
                INSERT INTO AuditEvents
                    (Timestamp, JobId, ArtifactId, Level, Message, Exception,
                     Type, Outcome, Kind, SourcePath, TargetPath, CountsJson, Actor, PrevHash, Hash)
                VALUES
                    (@Timestamp, @JobId, @ArtifactId, @Level, @Message, @Exception,
                     @Type, @Outcome, @Kind, @SourcePath, @TargetPath, @CountsJson, @Actor, @PrevHash, @Hash);
                """,
                new
                {
                    Timestamp = e.Timestamp.ToUniversalTime().ToString("O"),
                    JobId = e.JobId?.ToString("D"),
                    ArtifactId = e.ArtifactId?.ToString("D"),
                    Level = e.Outcome.ToString(),
                    e.Message,
                    e.Exception,
                    Type = e.Type.ToString(),
                    Outcome = e.Outcome.ToString(),
                    Kind = e.Kind?.ToString(),
                    e.SourcePath,
                    e.TargetPath,
                    e.CountsJson,
                    e.Actor,
                    PrevHash = prevHash,
                    Hash = hash,
                }).ConfigureAwait(false);
        }
        finally
        {
            _appendLock.Release();
        }
    }

    public async Task<ChainVerification> VerifyAsync(CancellationToken ct)
    {
        await using var conn = await _factory.OpenAsync(ct).ConfigureAwait(false);
        var rows = await conn.QueryAsync<AuditRow>(
            "SELECT * FROM AuditEvents ORDER BY Id ASC").ConfigureAwait(false);

        var prev = AuditCanonical.GenesisHash;
        long count = 0;
        foreach (var row in rows)
        {
            count++;
            var e = row.ToDomain();
            if (row.PrevHash != prev || AuditCanonical.ComputeHash(prev, e) != row.Hash)
            {
                return new ChainVerification(false, row.Seq, count);
            }
            prev = row.Hash;
        }
        return new ChainVerification(true, null, count);
    }

    public Task<IReadOnlyList<AuditEvent>> QueryAsync(AuditQuery filter, CancellationToken ct)
        => throw new NotSupportedException("Implemented in Task 4b.");

    public Task<AuditExport> ExportAsync(AuditQuery filter, ExportFormat fmt, bool signed, CancellationToken ct)
        => throw new NotSupportedException("Implemented in Task 4c.");

    private sealed class AuditRow
    {
        public long Id { get; set; }
        public long Seq => Id;
        public string Timestamp { get; set; } = "";
        public string? JobId { get; set; }
        public string? ArtifactId { get; set; }
        public string Type { get; set; } = "Info";
        public string Outcome { get; set; } = "Info";
        public string? Kind { get; set; }
        public string? SourcePath { get; set; }
        public string? TargetPath { get; set; }
        public string Message { get; set; } = "";
        public string? Exception { get; set; }
        public string? CountsJson { get; set; }
        public string Actor { get; set; } = "";
        public string PrevHash { get; set; } = "";
        public string Hash { get; set; } = "";

        public AuditEvent ToDomain() => new()
        {
            Seq = Id,
            Timestamp = DateTimeOffset.Parse(Timestamp, null, System.Globalization.DateTimeStyles.RoundtripKind),
            JobId = JobId is null ? null : Guid.Parse(JobId),
            ArtifactId = ArtifactId is null ? null : Guid.Parse(ArtifactId),
            Type = Enum.Parse<AuditEventType>(Type),
            Outcome = Enum.Parse<AuditOutcome>(Outcome),
            Kind = Kind is null ? null : Enum.Parse<ArtifactKind>(Kind),
            SourcePath = SourcePath,
            TargetPath = TargetPath,
            Message = Message,
            Exception = Exception,
            CountsJson = CountsJson,
            Actor = Actor,
            PrevHash = PrevHash,
            Hash = Hash,
        };
    }
}
```

> The `AuditRow.ToDomain()` must reconstruct the SAME semantic fields
> `AuditCanonical.Canonical` reads, or verification will false-positive. Keep
> them in lockstep.

- [ ] **Step 5: Run test to verify it passes**

Run: `dotnet test tests/App.Infrastructure.Tests --filter SqliteAuditTrailTests`
Expected: PASS (3 tests).

- [ ] **Step 6: Commit**

```bash
git add src/App.Application/Audit/IAuditTrail.cs src/App.Infrastructure/Persistence/SqliteAuditTrail.cs tests/App.Infrastructure.Tests/SqliteAuditTrailTests.cs
git commit -m "feat(audit): IAuditTrail + SqliteAuditTrail append/verify (hash chain)"
```

---

## Task 4b: QueryAsync (filter + pagination)

**Files:**
- Modify: `src/App.Infrastructure/Persistence/SqliteAuditTrail.cs`
- Test: `tests/App.Infrastructure.Tests/SqliteAuditTrailTests.cs` (add cases)

**Interfaces:**
- Produces: working `QueryAsync` returning events ordered by `Seq` ascending, filtered by the non-null `AuditQuery` fields, paginated by `Skip`/`Take`.

- [ ] **Step 1: Add the failing tests**

Append to `SqliteAuditTrailTests`:

```csharp
    [Fact]
    public async Task Query_filters_by_outcome_and_paginates()
    {
        var (trail, keep) = await MakeAsync();
        await using var _ = keep;
        await trail.RecordAsync(Evt("ok1", AuditOutcome.Success), default);
        await trail.RecordAsync(Evt("fail1", AuditOutcome.Failure), default);
        await trail.RecordAsync(Evt("ok2", AuditOutcome.Success), default);

        var failures = await trail.QueryAsync(new AuditQuery { Outcome = AuditOutcome.Failure }, default);
        failures.Should().ContainSingle().Which.Message.Should().Be("fail1");

        var firstTwo = await trail.QueryAsync(new AuditQuery { Take = 2 }, default);
        firstTwo.Should().HaveCount(2);
        var page2 = await trail.QueryAsync(new AuditQuery { Skip = 2, Take = 2 }, default);
        page2.Should().ContainSingle().Which.Message.Should().Be("ok2");
    }
```

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test tests/App.Infrastructure.Tests --filter SqliteAuditTrailTests`
Expected: FAIL — `NotSupportedException` from `QueryAsync`.

- [ ] **Step 3: Implement QueryAsync**

Replace the `QueryAsync` placeholder in `SqliteAuditTrail` with:

```csharp
    public async Task<IReadOnlyList<AuditEvent>> QueryAsync(AuditQuery filter, CancellationToken ct)
    {
        await using var conn = await _factory.OpenAsync(ct).ConfigureAwait(false);
        var sql = new System.Text.StringBuilder("SELECT * FROM AuditEvents WHERE 1=1");
        var p = new DynamicParameters();
        if (filter.JobId is { } j) { sql.Append(" AND JobId = @JobId"); p.Add("JobId", j.ToString("D")); }
        if (filter.Type is { } t) { sql.Append(" AND Type = @Type"); p.Add("Type", t.ToString()); }
        if (filter.Outcome is { } o) { sql.Append(" AND Outcome = @Outcome"); p.Add("Outcome", o.ToString()); }
        if (filter.From is { } f) { sql.Append(" AND Timestamp >= @From"); p.Add("From", f.ToUniversalTime().ToString("O")); }
        if (filter.To is { } to) { sql.Append(" AND Timestamp <= @To"); p.Add("To", to.ToUniversalTime().ToString("O")); }
        sql.Append(" ORDER BY Id ASC LIMIT @Take OFFSET @Skip");
        p.Add("Take", filter.Take);
        p.Add("Skip", filter.Skip);

        var rows = await conn.QueryAsync<AuditRow>(sql.ToString(), p).ConfigureAwait(false);
        return rows.Select(r => r.ToDomain()).ToList();
    }
```

- [ ] **Step 4: Run test to verify it passes**

Run: `dotnet test tests/App.Infrastructure.Tests --filter SqliteAuditTrailTests`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/App.Infrastructure/Persistence/SqliteAuditTrail.cs tests/App.Infrastructure.Tests/SqliteAuditTrailTests.cs
git commit -m "feat(audit): SqliteAuditTrail query filtering + pagination"
```

---

## Task 4c: ExportAsync (CSV + unsigned JSON envelope)

**Files:**
- Modify: `src/App.Infrastructure/Persistence/SqliteAuditTrail.cs`
- Test: `tests/App.Infrastructure.Tests/SqliteAuditTrailTests.cs` (add cases)

**Interfaces:**
- Consumes: `QueryAsync`, `IAuditSigner` (Task 8) — but for this task pass `signed: false` only; signing is wired in Task 8 by injecting `IAuditSigner?`. Here the constructor gains an optional `IAuditSigner? signer = null` parameter, used only when `signed == true` (Task 8 adds the test).
- Produces: `ExportAsync` returns CSV bytes (`ExportFormat.Csv`) or a JSON envelope `{ events, exportedAt, count, firstHash, lastHash, signature?, certThumbprint?, algorithm? }`.

- [ ] **Step 1: Add the failing tests**

Append to `SqliteAuditTrailTests`:

```csharp
    [Fact]
    public async Task Export_csv_has_header_and_rows()
    {
        var (trail, keep) = await MakeAsync();
        await using var _ = keep;
        await trail.RecordAsync(Evt("hello"), default);

        var export = await trail.ExportAsync(new AuditQuery(), ExportFormat.Csv, signed: false, default);
        var text = System.Text.Encoding.UTF8.GetString(export.Content);
        text.Should().StartWith("Seq,Timestamp,Type,Outcome");
        text.Should().Contain("hello");
        export.Signed.Should().BeFalse();
        export.SuggestedFileName.Should().EndWith(".csv");
    }

    [Fact]
    public async Task Export_json_envelope_carries_chain_bounds()
    {
        var (trail, keep) = await MakeAsync();
        await using var _ = keep;
        await trail.RecordAsync(Evt("a"), default);
        await trail.RecordAsync(Evt("b"), default);

        var export = await trail.ExportAsync(new AuditQuery(), ExportFormat.Json, signed: false, default);
        using var doc = System.Text.Json.JsonDocument.Parse(export.Content);
        doc.RootElement.GetProperty("count").GetInt32().Should().Be(2);
        doc.RootElement.GetProperty("events").GetArrayLength().Should().Be(2);
        doc.RootElement.TryGetProperty("firstHash", out _).Should().BeTrue();
        doc.RootElement.TryGetProperty("lastHash", out _).Should().BeTrue();
    }
```

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test tests/App.Infrastructure.Tests --filter SqliteAuditTrailTests`
Expected: FAIL — `NotSupportedException` from `ExportAsync`.

- [ ] **Step 3: Implement ExportAsync**

Add `using System.Text;`, `using System.Text.Json;`, `using LINKK.Application.Audit;` as needed. Add an optional signer field to the class:

```csharp
    private readonly IAuditSigner? _signer;
```
and extend the constructor signature to `(ISqliteConnectionFactory factory, ILogger<SqliteAuditTrail> logger, IAuditSigner? signer = null)` assigning `_signer = signer;`.

Replace the `ExportAsync` placeholder:

```csharp
    public async Task<AuditExport> ExportAsync(AuditQuery filter, ExportFormat fmt, bool signed, CancellationToken ct)
    {
        // Export the full matching set, not a single page.
        var all = await QueryAsync(filter with { Skip = 0, Take = int.MaxValue }, ct).ConfigureAwait(false);
        var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss");

        if (fmt == ExportFormat.Csv)
        {
            var sb = new StringBuilder();
            sb.AppendLine("Seq,Timestamp,Type,Outcome,JobId,Kind,SourcePath,TargetPath,Message,Hash");
            foreach (var e in all)
            {
                sb.Append(e.Seq).Append(',')
                  .Append(Csv(e.Timestamp.ToString("O"))).Append(',')
                  .Append(Csv(e.Type.ToString())).Append(',')
                  .Append(Csv(e.Outcome.ToString())).Append(',')
                  .Append(Csv(e.JobId?.ToString("D"))).Append(',')
                  .Append(Csv(e.Kind?.ToString())).Append(',')
                  .Append(Csv(e.SourcePath)).Append(',')
                  .Append(Csv(e.TargetPath)).Append(',')
                  .Append(Csv(e.Message)).Append(',')
                  .Append(Csv(e.Hash)).Append('\n');
            }
            return new AuditExport(ExportFormat.Csv, Encoding.UTF8.GetBytes(sb.ToString()),
                $"linkk-audit-{stamp}.csv", Signed: false);
        }

        var firstHash = all.Count > 0 ? all[0].Hash : AuditCanonical.GenesisHash;
        var lastHash = all.Count > 0 ? all[^1].Hash : AuditCanonical.GenesisHash;
        string? signature = null, thumb = null, algo = null;
        var didSign = false;
        if (signed && _signer is not null)
        {
            var digest = AuditCanonical.ComputeHash(firstHash + lastHash, all.Count > 0 ? all[^1] : SignSeed());
            var sig = await _signer.SignAsync(digest, ct).ConfigureAwait(false);
            if (sig is not null) { signature = sig.Signature; thumb = sig.CertThumbprint; algo = sig.Algorithm; didSign = true; }
        }

        var envelope = new
        {
            events = all,
            exportedAt = DateTimeOffset.UtcNow,
            count = all.Count,
            firstHash,
            lastHash,
            signature,
            certThumbprint = thumb,
            algorithm = algo,
        };
        var json = JsonSerializer.SerializeToUtf8Bytes(envelope, new JsonSerializerOptions { WriteIndented = true });
        return new AuditExport(ExportFormat.Json, json, $"linkk-audit-{stamp}.json", Signed: didSign);

        static string Csv(string? v)
        {
            v ??= "";
            return v.Contains(',') || v.Contains('"') || v.Contains('\n')
                ? "\"" + v.Replace("\"", "\"\"") + "\""
                : v;
        }

        static AuditEvent SignSeed() => new()
        {
            Timestamp = DateTimeOffset.UnixEpoch, Type = AuditEventType.JobStarted,
            Outcome = AuditOutcome.Info, Message = "empty", Actor = "system",
        };
    }
```

> `IAuditSigner` and its `SignAsync` return type are defined in Task 8. To keep
> this task compiling, define the `IAuditSigner` contract now as part of Task 8's
> file — implement Tasks in order 4c → 8, OR move the `IAuditSigner` interface
> definition to the TOP of Task 4c. **Decision: define `IAuditSigner` here** (see
> Step 4) so 4c compiles standalone; Task 8 only adds the broker-backed impl.

- [ ] **Step 4: Define IAuditSigner**

Create `src/App.Application/Audit/IAuditSigner.cs`:

```csharp
namespace LINKK.Application.Audit;

public interface IAuditSigner
{
    /// <summary>Signs the hex digest; returns null if signing is unavailable (e.g. broker offline).</summary>
    Task<AuditSignature?> SignAsync(string digestHex, CancellationToken ct);
}

public sealed record AuditSignature(string Signature, string CertThumbprint, string Algorithm);
```

- [ ] **Step 5: Run test to verify it passes**

Run: `dotnet test tests/App.Infrastructure.Tests --filter SqliteAuditTrailTests`
Expected: PASS.

- [ ] **Step 6: Commit**

```bash
git add src/App.Application/Audit/IAuditSigner.cs src/App.Infrastructure/Persistence/SqliteAuditTrail.cs tests/App.Infrastructure.Tests/SqliteAuditTrailTests.cs
git commit -m "feat(audit): CSV + JSON envelope export (unsigned path)"
```

---

## Task 5: Register IAuditTrail in DI

**Files:**
- Modify: `src/App.Infrastructure/InfrastructureServiceCollectionExtensions.cs`
- Test: `tests/App.Infrastructure.Tests/AuditRegistrationTests.cs`

**Interfaces:**
- Produces: `IAuditTrail` resolvable as a singleton from the infrastructure service collection.

- [ ] **Step 1: Write the failing test**

Create `tests/App.Infrastructure.Tests/AuditRegistrationTests.cs`:

```csharp
using LINKK.Application.Audit;
using LINKK.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LINKK.Infrastructure.Tests;

public sealed class AuditRegistrationTests
{
    [Fact]
    public void AddLinkkInfrastructure_registers_IAuditTrail()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLinkkInfrastructure();
        using var sp = services.BuildServiceProvider();

        sp.GetService<IAuditTrail>().Should().NotBeNull();
    }
}
```

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test tests/App.Infrastructure.Tests --filter AuditRegistrationTests`
Expected: FAIL — `IAuditTrail` not registered (null).

- [ ] **Step 3: Register the service**

In `AddLinkkInfrastructure`, after the `IJobStore` registration, add:

```csharp
        services.AddSingleton<LINKK.Application.Audit.IAuditTrail, SqliteAuditTrail>();
```

(Add `using LINKK.Application.Audit;` if you prefer the short form.)

- [ ] **Step 4: Run test to verify it passes**

Run: `dotnet test tests/App.Infrastructure.Tests --filter AuditRegistrationTests`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/App.Infrastructure/InfrastructureServiceCollectionExtensions.cs tests/App.Infrastructure.Tests/AuditRegistrationTests.cs
git commit -m "feat(audit): register IAuditTrail in infrastructure DI"
```

---

## Task 6: Orchestrator emission (level-gated)

**Files:**
- Modify: `src/App.Application/Jobs/JobOrchestrator.cs`
- Test: `tests/App.Application.Tests/JobOrchestratorAuditTests.cs`

**Interfaces:**
- Consumes: `IAuditTrail`, `IDagPlanner`, `IWorkerRegistry`, `IThrottlingGovernor`, `IJobStore` (existing ctor deps).
- Produces: `JobOrchestrator` ctor gains a trailing `IAuditTrail auditTrail` parameter; emits `JobStarted`/`JobCompleted` always, `ArtifactFailed` always, `PhaseSummary` for `Summary`+`Full`, `ArtifactMigrated`/`ArtifactSkipped` for `Full` only.

- [ ] **Step 1: Write the failing test**

Create `tests/App.Application.Tests/JobOrchestratorAuditTests.cs`. Use NSubstitute for all deps; capture recorded events.

```csharp
using LINKK.Application.Audit;
using LINKK.Application.Jobs;
using LINKK.Application.Planning;
using LINKK.Application.Throttling;
using LINKK.Application.Workers;
using LINKK.Domain;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace LINKK.Application.Tests;

public sealed class JobOrchestratorAuditTests
{
    private static Job MakeJob(AuditLevel level) => new()
    {
        Id = Guid.NewGuid(),
        Name = "j",
        Source = TestConn(), Target = TestConn(),
        Options = new JobOptions { AuditLevel = level, MaxParallelism = 1 },
    };

    private static TenantConnection TestConn() => new()
    {
        TenantId = Guid.NewGuid(),
        SiteUrl = "https://x.sharepoint.com/sites/s",
        DisplayName = "s",
    };

    private static (JobOrchestrator orch, List<AuditEvent> recorded) Build(IReadOnlyList<Artifact> artifacts)
    {
        var store = Substitute.For<IJobStore>();
        store.GetArtifactsAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(artifacts);

        var planner = Substitute.For<IDagPlanner>();
        planner.ComputeExecutionLevels(Arg.Any<IReadOnlyList<Artifact>>())
            .Returns([artifacts]); // single level

        var workers = Substitute.For<IWorkerRegistry>();
        var worker = Substitute.For<IArtifactWorker>();
        worker.ExecuteAsync(Arg.Any<ArtifactWorkItem>())
            .Returns(ci => new WorkerResult(ArtifactState.Completed, null, null));
        workers.TryGetWorker(Arg.Any<ArtifactKind>(), out Arg.Any<IArtifactWorker?>())
            .Returns(ci => { ci[1] = worker; return true; });

        var throttle = Substitute.For<IThrottlingGovernor>();

        var trail = Substitute.For<IAuditTrail>();
        var recorded = new List<AuditEvent>();
        trail.RecordAsync(Arg.Do<AuditEvent>(recorded.Add), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        var orch = new JobOrchestrator(store, planner, workers, throttle,
            NullLogger<JobOrchestrator>.Instance, trail);
        return (orch, recorded);
    }

    [Fact]
    public async Task Full_level_records_per_artifact_success()
    {
        var art = new Artifact
        {
            Id = Guid.NewGuid(), JobId = Guid.NewGuid(), Kind = ArtifactKind.File,
            SourceId = "1", SourcePath = "/a", TargetPath = "/b",
            IdempotencyKey = new IdempotencyKey("k"),
        };
        var (orch, recorded) = Build([art]);
        await orch.StartJobAsync(MakeJob(AuditLevel.Full), default);

        recorded.Select(e => e.Type).Should().Contain(AuditEventType.ArtifactMigrated);
        recorded.Select(e => e.Type).Should().Contain(AuditEventType.JobStarted);
        recorded.Select(e => e.Type).Should().Contain(AuditEventType.JobCompleted);
    }

    [Fact]
    public async Task ErrorsOnly_level_does_not_record_successful_artifacts()
    {
        var art = new Artifact
        {
            Id = Guid.NewGuid(), JobId = Guid.NewGuid(), Kind = ArtifactKind.File,
            SourceId = "1", SourcePath = "/a", TargetPath = "/b",
            IdempotencyKey = new IdempotencyKey("k"),
        };
        var (orch, recorded) = Build([art]);
        await orch.StartJobAsync(MakeJob(AuditLevel.ErrorsOnly), default);

        recorded.Select(e => e.Type).Should().NotContain(AuditEventType.ArtifactMigrated);
        recorded.Select(e => e.Type).Should().NotContain(AuditEventType.PhaseSummary);
    }
}
```

> Verify the exact names of `IArtifactWorker`, `WorkerResult`, `ArtifactWorkItem`,
> `IDagPlanner.ComputeExecutionLevels`, and `IWorkerRegistry.TryGetWorker` against
> `src/App.Application/Workers/` and `Planning/` before running — adjust the
> substitute setup to match the real signatures (the orchestrator source in
> `JobOrchestrator.cs` shows them in use).

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test tests/App.Application.Tests --filter JobOrchestratorAuditTests`
Expected: FAIL — `JobOrchestrator` ctor has no `IAuditTrail` parameter.

- [ ] **Step 3: Inject + emit**

In `JobOrchestrator.cs`:

1. Add `using LINKK.Application.Audit;`.
2. Add field `private readonly IAuditTrail _audit;` and a trailing ctor parameter `IAuditTrail auditTrail`, assigning `_audit = auditTrail;`.
3. Add a helper:

```csharp
    private async Task AuditAsync(Job job, AuditEventType type, AuditOutcome outcome,
        string message, Artifact? artifact = null, string? exception = null,
        string? countsJson = null, CancellationToken ct = default)
    {
        try
        {
            await _audit.RecordAsync(new AuditEvent
            {
                Timestamp = DateTimeOffset.UtcNow,
                JobId = job.Id,
                ArtifactId = artifact?.Id,
                Type = type,
                Outcome = outcome,
                Kind = artifact?.Kind,
                SourcePath = artifact?.SourcePath,
                TargetPath = artifact?.TargetPath,
                Message = message,
                Exception = exception,
                CountsJson = countsJson,
                Actor = job.Source.DisplayName,
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Audit must never break a migration; record the gap and continue.
            _logger.LogWarning(ex, "Audit record failed for job {JobId} ({Type})", job.Id, type);
        }
    }

    private static bool ShouldAuditArtifactSuccess(AuditLevel level) => level == AuditLevel.Full;
    private static bool ShouldAuditSummary(AuditLevel level) => level is AuditLevel.Summary or AuditLevel.Full;
```

4. In `StartJobAsync`, after the job is saved as `Running`:

```csharp
        await AuditAsync(job, AuditEventType.JobStarted, AuditOutcome.Info,
            $"Job '{job.Name}' started ({job.Topology}).", ct: cancellationToken).ConfigureAwait(false);
```

5. Track per-kind counters. Before the `foreach (var level in levels)` add:

```csharp
        var counts = new Dictionary<ArtifactKind, (int migrated, int skipped, int failed)>();
```

   Pass `counts` into `ExecuteArtifactAsync` (add a parameter) and update it there
   under a `lock (counts)` since execution is parallel.

6. In `ExecuteArtifactAsync`, after `SaveArtifactAsync(updated, ...)`, emit by outcome:

```csharp
        var level = job.Options.AuditLevel;
        lock (counts)
        {
            var c = counts.GetValueOrDefault(artifact.Kind);
            counts[artifact.Kind] = result.FinalState switch
            {
                ArtifactState.Completed => (c.migrated + 1, c.skipped, c.failed),
                ArtifactState.Skipped => (c.migrated, c.skipped + 1, c.failed),
                ArtifactState.Failed => (c.migrated, c.skipped, c.failed + 1),
                _ => c,
            };
        }

        switch (result.FinalState)
        {
            case ArtifactState.Failed:
                await AuditAsync(job, AuditEventType.ArtifactFailed, AuditOutcome.Failure,
                    $"{artifact.Kind} '{artifact.SourcePath}' failed.", artifact, result.Error,
                    ct: cancellationToken).ConfigureAwait(false);
                break;
            case ArtifactState.Completed when ShouldAuditArtifactSuccess(level):
                await AuditAsync(job, AuditEventType.ArtifactMigrated, AuditOutcome.Success,
                    $"{artifact.Kind} '{artifact.SourcePath}' migrated.", artifact,
                    ct: cancellationToken).ConfigureAwait(false);
                break;
            case ArtifactState.Skipped when ShouldAuditArtifactSuccess(level):
                await AuditAsync(job, AuditEventType.ArtifactSkipped, AuditOutcome.Skipped,
                    $"{artifact.Kind} '{artifact.SourcePath}' skipped.", artifact,
                    ct: cancellationToken).ConfigureAwait(false);
                break;
        }
```

   Also emit `ArtifactSkipped` (Failure→no) in the early `No worker registered`
   branch when `ShouldAuditArtifactSuccess(level)`.

7. Before saving the job as `Completed`, emit summaries + completion:

```csharp
        if (ShouldAuditSummary(job.Options.AuditLevel))
        {
            foreach (var (kind, c) in counts)
            {
                var countsJson = System.Text.Json.JsonSerializer.Serialize(
                    new { migrated = c.migrated, skipped = c.skipped, failed = c.failed });
                await AuditAsync(job, AuditEventType.PhaseSummary, AuditOutcome.Info,
                    $"{kind}: {c.migrated} migrated, {c.skipped} skipped, {c.failed} failed.",
                    countsJson: countsJson, ct: cancellationToken).ConfigureAwait(false);
            }
        }
        await AuditAsync(job, AuditEventType.JobCompleted, AuditOutcome.Info,
            $"Job '{job.Name}' completed.", ct: cancellationToken).ConfigureAwait(false);
```

- [ ] **Step 4: Run test to verify it passes**

Run: `dotnet test tests/App.Application.Tests --filter JobOrchestratorAuditTests`
Expected: PASS (2 tests).

- [ ] **Step 5: Build the whole solution (catch ctor break sites)**

Run: `dotnet build LINKK.sln`
Expected: Build succeeded — if any caller constructs `JobOrchestrator` directly (DI does so by reflection, so usually fine), fix it. `JobOrchestrator` is registered via DI; confirm `IAuditTrail` is registered (Task 5) so the container can satisfy it.

- [ ] **Step 6: Commit**

```bash
git add src/App.Application/Jobs/JobOrchestrator.cs tests/App.Application.Tests/JobOrchestratorAuditTests.cs
git commit -m "feat(audit): orchestrator emits level-gated audit events"
```

---

## Task 7: Broker /audit/sign endpoint

**Files:**
- Create: `broker/src/LINKK.Broker/Contracts/AuditContracts.cs`
- Create: `broker/src/LINKK.Broker/Endpoints/AuditEndpoints.cs`
- Modify: `broker/src/LINKK.Broker/Program.cs`
- Test: `broker/tests/LINKK.Broker.Tests/AuditEndpointTests.cs`

**Interfaces:**
- Consumes: `IApiKeyAuthenticator`, `ICertificateProvider` (existing).
- Produces: `POST /audit/sign` accepting `{ digest: string }` with `X-Api-Key`, returning `{ signature, certThumbprint, algorithm }` where signature is RS256 over the UTF-8 digest string, base64.

- [ ] **Step 1: Write the failing test**

Inspect `broker/tests/LINKK.Broker.Tests/BrokerAppFactory.cs` and `TokenEndpointTests.cs` for the established WebApplicationFactory + fake-auth pattern, then create `AuditEndpointTests.cs` mirroring it:

```csharp
using System.Net;
using System.Net.Http.Json;

namespace LINKK.Broker.Tests;

public sealed class AuditEndpointTests : IClassFixture<BrokerAppFactory>
{
    private readonly BrokerAppFactory _factory;
    public AuditEndpointTests(BrokerAppFactory factory) => _factory = factory;

    [Fact]
    public async Task Sign_returns_signature_for_valid_key()
    {
        var client = _factory.CreateClient();
        var req = new HttpRequestMessage(HttpMethod.Post, "/audit/sign")
        {
            Content = JsonContent.Create(new { digest = "abc123" }),
        };
        req.Headers.Add("X-Api-Key", BrokerAppFactory.ValidApiKey);

        var resp = await client.SendAsync(req);
        resp.StatusCode.Should().Be(HttpStatusCode.OK);

        var body = await resp.Content.ReadFromJsonAsync<SignResponseDto>();
        body!.Signature.Should().NotBeNullOrEmpty();
        body.Algorithm.Should().Be("RS256");
    }

    [Fact]
    public async Task Sign_rejects_missing_key()
    {
        var client = _factory.CreateClient();
        var resp = await client.PostAsJsonAsync("/audit/sign", new { digest = "abc" });
        resp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    private sealed record SignResponseDto(string Signature, string CertThumbprint, string Algorithm);
}
```

> If `BrokerAppFactory` doesn't already expose a `ValidApiKey` + a fake
> `ICertificateProvider` returning a self-signed test cert, extend it the same
> way the token tests obtain a working authenticator + cert. Use
> `X509Certificate2` from `RSA.Create(2048)` + `CertificateRequest` for the test
> cert in the factory.

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test broker/tests/LINKK.Broker.Tests --filter AuditEndpointTests`
Expected: FAIL — endpoint 404.

- [ ] **Step 3: Create the contracts**

Create `broker/src/LINKK.Broker/Contracts/AuditContracts.cs`:

```csharp
namespace LINKK.Broker.Contracts;

public sealed record SignRequest(string Digest);

public sealed record SignResponse(string Signature, string CertThumbprint, string Algorithm);
```

- [ ] **Step 4: Create the endpoint**

Create `broker/src/LINKK.Broker/Endpoints/AuditEndpoints.cs`:

```csharp
using System.Security.Cryptography;
using System.Text;
using LINKK.Broker.Auth;
using LINKK.Broker.Contracts;
using LINKK.Broker.Tokens;

namespace LINKK.Broker.Endpoints;

public static class AuditEndpoints
{
    public static void MapAuditEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/audit/sign", async (
            SignRequest req,
            HttpRequest http,
            IApiKeyAuthenticator authn,
            ICertificateProvider certs,
            CancellationToken ct) =>
        {
            var apiKey = http.Headers["X-Api-Key"].ToString();
            var licensee = await authn.AuthenticateAsync(apiKey, ct);
            if (licensee is null) return Results.Unauthorized();

            if (string.IsNullOrWhiteSpace(req.Digest))
                return Results.Json(new { error = "invalid_digest" }, statusCode: 400);

            var cert = certs.Get();
            using var rsa = cert.GetRSAPrivateKey()
                ?? throw new InvalidOperationException("Signing certificate has no RSA private key.");
            var sig = rsa.SignData(Encoding.UTF8.GetBytes(req.Digest),
                HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

            return Results.Ok(new SignResponse(
                Convert.ToBase64String(sig), cert.Thumbprint, "RS256"));
        });
    }
}
```

- [ ] **Step 5: Register it**

In `broker/src/LINKK.Broker/Program.cs`, after `app.MapTenantEndpoints();` add:

```csharp
app.MapAuditEndpoints();
```

- [ ] **Step 6: Run test to verify it passes**

Run: `dotnet test broker/tests/LINKK.Broker.Tests --filter AuditEndpointTests`
Expected: PASS (2 tests).

- [ ] **Step 7: Commit**

```bash
git add broker/src/LINKK.Broker/Contracts/AuditContracts.cs broker/src/LINKK.Broker/Endpoints/AuditEndpoints.cs broker/src/LINKK.Broker/Program.cs broker/tests/LINKK.Broker.Tests/AuditEndpointTests.cs
git commit -m "feat(broker): /audit/sign endpoint (RS256 over digest)"
```

---

## Task 8: Desktop signing client + wire signed export

**Files:**
- Modify: `src/App.Infrastructure/Broker/IBrokerClient.cs`
- Modify: `src/App.Infrastructure/Broker/BrokerClient.cs`
- Create: `src/App.Infrastructure/Audit/BrokerAuditSigner.cs`
- Modify: `src/App.Infrastructure/InfrastructureServiceCollectionExtensions.cs`
- Test: `tests/App.Infrastructure.Tests/BrokerAuditSignerTests.cs`

**Interfaces:**
- Consumes: `IBrokerClient`, `IAuditSigner`/`AuditSignature` (Task 4c).
- Produces:
  - `IBrokerClient.SignAuditAsync(string apiKey, string digest, CancellationToken ct)` → `BrokerSignResponse(string Signature, string CertThumbprint, string Algorithm)`.
  - `BrokerAuditSigner : IAuditSigner` that resolves the stored API key + broker client, returns `null` on any broker error (offline degradation).

- [ ] **Step 1: Write the failing test**

Create `tests/App.Infrastructure.Tests/BrokerAuditSignerTests.cs`:

```csharp
using System.Net;
using System.Text;
using LINKK.Application.Audit;
using LINKK.Infrastructure.Broker;

namespace LINKK.Infrastructure.Tests;

public sealed class BrokerAuditSignerTests
{
    private sealed class StubHandler(HttpResponseMessage resp) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
            => Task.FromResult(resp);
    }

    [Fact]
    public async Task Sign_returns_null_when_broker_errors()
    {
        var handler = new StubHandler(new HttpResponseMessage(HttpStatusCode.BadGateway));
        var client = new BrokerClient(new HttpClient(handler),
            new BrokerOptions { BaseUrl = new Uri("https://broker.test/") });
        var signer = new BrokerAuditSigner(client, new FixedKeyProvider("k"));

        var sig = await signer.SignAsync("digest", default);
        sig.Should().BeNull();
    }

    [Fact]
    public async Task Sign_parses_broker_signature()
    {
        var json = """{"signature":"AAAB","certThumbprint":"TH","algorithm":"RS256"}""";
        var handler = new StubHandler(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        });
        var client = new BrokerClient(new HttpClient(handler),
            new BrokerOptions { BaseUrl = new Uri("https://broker.test/") });
        var signer = new BrokerAuditSigner(client, new FixedKeyProvider("k"));

        var sig = await signer.SignAsync("digest", default);
        sig.Should().NotBeNull();
        sig!.Signature.Should().Be("AAAB");
        sig.Algorithm.Should().Be("RS256");
    }

    private sealed class FixedKeyProvider(string key) : IApiKeyProvider
    {
        public Task<string?> GetApiKeyAsync(CancellationToken ct) => Task.FromResult<string?>(key);
    }
}
```

> `IApiKeyProvider` is the abstraction the signer uses to fetch the stored API
> key. If an equivalent already exists in `App.Infrastructure/Broker` (the
> consent/token flow stores an API key — check `ISecretStore` and how the
> existing `BrokerSharePointTokenProvider` reads the key), reuse THAT instead of
> introducing `IApiKeyProvider`, and adjust the test's provider double to match.

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test tests/App.Infrastructure.Tests --filter BrokerAuditSignerTests`
Expected: FAIL — `SignAuditAsync` / `BrokerAuditSigner` missing.

- [ ] **Step 3: Extend the broker client**

In `IBrokerClient.cs` add:

```csharp
    Task<BrokerSignResponse> SignAuditAsync(string apiKey, string digest, CancellationToken ct);
```

Add the DTO near the other broker DTOs (e.g. in the file that defines `BrokerTokenResponse`):

```csharp
public sealed record BrokerSignResponse(string Signature, string CertThumbprint, string Algorithm);
```

In `BrokerClient.cs` implement it, mirroring `GetTokenAsync`:

```csharp
    public async Task<BrokerSignResponse> SignAuditAsync(string apiKey, string digest, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(_options.BaseUrl, "audit/sign"))
        {
            Content = JsonContent.Create(new { digest }),
        };
        req.Headers.Add("X-Api-Key", apiKey);

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        ThrowOnError(resp);

        return await resp.Content.ReadFromJsonAsync<BrokerSignResponse>(ct).ConfigureAwait(false)
            ?? throw new BrokerException("Empty sign response.");
    }
```

- [ ] **Step 4: Create the signer**

Create `src/App.Infrastructure/Audit/BrokerAuditSigner.cs`:

```csharp
using LINKK.Application.Audit;
using LINKK.Infrastructure.Broker;

namespace LINKK.Infrastructure.Audit;

public sealed class BrokerAuditSigner : IAuditSigner
{
    private readonly IBrokerClient _broker;
    private readonly IApiKeyProvider _keys;

    public BrokerAuditSigner(IBrokerClient broker, IApiKeyProvider keys)
    {
        _broker = broker;
        _keys = keys;
    }

    public async Task<AuditSignature?> SignAsync(string digestHex, CancellationToken ct)
    {
        try
        {
            var key = await _keys.GetApiKeyAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrEmpty(key)) return null;
            var r = await _broker.SignAuditAsync(key, digestHex, ct).ConfigureAwait(false);
            return new AuditSignature(r.Signature, r.CertThumbprint, r.Algorithm);
        }
        catch
        {
            // Offline / broker error → unsigned export with a warning upstream.
            return null;
        }
    }
}
```

If `IApiKeyProvider` does not already exist, create it in `App.Infrastructure/Broker/IApiKeyProvider.cs`:

```csharp
namespace LINKK.Infrastructure.Broker;

public interface IApiKeyProvider
{
    Task<string?> GetApiKeyAsync(CancellationToken ct);
}
```

and provide an implementation backed by the existing `ISecretStore` (read the
same key the token flow stores).

- [ ] **Step 5: Register the signer**

In `AddLinkkBroker` (so it's available wherever the broker is wired), add:

```csharp
        services.AddSingleton<LINKK.Application.Audit.IAuditSigner, LINKK.Infrastructure.Audit.BrokerAuditSigner>();
```

And update the `IAuditTrail` registration in `AddLinkkInfrastructure` to inject the optional signer (DI supplies it when the broker module is added):

```csharp
        services.AddSingleton<LINKK.Application.Audit.IAuditTrail>(sp =>
            new SqliteAuditTrail(
                sp.GetRequiredService<ISqliteConnectionFactory>(),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<SqliteAuditTrail>>(),
                sp.GetService<LINKK.Application.Audit.IAuditSigner>()));
```

- [ ] **Step 6: Run test to verify it passes**

Run: `dotnet test tests/App.Infrastructure.Tests --filter BrokerAuditSignerTests`
Expected: PASS (2 tests).

- [ ] **Step 7: Commit**

```bash
git add src/App.Infrastructure/Broker/IBrokerClient.cs src/App.Infrastructure/Broker/BrokerClient.cs src/App.Infrastructure/Audit/BrokerAuditSigner.cs src/App.Infrastructure/InfrastructureServiceCollectionExtensions.cs tests/App.Infrastructure.Tests/BrokerAuditSignerTests.cs
git commit -m "feat(audit): broker-backed signer + signed JSON export wiring"
```

---

## Task 9: AuditTrailView UI + navigation

**Files:**
- Create: `src/App.Desktop/ViewModels/AuditTrailViewModel.cs`
- Create: `src/App.Desktop/Views/AuditTrailView.axaml` + `AuditTrailView.axaml.cs`
- Modify: `src/App.Desktop/ViewModels/ShellViewModel.cs`
- Modify: `src/App.Desktop/AppHost.cs` (DI registration of the new VM, if VMs are registered there)
- Test: `tests/App.Application.Tests` is not for VMs; VM logic is covered by a focused test in a desktop-testable form OR by manual run. See Step 6.

**Interfaces:**
- Consumes: `IAuditTrail`.
- Produces: `AuditTrailViewModel` with `ObservableCollection<AuditEventRow> Events`, `LoadAsync()`, `VerifyAsync()`, `ExportCsvCommand`, `ExportJsonCommand`, `ExportSignedCommand`, and a `ChainStatus` string; `NavTab.AuditTrail` + `GoAuditTrail()` in the shell.

- [ ] **Step 1: Create the ViewModel**

Create `src/App.Desktop/ViewModels/AuditTrailViewModel.cs` (CommunityToolkit.Mvvm, matching the `[ObservableProperty]`/`[RelayCommand]` style used by other VMs — check `JobHistoryViewModel.cs` for the exact conventions):

```csharp
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LINKK.Application.Audit;

namespace LINKK.Desktop.ViewModels;

public sealed partial class AuditTrailViewModel : ViewModelBase
{
    private readonly IAuditTrail _audit;

    public AuditTrailViewModel(IAuditTrail audit) => _audit = audit;

    public ObservableCollection<AuditEventRow> Events { get; } = [];

    [ObservableProperty] private string _chainStatus = "—";
    [ObservableProperty] private bool _chainIntact;

    public async Task LoadAsync()
    {
        Events.Clear();
        var rows = await _audit.QueryAsync(new AuditQuery { Take = 500 }, default).ConfigureAwait(true);
        foreach (var e in rows)
            Events.Add(new AuditEventRow(e.Seq, e.Timestamp, e.Type.ToString(),
                e.Outcome.ToString(), e.Message));
        await VerifyAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task VerifyAsync()
    {
        var v = await _audit.VerifyAsync(default).ConfigureAwait(true);
        ChainIntact = v.Intact;
        ChainStatus = v.Intact
            ? $"Chaîne intègre ({v.Count} événements)"
            : $"Altération détectée au #{v.FirstBrokenSeq}";
    }

    [RelayCommand]
    private Task ExportCsvAsync() => ExportAsync(ExportFormat.Csv, signed: false);

    [RelayCommand]
    private Task ExportJsonAsync() => ExportAsync(ExportFormat.Json, signed: false);

    [RelayCommand]
    private Task ExportSignedAsync() => ExportAsync(ExportFormat.Json, signed: true);

    private async Task ExportAsync(ExportFormat fmt, bool signed)
    {
        var export = await _audit.ExportAsync(new AuditQuery { Take = int.MaxValue }, fmt, signed, default)
            .ConfigureAwait(true);
        // File-save dialog wiring mirrors the existing export flow in the app
        // (search for SaveFilePickerAsync / IStorageProvider usage in other VMs/views).
        // Persist export.Content to export.SuggestedFileName.
        if (signed && !export.Signed)
            ToastBus.Show("Broker injoignable — export non signé.", ToastType.Warning);
    }
}

public sealed record AuditEventRow(long Seq, DateTimeOffset Timestamp, string Type, string Outcome, string Message);
```

> The file-save mechanism: find how the app already saves files (e.g. a CSV
> export or log download) and reuse that exact pattern — do not invent a new
> dialog approach. Likely via Avalonia `IStorageProvider.SaveFilePickerAsync`
> from the view, surfaced to the VM through an interface or an event.

- [ ] **Step 2: Create the View**

Create `src/App.Desktop/Views/AuditTrailView.axaml` following the card/pill/row
styling in `AuditView.axaml` (reuse classes `page-title`, `page-sub`, `card`,
`row`, `pill`, `eyebrow`). Bind a `DataGrid` or `ItemsControl` to `Events`, a
header band showing `ChainStatus` with a danger/success pill bound to
`ChainIntact`, and three buttons bound to `ExportCsvCommand`,
`ExportJsonCommand`, `ExportSignedCommand`, plus a "Vérifier l'intégrité" button
bound to `VerifyCommand`. Set `x:DataType="vm:AuditTrailViewModel"`. Add the
matching `AuditTrailView.axaml.cs` code-behind (empty `InitializeComponent`,
mirroring `AuditView.axaml.cs`).

- [ ] **Step 3: Register navigation**

In `ShellViewModel.cs`:
1. Add `AuditTrail` to the `NavTab` enum (near `Audit`).
2. Add a ctor parameter `AuditTrailViewModel auditTrail` + field `_auditTrail`.
3. Add `case NavTab.AuditTrail: GoAuditTrail(); break;` to `Navigate`.
4. Add:

```csharp
    private void GoAuditTrail()
    {
        SetContext(NavTab.AuditTrail, "Pilotage", "Journal d'audit");
        CurrentPage = _auditTrail;             // match the property the shell uses to swap views
        _ = _auditTrail.LoadAsync();
    }
```

> Match `CurrentPage` to whatever property the shell actually binds the active
> view to (inspect the other `Go*` methods — e.g. `GoHistory` — for the exact
> property name and any `[ObservableProperty]` backing it).

- [ ] **Step 4: Register the VM in DI**

Wherever the desktop registers view-models (inspect `AppHost.cs`), add the
`AuditTrailViewModel` as the others are registered (it depends on `IAuditTrail`,
already registered in Task 5/8). Add a nav entry/button in the shell's
navigation list under the "Pilotage" group, mirroring how the existing "Audit"
entry is declared.

- [ ] **Step 5: Build + run the app to verify**

Run: `dotnet build LINKK.sln`
Expected: Build succeeded.

Run the app: `dotnet run --project src/App.Desktop/App.Desktop.csproj -c Debug`
Manually: navigate Pilotage → "Journal d'audit". With no jobs run yet the list is
empty and the chain badge reads "Chaîne intègre (0 événements)". (After a real
migration, events appear.) Confirm the three export buttons produce files and
that "Export JSON signé" shows the warning toast when the broker is offline.

- [ ] **Step 6: Commit**

```bash
git add src/App.Desktop/ViewModels/AuditTrailViewModel.cs src/App.Desktop/Views/AuditTrailView.axaml src/App.Desktop/Views/AuditTrailView.axaml.cs src/App.Desktop/ViewModels/ShellViewModel.cs src/App.Desktop/AppHost.cs
git commit -m "feat(audit): Journal d'audit view + navigation"
```

---

## Task 10: Full-suite verification

**Files:** none (verification only).

- [ ] **Step 1: Run the whole test suite**

Run: `dotnet test LINKK.sln`
Expected: all tests pass (Domain, Application, Infrastructure, Broker).

- [ ] **Step 2: Build the solution clean**

Run: `dotnet build LINKK.sln -c Debug`
Expected: Build succeeded, 0 errors. (NU1903 on `SQLitePCLRaw.lib.e_sqlite3` may
remain — that's the known upstream gap, unrelated to this work.)

- [ ] **Step 3: Manual end-to-end smoke**

Run a small migration (or replay one) at each `AuditLevel`:
- `ErrorsOnly`: only job lifecycle + any failures appear in the Journal.
- `Summary`: above + one `PhaseSummary` row per artifact kind.
- `Full`: above + one row per migrated/skipped artifact.
Verify the chain badge stays "intègre", then export signed and confirm the JSON
envelope contains a non-null `signature` (broker up) or the warning toast
(broker down).

- [ ] **Step 4: Commit any fixups**

```bash
git add -A
git commit -m "test(audit): full-suite verification fixups"
```

---

## Self-Review Notes

- **Spec coverage:** domain model + level (T1–2), integrity/hash-chain (T2, T4), interface+persistence (T4/4b/4c/5), emission points (T6), signed export (T4c/7/8), UI (T9), testing (each task + T10). All six spec components mapped.
- **Type consistency:** `IAuditTrail`, `AuditQuery`, `ChainVerification`, `ExportFormat`, `AuditExport`, `IAuditSigner`/`AuditSignature`, `BrokerSignResponse`, `AuditEvent` field set, and `AuditCanonical.ComputeHash/Canonical/GenesisHash` names are used identically across tasks.
- **Known verification points flagged inline:** worker/planner substitute signatures (T6), existing API-key storage abstraction (T8), shell active-view property name + file-save mechanism (T9). These require reading the named existing files during implementation rather than guessing — called out at each site.
