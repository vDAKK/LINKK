namespace LINKK.Application.Jobs.Engine;

/// <summary>
/// The unit of resumable work. One step == one call into an existing copy
/// service that is atomic enough to re-run from scratch without corrupting the
/// target: a site-level phase (columns, content types, groups, branding…) or a
/// single list copy.
///
/// Deliberately NOT <see cref="LINKK.Domain.ArtifactKind"/>: that enum models
/// migrated OBJECTS (Item, File, Page…) for the artifact-level DAG. Steps model
/// PHASES of a run. Conflating them would force phases like SiteBranding into
/// an artifact taxonomy where they don't belong.
/// </summary>
public enum MigrationStepKind
{
    SiteColumns,
    SiteContentTypes,
    SiteGroups,
    SiteNavigation,
    ModernPages,
    SubSites,
    SiteBranding,
    ListCopy,
    SitePermissions,
    ListPermissions,
    ItemPermissions,

    /// <summary>Power Apps customized form migrate/strip, per list.</summary>
    CustomForm,
}

public enum MigrationStepState
{
    /// <summary>Never run, or interrupted and reset for retry.</summary>
    Pending,

    /// <summary>Started but not finished. On a crash the row stays Running —
    /// the engine treats that as retryable on the next resume.</summary>
    Running,

    Completed,

    /// <summary>Ran and failed. Retried on resume (steps are re-runnable).</summary>
    Failed,

    /// <summary>Intentionally not run (toggle off, empty scope). Not retried.</summary>
    Skipped,
}

/// <summary>
/// A persisted step. Identity is <c>(JobId, Kind, Key)</c> — NOT <see cref="Id"/>,
/// which is regenerated freely. That triple is what lets a rebuilt plan re-attach
/// to the rows written by a previous run, which is the whole basis of resume.
/// </summary>
public sealed record MigrationStep
{
    public required Guid Id { get; init; }
    public required Guid JobId { get; init; }
    public required MigrationStepKind Kind { get; init; }

    /// <summary>
    /// Stable identity WITHIN a (job, kind). Empty for singleton phases
    /// ("there is one SiteColumns step per job"); the source list GUID for
    /// per-list steps. Must be derived from the source, never from a counter
    /// or a timestamp — a plan rebuilt after a restart has to produce the
    /// exact same keys or resume degrades into a full re-run.
    /// </summary>
    public required string Key { get; init; }

    /// <summary>Human-readable label for the log and the UI.</summary>
    public required string Title { get; init; }

    /// <summary>Position in the plan. Persisted so the history view can replay
    /// the run in order even after the plan is gone.</summary>
    public required int Order { get; init; }

    public MigrationStepState State { get; init; } = MigrationStepState.Pending;

    /// <summary>Incremented on every execution attempt, across resumes.</summary>
    public int Attempts { get; init; }

    public string? LastError { get; init; }

    /// <summary>Free-form per-step result summary (counts) for the history view.</summary>
    public string? SummaryJson { get; init; }

    /// <summary>Step inputs, persisted for diagnostics — what scope this step ran with.</summary>
    public string? PayloadJson { get; init; }

    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
}
