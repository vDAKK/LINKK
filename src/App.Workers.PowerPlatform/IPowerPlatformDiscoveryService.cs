namespace LINKK.Workers.PowerPlatform;

/// <summary>
/// Read-only discovery surface for Power Platform. POC scope — three calls
/// validate the auth + control-plane + Dataverse path end-to-end:
///   - <see cref="ListEnvironmentsAsync"/> via BAP API
///   - <see cref="ListSolutionsAsync"/> via Dataverse Web API
///   - <see cref="ExportSolutionAsync"/> returning the raw .zip
/// Later phases (parse + UI + cross-env import) build on this.
/// </summary>
public interface IPowerPlatformDiscoveryService
{
    Task<IReadOnlyList<PowerPlatformEnvironment>> ListEnvironmentsAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<PowerPlatformSolution>> ListSolutionsAsync(PowerPlatformEnvironment environment, CancellationToken cancellationToken);
    /// <summary>
    /// Synchronous solution export — returns the .zip bytes. Uses the
    /// Dataverse <c>ExportSolution</c> Web API action (not the async one
    /// for the POC; we can swap to ExportSolutionAsync + polling once
    /// we move past small solutions).
    /// </summary>
    Task<byte[]> ExportSolutionAsync(PowerPlatformEnvironment environment, string solutionUniqueName, bool managed, CancellationToken cancellationToken);

    /// <summary>
    /// Asynchronous solution import. Dataverse exposes
    /// <c>ImportSolutionAsync</c> which returns an ImportJobId immediately;
    /// caller polls <see cref="GetImportStatusAsync"/> until it completes.
    /// Solutions of any non-trivial size will time out a synchronous import,
    /// so we use the async variant from day one. Connection references in
    /// the zip won't auto-rebind — the user has to do that in the target
    /// env's "Solutions" UI after import (or via SetupConnectionReferencesAsync,
    /// future iteration).
    /// </summary>
    /// <summary>
    /// Start an async solution import. <paramref name="connectionReferenceBindings"/>
    /// maps each connection reference's logical name to the target-env
    /// connection id the user picked in the UI — Dataverse uses these to
    /// pre-bind on import so the user doesn't have to do it manually in
    /// Power Apps afterwards. <paramref name="environmentVariableValues"/>
    /// works the same way for env variables: each entry maps a schema name
    /// to the value the user typed in the target column. Pass <c>null</c>
    /// for either to skip that override pass.
    /// </summary>
    Task<Guid> StartImportSolutionAsync(PowerPlatformEnvironment environment, byte[] zip, bool overwriteUnmanagedCustomizations, bool publishWorkflows, IReadOnlyDictionary<string, string>? connectionReferenceBindings, IReadOnlyDictionary<string, string>? environmentVariableValues, CancellationToken cancellationToken);

    /// <summary>
    /// Polls Dataverse for an import job's status. Returns a 0-100 progress
    /// value and a completion flag. The full job XML (with detailed errors)
    /// is available via <see cref="ImportProgress.Data"/> for diagnostics
    /// when the import fails.
    /// </summary>
    Task<ImportProgress> GetImportStatusAsync(PowerPlatformEnvironment environment, Guid importJobId, CancellationToken cancellationToken);

    /// <summary>
    /// List the connections available in <paramref name="environment"/>
    /// for the given connector (e.g. <c>shared_sharepointonline</c>). Used
    /// to populate the per-connection-reference picker so the user can
    /// rebind without leaving LINKK. Connections that need re-auth (status
    /// = "Connected" but expired) are still surfaced — the import will
    /// validate them.
    /// </summary>
    Task<IReadOnlyList<PowerPlatformConnection>> ListConnectionsAsync(PowerPlatformEnvironment environment, string connectorName, CancellationToken cancellationToken);

    /// <summary>
    /// Pull the per-environment values stored against each env variable
    /// definition. The solution zip never carries DataSource defaults (by
    /// design — they're env-specific), so the only way to surface "what is
    /// it currently set to in the source env?" is to query Dataverse here.
    /// Returned dict keys = env variable schema names; values = JSON string
    /// the user can use as a starting point when filling the target.
    /// </summary>
    Task<IReadOnlyDictionary<string, string>> GetEnvironmentVariableValuesAsync(PowerPlatformEnvironment environment, CancellationToken cancellationToken);

    /// <summary>
    /// List every SharePoint list / library on the given site, via Microsoft
    /// Graph. Used by the env-var picker UI: when the user posts a target
    /// site URL on a Site variable, we look up the corresponding lists so
    /// dependent List variables can offer a dropdown instead of asking for
    /// a raw GUID. Returns an empty list on any error (no auth, no access,
    /// invalid URL) — the UI falls back to manual typing.
    /// </summary>
    Task<IReadOnlyList<SharePointListSummary>> ListSiteListsAsync(string siteUrl, CancellationToken cancellationToken);
}

/// <summary>
/// One SharePoint list / library exposed by Graph. <see cref="Id"/> is the
/// list GUID (the form Power Platform DataSource JSON expects);
/// <see cref="WebTemplate"/> tells generic lists ("genericList") apart from
/// document libraries ("documentLibrary") so the picker can pre-filter.
/// </summary>
public sealed record SharePointListSummary(string Id, string DisplayName, string? WebTemplate);

/// <summary>
/// One connection available on a Power Platform environment for a given
/// connector. The pair (<see cref="Id"/>, <see cref="ConnectorName"/>) is
/// what we send back to Dataverse via ImportSolution's ComponentParameters
/// to rebind a connection reference.
/// </summary>
public sealed record PowerPlatformConnection(
    string Id,
    string DisplayName,
    string ConnectorName,
    string? Status);

/// <summary>
/// One import-job poll result. <see cref="Progress"/> is 0-100;
/// <see cref="Completed"/> flips to true once Dataverse marks the
/// asyncoperation as Succeeded or Failed. <see cref="Data"/> is the
/// raw import-job XML payload for error diagnostics.
/// </summary>
public sealed record ImportProgress(double Progress, bool Completed, bool Succeeded, string? Data);

/// <summary>
/// One Power Platform environment — projection of the BAP envelope. We keep
/// the minimum needed to drive Dataverse calls and surface the picker UI.
/// </summary>
public sealed record PowerPlatformEnvironment(
    string Id,
    string DisplayName,
    string? DataverseUrl,
    bool IsDefault,
    string? Region);

public sealed record PowerPlatformSolution(
    string UniqueName,
    string FriendlyName,
    string Version,
    bool IsManaged,
    bool IsVisible);
