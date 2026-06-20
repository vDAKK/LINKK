using Microsoft.Extensions.Logging;
using LINKK.Application.Audit;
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
    private readonly IAuditTrail _audit;

    public JobOrchestrator(
        IJobStore jobStore,
        IDagPlanner planner,
        IWorkerRegistry workers,
        IThrottlingGovernor throttling,
        ILogger<JobOrchestrator> logger,
        IAuditTrail auditTrail)
    {
        _jobStore = jobStore;
        _planner = planner;
        _workers = workers;
        _throttling = throttling;
        _logger = logger;
        _audit = auditTrail;
    }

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
                Actor = job.Source.TenantDomain,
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

    public async Task<Guid> StartJobAsync(Job job, CancellationToken cancellationToken)
    {
        await _jobStore.SaveJobAsync(job with { State = JobState.Running, StartedAt = DateTimeOffset.UtcNow }, cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("Job {JobId} ({JobName}) started ({Topology})", job.Id, job.Name, job.Topology);

        await AuditAsync(job, AuditEventType.JobStarted, AuditOutcome.Info,
            $"Job '{job.Name}' started ({job.Topology}).", ct: cancellationToken).ConfigureAwait(false);

        var artifacts = await _jobStore.GetArtifactsAsync(job.Id, cancellationToken).ConfigureAwait(false);
        var levels = _planner.ComputeExecutionLevels(artifacts);

        var counts = new Dictionary<ArtifactKind, (int migrated, int skipped, int failed)>();

        foreach (var level in levels)
        {
            await Parallel.ForEachAsync(
                level.Where(a => a.State is ArtifactState.Pending or ArtifactState.InProgress or ArtifactState.Failed),
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = job.Options.MaxParallelism,
                    CancellationToken = cancellationToken,
                },
                async (artifact, ct) => await ExecuteArtifactAsync(job, artifact, counts, ct).ConfigureAwait(false))
                .ConfigureAwait(false);
        }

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

        await _jobStore.SaveJobAsync(job with { State = JobState.Completed, CompletedAt = DateTimeOffset.UtcNow }, cancellationToken).ConfigureAwait(false);
        return job.Id;
    }

    private async Task ExecuteArtifactAsync(Job job, Artifact artifact,
        Dictionary<ArtifactKind, (int migrated, int skipped, int failed)> counts,
        CancellationToken cancellationToken)
    {
        if (!_workers.TryGetWorker(artifact.Kind, out var worker) || worker is null)
        {
            _logger.LogWarning("No worker registered for artifact kind {Kind}; skipping {ArtifactId}", artifact.Kind, artifact.Id);
            await _jobStore.SaveArtifactAsync(artifact with { State = ArtifactState.Skipped, LastError = "No worker registered" }, cancellationToken).ConfigureAwait(false);
            lock (counts)
            {
                var c = counts.GetValueOrDefault(artifact.Kind);
                counts[artifact.Kind] = (c.migrated, c.skipped + 1, c.failed);
            }
            if (ShouldAuditArtifactSuccess(job.Options.AuditLevel))
            {
                await AuditAsync(job, AuditEventType.ArtifactSkipped, AuditOutcome.Skipped,
                    $"{artifact.Kind} '{artifact.SourcePath}' skipped.", artifact,
                    ct: cancellationToken).ConfigureAwait(false);
            }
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

        lock (counts)
        {
            var c = counts.GetValueOrDefault(artifact.Kind);
            counts[artifact.Kind] = result.FinalState switch
            {
                ArtifactState.Completed => (c.migrated + 1, c.skipped, c.failed),
                ArtifactState.Skipped   => (c.migrated, c.skipped + 1, c.failed),
                ArtifactState.Failed    => (c.migrated, c.skipped, c.failed + 1),
                _                       => c,
            };
        }

        var auditLevel = job.Options.AuditLevel;
        switch (result.FinalState)
        {
            case ArtifactState.Failed:
                await AuditAsync(job, AuditEventType.ArtifactFailed, AuditOutcome.Failure,
                    $"{artifact.Kind} '{artifact.SourcePath}' failed.", artifact, result.Error,
                    ct: cancellationToken).ConfigureAwait(false);
                break;
            case ArtifactState.Completed when ShouldAuditArtifactSuccess(auditLevel):
                await AuditAsync(job, AuditEventType.ArtifactMigrated, AuditOutcome.Success,
                    $"{artifact.Kind} '{artifact.SourcePath}' migrated.", artifact,
                    ct: cancellationToken).ConfigureAwait(false);
                break;
            case ArtifactState.Skipped when ShouldAuditArtifactSuccess(auditLevel):
                await AuditAsync(job, AuditEventType.ArtifactSkipped, AuditOutcome.Skipped,
                    $"{artifact.Kind} '{artifact.SourcePath}' skipped.", artifact,
                    ct: cancellationToken).ConfigureAwait(false);
                break;
        }
    }

    public Task PauseJobAsync(Guid jobId, CancellationToken cancellationToken) =>
        throw new NotImplementedException("Phase 0 stub — pause/resume implemented in Phase 3.");

    public Task ResumeJobAsync(Guid jobId, CancellationToken cancellationToken) =>
        throw new NotImplementedException("Phase 0 stub — pause/resume implemented in Phase 3.");

    public Task CancelJobAsync(Guid jobId, CancellationToken cancellationToken) =>
        throw new NotImplementedException("Phase 0 stub — cancellation implemented in Phase 3.");
}
