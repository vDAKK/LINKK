using Microsoft.Extensions.Logging;
using LINKK.Application.Jobs;
using LINKK.Domain;

namespace LINKK.Infrastructure.Persistence;

/// <summary>
/// Phase 0 stub. Real implementation (Phase 1) uses Microsoft.Data.Sqlite + Dapper,
/// WAL mode, schema migrations stored in a Schema table, JSON columns for payloads.
/// One DB file per job under %LocalAppData%\LINKK\jobs\{jobId}.db.
/// </summary>
public sealed class SqliteJobStore : IJobStore
{
    private readonly ILogger<SqliteJobStore> _logger;

    public SqliteJobStore(ILogger<SqliteJobStore> logger)
    {
        _logger = logger;
    }

    public Task<Job?> GetJobAsync(Guid jobId, CancellationToken cancellationToken) =>
        throw new NotImplementedException("Phase 0 stub.");

    public Task SaveJobAsync(Job job, CancellationToken cancellationToken)
    {
        _logger.LogDebug("Stub: would persist job {JobId} state={State}", job.Id, job.State);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<Job>> GetActiveJobsAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<Job>>([]);

    public Task<IReadOnlyList<Artifact>> GetArtifactsAsync(Guid jobId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<Artifact>>([]);

    public Task SaveArtifactAsync(Artifact artifact, CancellationToken cancellationToken)
    {
        _logger.LogDebug("Stub: would persist artifact {ArtifactId} state={State}", artifact.Id, artifact.State);
        return Task.CompletedTask;
    }

    public Task<Artifact?> FindByIdempotencyKeyAsync(IdempotencyKey key, CancellationToken cancellationToken) =>
        Task.FromResult<Artifact?>(null);
}
