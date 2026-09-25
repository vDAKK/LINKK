namespace LINKK.Application.Jobs.Engine;

/// <summary>
/// Persistence for the resumable plan. Kept OUT of <see cref="IJobStore"/> on
/// purpose: that interface is implemented by test fakes across several test
/// projects, and widening it would break them all for a concern they don't use.
/// </summary>
public interface IMigrationStepStore
{
    /// <summary>All steps of a job, in <see cref="MigrationStep.Order"/> order.</summary>
    Task<IReadOnlyList<MigrationStep>> GetStepsAsync(Guid jobId, CancellationToken cancellationToken);

    /// <summary>Upsert on <c>(JobId, Kind, Key)</c> — not on Id.</summary>
    Task SaveStepAsync(MigrationStep step, CancellationToken cancellationToken);

    /// <summary>Drops every step of a job, for an explicit "restart from zero".</summary>
    Task DeleteStepsAsync(Guid jobId, CancellationToken cancellationToken);
}
