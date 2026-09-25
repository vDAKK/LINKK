using System.Globalization;
using Dapper;
using LINKK.Application.Jobs.Engine;
using Microsoft.Extensions.Logging;

namespace LINKK.Infrastructure.Persistence;

/// <summary>
/// SQLite persistence for the resumable migration plan.
///
/// The upsert targets the UNIQUE index on <c>(JobId, Kind, StepKey)</c>, not the
/// primary key: a plan rebuilt after an app restart generates fresh step Ids, so
/// conflicting on Id would insert duplicate rows and silently break resume.
/// </summary>
public sealed class SqliteMigrationStepStore : IMigrationStepStore
{
    private readonly ISqliteConnectionFactory _connectionFactory;
    private readonly ILogger<SqliteMigrationStepStore> _logger;

    public SqliteMigrationStepStore(
        ISqliteConnectionFactory connectionFactory,
        ILogger<SqliteMigrationStepStore> logger)
    {
        _connectionFactory = connectionFactory;
        _logger = logger;
    }

    public async Task<IReadOnlyList<MigrationStep>> GetStepsAsync(Guid jobId, CancellationToken cancellationToken)
    {
        await using var conn = await _connectionFactory.OpenAsync(cancellationToken).ConfigureAwait(false);
        var rows = await conn.QueryAsync<StepRow>(
            "SELECT * FROM MigrationSteps WHERE JobId = @JobId ORDER BY StepOrder",
            new { JobId = jobId.ToString("D") }).ConfigureAwait(false);
        return rows.Select(r => r.ToDomain()).ToList();
    }

    public async Task SaveStepAsync(MigrationStep step, CancellationToken cancellationToken)
    {
        await using var conn = await _connectionFactory.OpenAsync(cancellationToken).ConfigureAwait(false);
        await conn.ExecuteAsync(
            """
            INSERT INTO MigrationSteps
                (Id, JobId, Kind, StepKey, Title, StepOrder, State, Attempts, LastError, SummaryJson, PayloadJson, StartedAt, CompletedAt)
            VALUES
                (@Id, @JobId, @Kind, @StepKey, @Title, @StepOrder, @State, @Attempts, @LastError, @SummaryJson, @PayloadJson, @StartedAt, @CompletedAt)
            ON CONFLICT(JobId, Kind, StepKey) DO UPDATE SET
                Title = excluded.Title,
                StepOrder = excluded.StepOrder,
                State = excluded.State,
                Attempts = excluded.Attempts,
                LastError = excluded.LastError,
                SummaryJson = excluded.SummaryJson,
                PayloadJson = excluded.PayloadJson,
                StartedAt = excluded.StartedAt,
                CompletedAt = excluded.CompletedAt;
            """,
            StepRow.FromDomain(step)).ConfigureAwait(false);

        _logger.LogDebug(
            "Persisted step {Kind}/{Key} of job {JobId} state={State} attempt={Attempts}",
            step.Kind, step.Key, step.JobId, step.State, step.Attempts);
    }

    public async Task DeleteStepsAsync(Guid jobId, CancellationToken cancellationToken)
    {
        await using var conn = await _connectionFactory.OpenAsync(cancellationToken).ConfigureAwait(false);
        var deleted = await conn.ExecuteAsync(
            "DELETE FROM MigrationSteps WHERE JobId = @JobId",
            new { JobId = jobId.ToString("D") }).ConfigureAwait(false);

        _logger.LogInformation("Cleared {Count} step(s) of job {JobId}", deleted, jobId);
    }

    private sealed class StepRow
    {
        public string Id { get; init; } = "";
        public string JobId { get; init; } = "";
        public string Kind { get; init; } = "";
        public string StepKey { get; init; } = "";
        public string Title { get; init; } = "";
        public int StepOrder { get; init; }
        public string State { get; init; } = "";
        public int Attempts { get; init; }
        public string? LastError { get; init; }
        public string? SummaryJson { get; init; }
        public string? PayloadJson { get; init; }
        public string? StartedAt { get; init; }
        public string? CompletedAt { get; init; }

        public MigrationStep ToDomain() => new()
        {
            Id = Guid.Parse(Id),
            JobId = Guid.Parse(JobId),
            Kind = Enum.Parse<MigrationStepKind>(Kind),
            Key = StepKey,
            Title = Title,
            Order = StepOrder,
            State = Enum.Parse<MigrationStepState>(State),
            Attempts = Attempts,
            LastError = LastError,
            SummaryJson = SummaryJson,
            PayloadJson = PayloadJson,
            StartedAt = StartedAt is null ? null : DateTimeOffset.Parse(StartedAt, CultureInfo.InvariantCulture),
            CompletedAt = CompletedAt is null ? null : DateTimeOffset.Parse(CompletedAt, CultureInfo.InvariantCulture),
        };

        public static StepRow FromDomain(MigrationStep s) => new()
        {
            Id = s.Id.ToString("D"),
            JobId = s.JobId.ToString("D"),
            Kind = s.Kind.ToString(),
            StepKey = s.Key,
            Title = s.Title,
            StepOrder = s.Order,
            State = s.State.ToString(),
            Attempts = s.Attempts,
            LastError = s.LastError,
            SummaryJson = s.SummaryJson,
            PayloadJson = s.PayloadJson,
            StartedAt = s.StartedAt?.ToString("O"),
            CompletedAt = s.CompletedAt?.ToString("O"),
        };
    }
}
