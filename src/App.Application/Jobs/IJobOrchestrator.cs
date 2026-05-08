using LINKK.Domain;

namespace LINKK.Application.Jobs;

public interface IJobOrchestrator
{
    Task<Guid> StartJobAsync(Job job, CancellationToken cancellationToken);

    Task PauseJobAsync(Guid jobId, CancellationToken cancellationToken);

    Task ResumeJobAsync(Guid jobId, CancellationToken cancellationToken);

    Task CancelJobAsync(Guid jobId, CancellationToken cancellationToken);
}
