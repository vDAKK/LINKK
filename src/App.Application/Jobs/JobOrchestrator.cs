using Microsoft.Extensions.Logging;
using LINKK.Application.Planning;
using LINKK.Application.Throttling;
using LINKK.Application.Workers;
using LINKK.Domain;
using LINKK.Shared.Dtos;

namespace LINKK.Application.Jobs;

public sealed class JobOrchestrator : IJobOrchestrator
{
    private readonly IJobStore _jobStore;
    private readonly IDagPlanner _planner;
    private readonly IWorkerRegistry _workers;
    private readonly IThrottlingGovernor _throttling;
    private readonly ILogger<JobOrchestrator> _logger;

    public JobOrchestrator(
        IJobStore jobStore,
        IDagPlanner planner,
        IWorkerRegistry workers,
        IThrottlingGovernor throttling,
        ILogger<JobOrchestrator> logger)
    {
        _jobStore = jobStore;
        _planner = planner;
        _workers = workers;
        _throttling = throttling;
        _logger = logger;
    }

    public async Task<Guid> StartJobAsync(Job job, CancellationToken cancellationToken)
    {
        await _jobStore.SaveJobAsync(job with { State = JobState.Running, StartedAt = DateTimeOffset.UtcNow }, cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("Job {JobId} ({JobName}) started ({Topology})", job.Id, job.Name, job.Topology);

        var artifacts = await _jobStore.GetArtifactsAsync(job.Id, cancellationToken).ConfigureAwait(false);
        var levels = _planner.ComputeExecutionLevels(artifacts);

        foreach (var level in levels)
        {
            await Parallel.ForEachAsync(
                level.Where(a => a.State is ArtifactState.Pending or ArtifactState.InProgress or ArtifactState.Failed),
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = job.Options.MaxParallelism,
                    CancellationToken = cancellationToken,
                },
                async (artifact, ct) => await ExecuteArtifactAsync(job, artifact, ct).ConfigureAwait(false))
                .ConfigureAwait(false);
        }

        await _jobStore.SaveJobAsync(job with { State = JobState.Completed, CompletedAt = DateTimeOffset.UtcNow }, cancellationToken).ConfigureAwait(false);
        return job.Id;
    }

    private async Task ExecuteArtifactAsync(Job job, Artifact artifact, CancellationToken cancellationToken)
    {
        if (!_workers.TryGetWorker(artifact.Kind, out var worker) || worker is null)
        {
            _logger.LogWarning("No worker registered for artifact kind {Kind}; skipping {ArtifactId}", artifact.Kind, artifact.Id);
            await _jobStore.SaveArtifactAsync(artifact with { State = ArtifactState.Skipped, LastError = "No worker registered" }, cancellationToken).ConfigureAwait(false);
            return;
        }

        await _throttling.WaitForSlotAsync(job.Target.TenantId.ToString(), cancellationToken).ConfigureAwait(false);

        var workItem = new ArtifactWorkItem(job, artifact, cancellationToken);
        var result = artifact.State == ArtifactState.InProgress && !string.IsNullOrEmpty(artifact.CheckpointJson)
            ? await worker.ResumeAsync(workItem, artifact.CheckpointJson).ConfigureAwait(false)
            : await worker.ExecuteAsync(workItem).ConfigureAwait(false);

        var updated = artifact with
        {
            State = result.FinalState,
            CheckpointJson = result.CheckpointJson,
            LastError = result.Error,
            Attempts = artifact.Attempts + 1,
            CompletedAt = result.FinalState == ArtifactState.Completed ? DateTimeOffset.UtcNow : null,
        };
        await _jobStore.SaveArtifactAsync(updated, cancellationToken).ConfigureAwait(false);

        if (result.FinalState == ArtifactState.Completed)
        {
            _throttling.NotifySuccess(job.Target.TenantId.ToString());
        }
    }

    public Task PauseJobAsync(Guid jobId, CancellationToken cancellationToken) =>
        throw new NotImplementedException("Phase 0 stub — pause/resume implemented in Phase 3.");

    public Task ResumeJobAsync(Guid jobId, CancellationToken cancellationToken) =>
        throw new NotImplementedException("Phase 0 stub — pause/resume implemented in Phase 3.");

    public Task CancelJobAsync(Guid jobId, CancellationToken cancellationToken) =>
        throw new NotImplementedException("Phase 0 stub — cancellation implemented in Phase 3.");
}
