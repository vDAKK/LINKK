using System.Collections.Concurrent;
using System.Diagnostics;
using LINKK.Application.Audit;
using LINKK.Domain;
using Microsoft.Extensions.Logging;

namespace LINKK.Application.Jobs.Engine;

/// <summary>
/// Executes a migration plan step by step, persisting each step's outcome so an
/// interrupted run can pick up where it stopped.
///
/// The engine knows nothing about SharePoint. It owns exactly four things:
/// ordering, persistence of step state, the pause/cancel protocol, and audit.
/// The work itself lives behind <see cref="PlannedStep.ExecuteAsync"/>, which is
/// what lets the existing copy services be reused untouched instead of being
/// rewritten into workers.
///
/// Resume is not a separate code path: <see cref="RunAsync"/> always reconciles
/// the incoming plan against the steps already persisted for the job and skips
/// the ones marked Completed. A fresh job simply has nothing to skip.
/// </summary>
public sealed class MigrationEngine : IMigrationEngine
{
    private readonly IMigrationStepStore _steps;
    private readonly IJobStore _jobs;
    private readonly IAuditTrail _audit;
    private readonly ILogger<MigrationEngine> _logger;

    /// <summary>Jobs with a pending pause request. Keyed by job id so a pause on
    /// one run cannot stop another.</summary>
    private readonly ConcurrentDictionary<Guid, byte> _pauseRequests = new();

    public MigrationEngine(
        IMigrationStepStore steps,
        IJobStore jobs,
        IAuditTrail audit,
        ILogger<MigrationEngine> logger)
    {
        _steps = steps;
        _jobs = jobs;
        _audit = audit;
        _logger = logger;
    }

    public void RequestPause(Guid jobId) => _pauseRequests[jobId] = 1;

    public bool IsPauseRequested(Guid jobId) => _pauseRequests.ContainsKey(jobId);

    public Task<IReadOnlyList<MigrationStep>> GetStepsAsync(Guid jobId, CancellationToken cancellationToken) =>
        _steps.GetStepsAsync(jobId, cancellationToken);

    public Task ResetAsync(Guid jobId, CancellationToken cancellationToken) =>
        _steps.DeleteStepsAsync(jobId, cancellationToken);

    public async Task<bool> CanResumeAsync(Guid jobId, CancellationToken cancellationToken)
    {
        var steps = await _steps.GetStepsAsync(jobId, cancellationToken).ConfigureAwait(false);
        if (steps.Count == 0)
        {
            return false;
        }

        var done = steps.Count(s => s.State is MigrationStepState.Completed or MigrationStepState.Skipped);
        return done > 0 && done < steps.Count;
    }

    public async Task<MigrationRunReport> RunAsync(
        Job job,
        IReadOnlyList<PlannedStep> plan,
        IProgress<EngineProgress>? progress,
        Action<string>? log,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var sink = log ?? (_ => { });

        // Consume any stale pause left over from a previous run of this job —
        // otherwise a pause requested at the very end of run N would immediately
        // stop run N+1 before it did anything.
        _pauseRequests.TryRemove(job.Id, out _);

        var persisted = await _steps.GetStepsAsync(job.Id, cancellationToken).ConfigureAwait(false);
        var byIdentity = persisted.ToDictionary(s => (s.Kind, s.Key));

        var alreadyDone = persisted.Count(s => s.State is MigrationStepState.Completed or MigrationStepState.Skipped);
        var isResume = alreadyDone > 0;

        await _jobs.SaveJobAsync(
            job with { State = JobState.Running, StartedAt = job.StartedAt ?? DateTimeOffset.UtcNow },
            CancellationToken.None).ConfigureAwait(false);

        await AuditAsync(job, AuditEventType.JobStarted, AuditOutcome.Info,
            isResume
                ? $"Job {job.Name} repris : {alreadyDone}/{plan.Count} etape(s) deja faite(s)."
                : $"Job {job.Name} demarre ({plan.Count} etape(s), {job.Topology}).").ConfigureAwait(false);

        var executed = 0;
        var resumed = 0;
        var failed = 0;
        var skipped = 0;
        var errors = new List<string>();
        var outcome = RunOutcome.Completed;
        string? failureReason = null;

        for (var i = 0; i < plan.Count; i++)
        {
            var planned = plan[i];
            var identity = (planned.Kind, planned.Key);

            byIdentity.TryGetValue(identity, out var existing);

            // Fast path: this step is already done from a previous run.
            if (existing is { State: MigrationStepState.Completed or MigrationStepState.Skipped })
            {
                resumed++;
                if (existing.State == MigrationStepState.Skipped)
                {
                    skipped++;
                }

                progress?.Report(new EngineProgress
                {
                    StepIndex = i,
                    TotalSteps = plan.Count,
                    CurrentTitle = planned.Title,
                    Kind = planned.Kind,
                    StepKey = planned.Key,
                    Phase = StepPhase.AlreadyDone,
                    State = existing.State,
                    Summary = "déjà fait lors d'un run précédent",
                    CountsJson = existing.SummaryJson,
                    Attempts = existing.Attempts,
                    Duration = existing.CompletedAt - existing.StartedAt,
                });
                sink($"= {planned.Title} : deja fait lors d'un run precedent, ignore.");
                continue;
            }

            // Pause and cancel are honoured at step boundaries only. Tearing
            // down mid-step would leave the target in a state we did not
            // choose; letting the step finish keeps every checkpoint meaningful.
            if (_pauseRequests.ContainsKey(job.Id))
            {
                _pauseRequests.TryRemove(job.Id, out _);
                sink($"|| Pause demandee : arret avant l'etape \"{planned.Title}\". Le job peut etre repris.");
                outcome = RunOutcome.Paused;
                break;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                outcome = RunOutcome.Cancelled;
                break;
            }

            var step = (existing ?? new MigrationStep
            {
                Id = Guid.NewGuid(),
                JobId = job.Id,
                Kind = planned.Kind,
                Key = planned.Key,
                Title = planned.Title,
                Order = i,
            }) with
            {
                // A rebuilt plan can legitimately reorder or relabel steps (the
                // user changed the selection between runs); the persisted row
                // follows the current plan.
                Title = planned.Title,
                Order = i,
                PayloadJson = planned.PayloadJson,
                State = MigrationStepState.Running,
                Attempts = (existing?.Attempts ?? 0) + 1,
                StartedAt = DateTimeOffset.UtcNow,
                CompletedAt = null,
                LastError = null,
            };

            await _steps.SaveStepAsync(step, CancellationToken.None).ConfigureAwait(false);

            progress?.Report(new EngineProgress
            {
                StepIndex = i,
                TotalSteps = plan.Count,
                CurrentTitle = planned.Title,
                Kind = planned.Kind,
                StepKey = planned.Key,
                Phase = StepPhase.Started,
                Attempts = step.Attempts,
            });

            StepOutcome result;
            try
            {
                result = await planned.ExecuteAsync(new StepContext
                {
                    Job = job,
                    Step = step,
                    Attempt = step.Attempts,
                    Log = sink,
                    CancellationToken = cancellationToken,
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Interrupted, not failed. Reset to Pending so the next run
                // retries this step instead of treating it as a hard failure
                // the user has to acknowledge.
                await _steps.SaveStepAsync(step with
                {
                    State = MigrationStepState.Pending,
                    LastError = "Interrompu avant la fin de l'etape.",
                    CompletedAt = null,
                }, CancellationToken.None).ConfigureAwait(false);

                outcome = RunOutcome.Cancelled;
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Step {Kind}/{Key} threw", planned.Kind, planned.Key);
                result = StepOutcome.Fail($"[{ex.GetType().Name}] {ex.Message}");
            }

            var finalState = result.Status switch
            {
                StepStatus.Completed => MigrationStepState.Completed,
                StepStatus.Skipped => MigrationStepState.Skipped,
                _ => MigrationStepState.Failed,
            };

            var completedAt = DateTimeOffset.UtcNow;
            await _steps.SaveStepAsync(step with
            {
                State = finalState,
                LastError = result.Error,
                SummaryJson = result.CountsJson,
                CompletedAt = completedAt,
            }, CancellationToken.None).ConfigureAwait(false);

            progress?.Report(new EngineProgress
            {
                StepIndex = i,
                TotalSteps = plan.Count,
                CurrentTitle = planned.Title,
                Kind = planned.Kind,
                StepKey = planned.Key,
                Phase = StepPhase.Finished,
                State = finalState,
                Summary = result.Summary,
                Error = result.Error,
                CountsJson = result.CountsJson,
                Attempts = step.Attempts,
                Duration = completedAt - (step.StartedAt ?? completedAt),
            });

            switch (result.Status)
            {
                case StepStatus.Completed:
                    executed++;
                    await AuditAsync(job, AuditEventType.PhaseSummary, AuditOutcome.Success,
                        $"{planned.Title} : {result.Summary ?? "termine"}", countsJson: result.CountsJson)
                        .ConfigureAwait(false);
                    break;

                case StepStatus.Skipped:
                    skipped++;
                    await AuditAsync(job, AuditEventType.PhaseSummary, AuditOutcome.Skipped,
                        $"{planned.Title} : {result.Summary ?? "ignore"}").ConfigureAwait(false);
                    break;

                default:
                    failed++;
                    errors.Add($"{planned.Title}: {result.Error}");
                    await AuditAsync(job, AuditEventType.ArtifactFailed, AuditOutcome.Failure,
                        $"{planned.Title} a echoue.", exception: result.Error).ConfigureAwait(false);

                    if (!planned.ContinueOnError)
                    {
                        outcome = RunOutcome.Failed;
                        failureReason = result.Error;
                    }
                    break;
            }

            if (outcome == RunOutcome.Failed)
            {
                break;
            }
        }

        var jobState = outcome switch
        {
            RunOutcome.Paused => JobState.Paused,
            RunOutcome.Cancelled => JobState.Cancelled,
            RunOutcome.Failed => JobState.Failed,
            _ => JobState.Completed,
        };

        await _jobs.SaveJobAsync(job with
        {
            State = jobState,
            CompletedAt = outcome == RunOutcome.Paused ? null : DateTimeOffset.UtcNow,
            FailureReason = failureReason,
        }, CancellationToken.None).ConfigureAwait(false);

        var (auditType, auditOutcome, auditMessage) = outcome switch
        {
            RunOutcome.Paused => (AuditEventType.JobPaused, AuditOutcome.Info,
                $"Job {job.Name} mis en pause : {resumed + executed}/{plan.Count} etape(s) faite(s)."),
            RunOutcome.Cancelled => (AuditEventType.JobCancelled, AuditOutcome.Info,
                $"Job {job.Name} annule : {resumed + executed}/{plan.Count} etape(s) faite(s)."),
            RunOutcome.Failed => (AuditEventType.JobFailed, AuditOutcome.Failure,
                $"Job {job.Name} interrompu sur echec : {failureReason}"),
            _ => (AuditEventType.JobCompleted, AuditOutcome.Info,
                $"Job {job.Name} termine : {executed} executee(s), {resumed} reprise(s), {failed} echec(s)."),
        };
        await AuditAsync(job, auditType, auditOutcome, auditMessage).ConfigureAwait(false);

        return new MigrationRunReport
        {
            Outcome = outcome,
            StepsExecuted = executed,
            StepsResumed = resumed,
            StepsFailed = failed,
            StepsSkipped = skipped,
            Duration = stopwatch.Elapsed,
            Errors = errors,
            FailureReason = failureReason,
        };
    }

    private async Task AuditAsync(
        Job job,
        AuditEventType type,
        AuditOutcome outcome,
        string message,
        string? exception = null,
        string? countsJson = null)
    {
        try
        {
            await _audit.RecordAsync(new AuditEvent
            {
                Timestamp = DateTimeOffset.UtcNow,
                JobId = job.Id,
                Type = type,
                Outcome = outcome,
                Message = message,
                Exception = exception,
                CountsJson = countsJson,
                Actor = job.Source.TenantDomain,
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Same rule as JobOrchestrator: audit must never break a migration.
            _logger.LogWarning(ex, "Audit record failed for job {JobId} ({Type})", job.Id, type);
        }
    }
}
