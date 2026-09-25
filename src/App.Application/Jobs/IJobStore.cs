using LINKK.Domain;

namespace LINKK.Application.Jobs;

/// <summary>
/// Whole-store counters for the dashboard. Computed server-side in one pass:
/// the alternative — loading every job and counting its mappings — is an N+1
/// that grows with history, on a screen that must paint immediately.
/// </summary>
public sealed record JobAggregates
{
    public required int TotalJobs { get; init; }
    public required int JobsThisMonth { get; init; }
    public required int ItemsMigrated { get; init; }
    public required int ListsMigrated { get; init; }

    /// <summary>Jobs that reached a terminal state in the last 30 days.</summary>
    public required int FinishedLast30Days { get; init; }

    /// <summary>Of those, the ones that completed without a failure reason.</summary>
    public required int SucceededLast30Days { get; init; }

    /// <summary>Null when nothing finished in the window — an empty period has
    /// no success rate, and showing 0 % or 100 % would both be lies.</summary>
    public double? SuccessRateLast30Days => FinishedLast30Days > 0
        ? (double)SucceededLast30Days / FinishedLast30Days
        : null;
}

public interface IJobStore
{
    /// <summary>Dashboard counters. See <see cref="JobAggregates"/>.</summary>
    Task<JobAggregates> GetAggregatesAsync(CancellationToken cancellationToken);

    Task<Job?> GetJobAsync(Guid jobId, CancellationToken cancellationToken);

    Task SaveJobAsync(Job job, CancellationToken cancellationToken);

    Task<IReadOnlyList<Job>> GetActiveJobsAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<Artifact>> GetArtifactsAsync(Guid jobId, CancellationToken cancellationToken);

    Task SaveArtifactAsync(Artifact artifact, CancellationToken cancellationToken);

    Task<Artifact?> FindByIdempotencyKeyAsync(IdempotencyKey key, CancellationToken cancellationToken);

    Task SaveMappingAsync(Mapping mapping, CancellationToken cancellationToken);

    Task<IReadOnlyList<Mapping>> GetMappingsAsync(Guid jobId, MappingType? type, CancellationToken cancellationToken);

    Task<Mapping?> FindMappingAsync(Guid jobId, MappingType type, string sourceKey, CancellationToken cancellationToken);

    Task<Mapping?> GetMappingAsync(Guid mappingId, CancellationToken cancellationToken);

    Task<IReadOnlyList<Job>> GetAllJobsAsync(CancellationToken cancellationToken);

    Task<int> CountMappingsAsync(Guid jobId, MappingType type, CancellationToken cancellationToken);

    Task DeleteJobAsync(Guid jobId, CancellationToken cancellationToken);
}
