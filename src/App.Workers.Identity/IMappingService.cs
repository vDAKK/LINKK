using LINKK.Domain;

namespace LINKK.Workers.Identity;

public interface IMappingService
{
    /// <summary>
    /// Scans a single source list for unique User/UserMulti principals and persists them
    /// as Mapping rows under the job. Existing mappings (same job + sourceKey) are kept.
    /// Returns the count of new mappings created.
    /// </summary>
    Task<int> ScanListPrincipalsAsync(Job job, Guid sourceListId, CancellationToken cancellationToken);

    /// <summary>
    /// Tries to auto-resolve every Unresolved mapping on the job by calling EnsureUserAsync
    /// on the target tenant. Returns the count of mappings newly resolved.
    /// </summary>
    Task<int> AutoResolveAsync(Job job, CancellationToken cancellationToken);

    /// <summary>
    /// Look up a single mapping by source key — used by the list copy service when copying
    /// a User field value, to know which target principal to ensure.
    /// </summary>
    Task<Mapping?> ResolveAsync(Guid jobId, MappingType type, string sourceKey, CancellationToken cancellationToken);

    Task<IReadOnlyList<Mapping>> GetMappingsAsync(Guid jobId, MappingType? type, CancellationToken cancellationToken);

    Task SetTargetAsync(Guid mappingId, string? targetKey, MappingStatus status, CancellationToken cancellationToken);

    /// <summary>Serialise all of the job's mappings to CSV (Type,SourceKey,SourceDisplay,TargetKey,Status).</summary>
    Task<string> ExportCsvAsync(Guid jobId, CancellationToken cancellationToken);

    /// <summary>Upsert mappings from CSV by (Type, SourceKey). Rows with a target become Manual.</summary>
    Task<MappingImportResult> ImportCsvAsync(Guid jobId, string csv, CancellationToken cancellationToken);
}

public sealed record MappingImportResult(int Imported, int Skipped, IReadOnlyList<string> Errors);
