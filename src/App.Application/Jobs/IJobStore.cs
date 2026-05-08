using LINKK.Domain;

namespace LINKK.Application.Jobs;

public interface IJobStore
{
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
