using LINKK.Domain;

namespace LINKK.Application.Jobs.Engine;

public enum RunOutcome
{
    /// <summary>Every step reached a terminal state; none aborted the run.</summary>
    Completed,

    /// <summary>A pause was requested and honoured between two steps. The plan
    /// is intact on disk — calling <see cref="IMigrationEngine.RunAsync"/> again
    /// picks up where it stopped.</summary>
    Paused,

    /// <summary>The caller's token fired. Same as Paused for resumability: the
    /// interrupted step is reset to Pending so it re-runs.</summary>
    Cancelled,

    /// <summary>A step with <see cref="PlannedStep.ContinueOnError"/> = false failed.</summary>
    Failed,
}

public sealed record MigrationRunReport
{
    public required RunOutcome Outcome { get; init; }
    public required int StepsExecuted { get; init; }

    /// <summary>Steps that were already Completed from a previous run and skipped
    /// on this one. Non-zero means resume actually saved work.</summary>
    public required int StepsResumed { get; init; }

    public required int StepsFailed { get; init; }
    public required int StepsSkipped { get; init; }
    public required TimeSpan Duration { get; init; }
    public IReadOnlyList<string> Errors { get; init; } = [];

    /// <summary>Set when <see cref="Outcome"/> is <see cref="RunOutcome.Failed"/>.</summary>
    public string? FailureReason { get; init; }
}

/// <summary>Which edge of a step's lifecycle a progress report describes.</summary>
public enum StepPhase
{
    /// <summary>The step is about to run.</summary>
    Started,

    /// <summary>The step reached a terminal state; <see cref="EngineProgress.State"/>
    /// says which.</summary>
    Finished,

    /// <summary>The step was already done in a previous run and was skipped.</summary>
    AlreadyDone,
}

/// <summary>
/// Emitted twice per executed step — once on <see cref="StepPhase.Started"/>,
/// once on <see cref="StepPhase.Finished"/> — and once for a step skipped by
/// resume. Carrying the outcome here (rather than only persisting it) is what
/// lets a UI render a live per-step grid without polling the step store.
/// </summary>
public sealed record EngineProgress
{
    public required int StepIndex { get; init; }
    public required int TotalSteps { get; init; }
    public required string CurrentTitle { get; init; }
    public required MigrationStepKind Kind { get; init; }
    public required StepPhase Phase { get; init; }

    /// <summary>Step identity within its kind; pairs with <see cref="Kind"/> to
    /// address the row a UI should update.</summary>
    public string StepKey { get; init; } = "";

    /// <summary>Terminal state; meaningful on <see cref="StepPhase.Finished"/>
    /// and <see cref="StepPhase.AlreadyDone"/>.</summary>
    public MigrationStepState State { get; init; } = MigrationStepState.Running;

    /// <summary>Human-readable one-liner from the step body.</summary>
    public string? Summary { get; init; }

    public string? Error { get; init; }

    /// <summary>Structured counts from the step body, when it produced any.</summary>
    public string? CountsJson { get; init; }

    public TimeSpan? Duration { get; init; }

    /// <summary>Execution attempt, counting across resumes. &gt; 1 means retried.</summary>
    public int Attempts { get; init; }

    /// <summary>True while replaying an already-completed step (fast path).</summary>
    public bool Resumed => Phase == StepPhase.AlreadyDone;

    /// <summary>Steps fully behind us, so a finished step counts as done.</summary>
    public double PercentComplete => TotalSteps > 0
        ? (double)(Phase == StepPhase.Started ? StepIndex : StepIndex + 1) / TotalSteps
        : 0;
}

public interface IMigrationEngine
{
    /// <summary>
    /// Runs a plan to completion, resuming automatically: steps already marked
    /// <see cref="MigrationStepState.Completed"/> for this job are skipped rather
    /// than re-executed. A first run and a resume are the same call — there is no
    /// separate ResumeAsync, because "resume" is just "run the plan again".
    /// </summary>
    /// <param name="log">Sink for the user-visible run log. Handed to every step
    /// body through <see cref="StepContext.Log"/> so steps report in the same
    /// feed the ViewModel already shows, instead of inventing their own.</param>
    Task<MigrationRunReport> RunAsync(
        Job job,
        IReadOnlyList<PlannedStep> plan,
        IProgress<EngineProgress>? progress,
        Action<string>? log,
        CancellationToken cancellationToken);

    /// <summary>
    /// Asks a running job to stop cleanly at the next step boundary. Cooperative
    /// by design: the current step finishes rather than being torn down, so the
    /// target is never left half-written by an abort we control.
    /// </summary>
    void RequestPause(Guid jobId);

    /// <summary>True when a pause has been requested and not yet consumed.</summary>
    bool IsPauseRequested(Guid jobId);

    /// <summary>Persisted plan of a job, for the UI and the history view.</summary>
    Task<IReadOnlyList<MigrationStep>> GetStepsAsync(Guid jobId, CancellationToken cancellationToken);

    /// <summary>
    /// True when the job has at least one step left to do AND at least one step
    /// already done — i.e. resuming would actually save work. Drives whether the
    /// UI offers "Reprendre".
    /// </summary>
    Task<bool> CanResumeAsync(Guid jobId, CancellationToken cancellationToken);

    /// <summary>Clears the persisted plan so the next run starts from zero.</summary>
    Task ResetAsync(Guid jobId, CancellationToken cancellationToken);
}
