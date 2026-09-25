using System.Text.Json;
using Dapper;
using LINKK.Application.Jobs;
using LINKK.Domain;
using Microsoft.Extensions.Logging;

namespace LINKK.Infrastructure.Persistence;

public sealed class SqliteJobStore : IJobStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
    };

    private readonly ISqliteConnectionFactory _connectionFactory;
    private readonly ILogger<SqliteJobStore> _logger;

    public SqliteJobStore(ISqliteConnectionFactory connectionFactory, ILogger<SqliteJobStore> logger)
    {
        _connectionFactory = connectionFactory;
        _logger = logger;
    }

    public async Task<Job?> GetJobAsync(Guid jobId, CancellationToken cancellationToken)
    {
        await using var conn = await _connectionFactory.OpenAsync(cancellationToken).ConfigureAwait(false);
        var row = await conn.QuerySingleOrDefaultAsync<JobRow>(
            "SELECT * FROM Jobs WHERE Id = @Id",
            new { Id = jobId.ToString("D") }).ConfigureAwait(false);
        return row?.ToDomain();
    }

    public async Task SaveJobAsync(Job job, CancellationToken cancellationToken)
    {
        await using var conn = await _connectionFactory.OpenAsync(cancellationToken).ConfigureAwait(false);
        await conn.ExecuteAsync(
            """
            INSERT INTO Jobs (Id, Name, SourceJson, TargetJson, OptionsJson, State, CreatedAt, StartedAt, CompletedAt, FailureReason)
            VALUES (@Id, @Name, @SourceJson, @TargetJson, @OptionsJson, @State, @CreatedAt, @StartedAt, @CompletedAt, @FailureReason)
            ON CONFLICT(Id) DO UPDATE SET
                Name = excluded.Name,
                SourceJson = excluded.SourceJson,
                TargetJson = excluded.TargetJson,
                OptionsJson = excluded.OptionsJson,
                State = excluded.State,
                StartedAt = excluded.StartedAt,
                CompletedAt = excluded.CompletedAt,
                FailureReason = excluded.FailureReason;
            """,
            JobRow.FromDomain(job)).ConfigureAwait(false);

        _logger.LogDebug("Persisted job {JobId} state={State}", job.Id, job.State);
    }

    public async Task<JobAggregates> GetAggregatesAsync(CancellationToken cancellationToken)
    {
        await using var conn = await _connectionFactory.OpenAsync(cancellationToken).ConfigureAwait(false);

        // Timestamps are stored round-trip ("O"), which sorts lexicographically
        // in UTC — so a string comparison is a correct date comparison here and
        // needs no SQLite date functions.
        var now = DateTimeOffset.UtcNow;
        var monthStart = new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, TimeSpan.Zero).ToString("O");
        var cutoff30 = now.AddDays(-30).ToString("O");

        var row = await conn.QuerySingleAsync<AggregateRow>(
            """
            SELECT
              (SELECT COUNT(*) FROM Jobs)                                            AS TotalJobs,
              (SELECT COUNT(*) FROM Jobs WHERE CreatedAt >= @MonthStart)             AS JobsThisMonth,
              (SELECT COUNT(*) FROM Mappings WHERE Type = 'ItemId')                  AS ItemsMigrated,
              (SELECT COUNT(*) FROM Mappings WHERE Type = 'ListId')                  AS ListsMigrated,
              (SELECT COUNT(*) FROM Jobs
                 WHERE CreatedAt >= @Cutoff30
                   AND State IN ('Completed','Failed','Cancelled'))                  AS FinishedLast30Days,
              (SELECT COUNT(*) FROM Jobs
                 WHERE CreatedAt >= @Cutoff30
                   AND State = 'Completed'
                   AND (FailureReason IS NULL OR FailureReason = ''))                AS SucceededLast30Days;
            """,
            new { MonthStart = monthStart, Cutoff30 = cutoff30 }).ConfigureAwait(false);

        return new JobAggregates
        {
            TotalJobs = row.TotalJobs,
            JobsThisMonth = row.JobsThisMonth,
            ItemsMigrated = row.ItemsMigrated,
            ListsMigrated = row.ListsMigrated,
            FinishedLast30Days = row.FinishedLast30Days,
            SucceededLast30Days = row.SucceededLast30Days,
        };
    }

    private sealed class AggregateRow
    {
        public int TotalJobs { get; init; }
        public int JobsThisMonth { get; init; }
        public int ItemsMigrated { get; init; }
        public int ListsMigrated { get; init; }
        public int FinishedLast30Days { get; init; }
        public int SucceededLast30Days { get; init; }
    }

    public async Task<IReadOnlyList<Job>> GetActiveJobsAsync(CancellationToken cancellationToken)
    {
        await using var conn = await _connectionFactory.OpenAsync(cancellationToken).ConfigureAwait(false);
        var rows = await conn.QueryAsync<JobRow>(
            "SELECT * FROM Jobs WHERE State NOT IN ('Completed','Cancelled','Failed') ORDER BY CreatedAt DESC").ConfigureAwait(false);
        return rows.Select(r => r.ToDomain()).ToList();
    }

    public async Task<IReadOnlyList<Artifact>> GetArtifactsAsync(Guid jobId, CancellationToken cancellationToken)
    {
        await using var conn = await _connectionFactory.OpenAsync(cancellationToken).ConfigureAwait(false);
        var rows = await conn.QueryAsync<ArtifactRow>(
            "SELECT * FROM Artifacts WHERE JobId = @JobId",
            new { JobId = jobId.ToString("D") }).ConfigureAwait(false);
        return rows.Select(r => r.ToDomain()).ToList();
    }

    public async Task SaveArtifactAsync(Artifact artifact, CancellationToken cancellationToken)
    {
        await using var conn = await _connectionFactory.OpenAsync(cancellationToken).ConfigureAwait(false);
        await conn.ExecuteAsync(
            """
            INSERT INTO Artifacts (Id, JobId, Kind, SourceId, SourcePath, TargetPath, IdempotencyKey, DependsOnJson, State, Attempts, LastError, CheckpointJson, PayloadJson, StartedAt, CompletedAt)
            VALUES (@Id, @JobId, @Kind, @SourceId, @SourcePath, @TargetPath, @IdempotencyKey, @DependsOnJson, @State, @Attempts, @LastError, @CheckpointJson, @PayloadJson, @StartedAt, @CompletedAt)
            ON CONFLICT(Id) DO UPDATE SET
                Kind = excluded.Kind,
                SourcePath = excluded.SourcePath,
                TargetPath = excluded.TargetPath,
                DependsOnJson = excluded.DependsOnJson,
                State = excluded.State,
                Attempts = excluded.Attempts,
                LastError = excluded.LastError,
                CheckpointJson = excluded.CheckpointJson,
                PayloadJson = excluded.PayloadJson,
                StartedAt = excluded.StartedAt,
                CompletedAt = excluded.CompletedAt;
            """,
            ArtifactRow.FromDomain(artifact)).ConfigureAwait(false);
    }

    public async Task<Artifact?> FindByIdempotencyKeyAsync(IdempotencyKey key, CancellationToken cancellationToken)
    {
        await using var conn = await _connectionFactory.OpenAsync(cancellationToken).ConfigureAwait(false);
        var row = await conn.QuerySingleOrDefaultAsync<ArtifactRow>(
            "SELECT * FROM Artifacts WHERE IdempotencyKey = @Key",
            new { Key = key.Value }).ConfigureAwait(false);
        return row?.ToDomain();
    }

    public async Task SaveMappingAsync(Mapping mapping, CancellationToken cancellationToken)
    {
        await using var conn = await _connectionFactory.OpenAsync(cancellationToken).ConfigureAwait(false);
        // Upsert on the LOGICAL key (JobId, Type, SourceKey) rather than the
        // surrogate Id. Callers (PersistItemIdMappingAsync, PersistListIdMappingAsync,
        // the bootstrap path) generate a fresh GUID for Id every call, so an
        // ON CONFLICT(Id) clause never fires — repeated calls for the same
        // logical key piled up duplicate rows and made FindMappingAsync throw
        // on the second lookup. Done in a transaction so we don't end up with
        // a delete that succeeded and an insert that didn't.
        await using var tx = await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await conn.ExecuteAsync(
            "DELETE FROM Mappings WHERE JobId = @JobId AND Type = @Type AND SourceKey = @SourceKey COLLATE NOCASE",
            new { JobId = mapping.JobId.ToString("D"), Type = mapping.Type.ToString(), SourceKey = mapping.SourceKey },
            transaction: tx).ConfigureAwait(false);
        await conn.ExecuteAsync(
            """
            INSERT INTO Mappings (Id, JobId, Type, SourceKey, TargetKey, Status, Note)
            VALUES (@Id, @JobId, @Type, @SourceKey, @TargetKey, @Status, @Note);
            """,
            MappingRow.FromDomain(mapping),
            transaction: tx).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<Mapping>> GetMappingsAsync(Guid jobId, MappingType? type, CancellationToken cancellationToken)
    {
        await using var conn = await _connectionFactory.OpenAsync(cancellationToken).ConfigureAwait(false);
        var rows = type is null
            ? await conn.QueryAsync<MappingRow>(
                "SELECT * FROM Mappings WHERE JobId = @JobId ORDER BY Type, SourceKey",
                new { JobId = jobId.ToString("D") }).ConfigureAwait(false)
            : await conn.QueryAsync<MappingRow>(
                "SELECT * FROM Mappings WHERE JobId = @JobId AND Type = @Type ORDER BY SourceKey",
                new { JobId = jobId.ToString("D"), Type = type.Value.ToString() }).ConfigureAwait(false);
        return rows.Select(r => r.ToDomain()).ToList();
    }

    public async Task<Mapping?> FindMappingAsync(Guid jobId, MappingType type, string sourceKey, CancellationToken cancellationToken)
    {
        await using var conn = await _connectionFactory.OpenAsync(cancellationToken).ConfigureAwait(false);
        // QueryFirstOrDefault — not Single — because the (JobId, Type, SourceKey)
        // tuple isn't UNIQUE in the schema and historical runs occasionally
        // produce duplicate rows (the same logical mapping inserted twice).
        // Throwing here cascades into a full migration failure even though
        // any of the duplicate rows would resolve to the correct target.
        // PersistItemIdMappingAsync now upserts on the logical key so new
        // duplicates shouldn't appear, but we stay tolerant of pre-existing ones.
        var row = await conn.QueryFirstOrDefaultAsync<MappingRow>(
            "SELECT * FROM Mappings WHERE JobId = @JobId AND Type = @Type AND SourceKey = @SourceKey COLLATE NOCASE ORDER BY Id LIMIT 1",
            new { JobId = jobId.ToString("D"), Type = type.ToString(), SourceKey = sourceKey }).ConfigureAwait(false);
        return row?.ToDomain();
    }

    public async Task<Mapping?> GetMappingAsync(Guid mappingId, CancellationToken cancellationToken)
    {
        await using var conn = await _connectionFactory.OpenAsync(cancellationToken).ConfigureAwait(false);
        var row = await conn.QuerySingleOrDefaultAsync<MappingRow>(
            "SELECT * FROM Mappings WHERE Id = @Id",
            new { Id = mappingId.ToString("D") }).ConfigureAwait(false);
        return row?.ToDomain();
    }

    public async Task<IReadOnlyList<Job>> GetAllJobsAsync(CancellationToken cancellationToken)
    {
        await using var conn = await _connectionFactory.OpenAsync(cancellationToken).ConfigureAwait(false);
        var rows = await conn.QueryAsync<JobRow>("SELECT * FROM Jobs ORDER BY CreatedAt DESC").ConfigureAwait(false);
        return rows.Select(r => r.ToDomain()).ToList();
    }

    public async Task<int> CountMappingsAsync(Guid jobId, MappingType type, CancellationToken cancellationToken)
    {
        await using var conn = await _connectionFactory.OpenAsync(cancellationToken).ConfigureAwait(false);
        return await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM Mappings WHERE JobId = @JobId AND Type = @Type",
            new { JobId = jobId.ToString("D"), Type = type.ToString() }).ConfigureAwait(false);
    }

    public async Task DeleteJobAsync(Guid jobId, CancellationToken cancellationToken)
    {
        await using var conn = await _connectionFactory.OpenAsync(cancellationToken).ConfigureAwait(false);
        // ON DELETE CASCADE on Artifacts and Mappings handles cleanup.
        await conn.ExecuteAsync(
            "DELETE FROM Jobs WHERE Id = @Id",
            new { Id = jobId.ToString("D") }).ConfigureAwait(false);
    }

    private sealed class JobRow
    {
        public string Id { get; init; } = "";
        public string Name { get; init; } = "";
        public string SourceJson { get; init; } = "";
        public string TargetJson { get; init; } = "";
        public string OptionsJson { get; init; } = "";
        public string State { get; init; } = "";
        public string CreatedAt { get; init; } = "";
        public string? StartedAt { get; init; }
        public string? CompletedAt { get; init; }
        public string? FailureReason { get; init; }

        public Job ToDomain() => new()
        {
            Id = Guid.Parse(Id),
            Name = Name,
            Source = JsonSerializer.Deserialize<TenantConnection>(SourceJson, Json)!,
            Target = JsonSerializer.Deserialize<TenantConnection>(TargetJson, Json)!,
            Options = JsonSerializer.Deserialize<JobOptions>(OptionsJson, Json)!,
            State = Enum.Parse<JobState>(State),
            CreatedAt = DateTimeOffset.Parse(CreatedAt, System.Globalization.CultureInfo.InvariantCulture),
            StartedAt = StartedAt is null ? null : DateTimeOffset.Parse(StartedAt, System.Globalization.CultureInfo.InvariantCulture),
            CompletedAt = CompletedAt is null ? null : DateTimeOffset.Parse(CompletedAt, System.Globalization.CultureInfo.InvariantCulture),
            FailureReason = FailureReason,
        };

        public static JobRow FromDomain(Job j) => new()
        {
            Id = j.Id.ToString("D"),
            Name = j.Name,
            SourceJson = JsonSerializer.Serialize(j.Source, Json),
            TargetJson = JsonSerializer.Serialize(j.Target, Json),
            OptionsJson = JsonSerializer.Serialize(j.Options, Json),
            State = j.State.ToString(),
            CreatedAt = j.CreatedAt.ToString("O"),
            StartedAt = j.StartedAt?.ToString("O"),
            CompletedAt = j.CompletedAt?.ToString("O"),
            FailureReason = j.FailureReason,
        };
    }

    private sealed class MappingRow
    {
        public string Id { get; init; } = "";
        public string JobId { get; init; } = "";
        public string Type { get; init; } = "";
        public string SourceKey { get; init; } = "";
        public string? TargetKey { get; init; }
        public string Status { get; init; } = "";
        public string? Note { get; init; }

        public Mapping ToDomain() => new()
        {
            Id = Guid.Parse(Id),
            JobId = Guid.Parse(JobId),
            Type = Enum.Parse<MappingType>(Type),
            SourceKey = SourceKey,
            TargetKey = TargetKey,
            Status = Enum.Parse<MappingStatus>(Status),
            Note = Note,
        };

        public static MappingRow FromDomain(Mapping m) => new()
        {
            Id = m.Id.ToString("D"),
            JobId = m.JobId.ToString("D"),
            Type = m.Type.ToString(),
            SourceKey = m.SourceKey,
            TargetKey = m.TargetKey,
            Status = m.Status.ToString(),
            Note = m.Note,
        };
    }

    private sealed class ArtifactRow
    {
        public string Id { get; init; } = "";
        public string JobId { get; init; } = "";
        public string Kind { get; init; } = "";
        public string SourceId { get; init; } = "";
        public string SourcePath { get; init; } = "";
        public string TargetPath { get; init; } = "";
        public string IdempotencyKey { get; init; } = "";
        public string DependsOnJson { get; init; } = "[]";
        public string State { get; init; } = "";
        public int Attempts { get; init; }
        public string? LastError { get; init; }
        public string? CheckpointJson { get; init; }
        public string? PayloadJson { get; init; }
        public string? StartedAt { get; init; }
        public string? CompletedAt { get; init; }

        public Artifact ToDomain() => new()
        {
            Id = Guid.Parse(Id),
            JobId = Guid.Parse(JobId),
            Kind = Enum.Parse<ArtifactKind>(Kind),
            SourceId = SourceId,
            SourcePath = SourcePath,
            TargetPath = TargetPath,
            IdempotencyKey = new IdempotencyKey(IdempotencyKey),
            DependsOn = JsonSerializer.Deserialize<List<Guid>>(DependsOnJson, Json) ?? [],
            State = Enum.Parse<ArtifactState>(State),
            Attempts = Attempts,
            LastError = LastError,
            CheckpointJson = CheckpointJson,
            PayloadJson = PayloadJson,
            StartedAt = StartedAt is null ? null : DateTimeOffset.Parse(StartedAt, System.Globalization.CultureInfo.InvariantCulture),
            CompletedAt = CompletedAt is null ? null : DateTimeOffset.Parse(CompletedAt, System.Globalization.CultureInfo.InvariantCulture),
        };

        public static ArtifactRow FromDomain(Artifact a) => new()
        {
            Id = a.Id.ToString("D"),
            JobId = a.JobId.ToString("D"),
            Kind = a.Kind.ToString(),
            SourceId = a.SourceId,
            SourcePath = a.SourcePath,
            TargetPath = a.TargetPath,
            IdempotencyKey = a.IdempotencyKey.Value,
            DependsOnJson = JsonSerializer.Serialize(a.DependsOn, Json),
            State = a.State.ToString(),
            Attempts = a.Attempts,
            LastError = a.LastError,
            CheckpointJson = a.CheckpointJson,
            PayloadJson = a.PayloadJson,
            StartedAt = a.StartedAt?.ToString("O"),
            CompletedAt = a.CompletedAt?.ToString("O"),
        };
    }
}
