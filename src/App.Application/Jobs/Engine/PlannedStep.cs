using LINKK.Domain;

namespace LINKK.Application.Jobs.Engine;

public enum StepStatus
{
    Completed,
    Skipped,
    Failed,
}

/// <summary>What a step reports back. Counts stay opaque (JSON) so the engine
/// never needs to know what a "site column" or a "list item" is.</summary>
public sealed record StepOutcome
{
    public required StepStatus Status { get; init; }

    /// <summary>One-line result for the run log, already formatted for the user.</summary>
    public string? Summary { get; init; }

    public string? Error { get; init; }

    /// <summary>Structured counts for the history view.</summary>
    public string? CountsJson { get; init; }

    public static StepOutcome Ok(string? summary = null, string? countsJson = null) =>
        new() { Status = StepStatus.Completed, Summary = summary, CountsJson = countsJson };

    public static StepOutcome Skip(string? summary = null) =>
        new() { Status = StepStatus.Skipped, Summary = summary };

    public static StepOutcome Fail(string error, string? summary = null) =>
        new() { Status = StepStatus.Failed, Error = error, Summary = summary };
}

/// <summary>Everything a step body needs to do its work.</summary>
public sealed record StepContext
{
    public required Job Job { get; init; }
    public required MigrationStep Step { get; init; }

    /// <summary>Attempt number for THIS execution (1-based, counts across resumes).
    /// Lets a step body behave differently on retry — e.g. skip an expensive
    /// pre-check it already passed.</summary>
    public required int Attempt { get; init; }

    /// <summary>Appends a line to the user-visible run log.</summary>
    public required Action<string> Log { get; init; }

    public required CancellationToken CancellationToken { get; init; }
}

/// <summary>
/// A step as declared by the caller, before it is persisted. Carries the
/// delegate that actually does the work, which is why the plan is rebuilt on
/// every run rather than loaded from the database: a <see cref="Func{T, TResult}"/>
/// can't be serialized. Resume works because the plan is DETERMINISTIC — the
/// same job + same selection produces the same <see cref="Key"/>s, and the
/// engine re-attaches them to the persisted rows.
/// </summary>
public sealed record PlannedStep
{
    public required MigrationStepKind Kind { get; init; }

    /// <summary>See <see cref="MigrationStep.Key"/>. Must be deterministic.</summary>
    public string Key { get; init; } = "";

    public required string Title { get; init; }

    public string? PayloadJson { get; init; }

    /// <summary>
    /// When true (the default) a failing step is recorded and the run moves on.
    /// This mirrors today's behaviour: every site-level phase in the ViewModel is
    /// wrapped in its own try/catch precisely so a missing site column doesn't
    /// abort a 9000-item migration. Set false for steps whose failure makes the
    /// rest of the run meaningless.
    /// </summary>
    public bool ContinueOnError { get; init; } = true;

    public required Func<StepContext, Task<StepOutcome>> ExecuteAsync { get; init; }
}
