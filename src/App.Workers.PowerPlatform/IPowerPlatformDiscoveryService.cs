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
    /// List every SharePoint list / library on the given site, via SP REST.
    /// Auth goes through the PnPContextProvider — same path the migration
    /// tool uses — so the user's app registration credentials apply. The
    /// site is identified by a <see cref="LINKK.Domain.TenantConnection"/>
    /// because the SP REST path needs the TenantId + AppClientId to issue
    /// a usable bearer token; we can't derive those from the URL alone in
    /// tenants where the default first-party app lacks SP delegated
    /// permissions (which is most enterprise tenants).
    /// </summary>
    Task<IReadOnlyList<SharePointListSummary>> ListSiteListsAsync(LINKK.Domain.TenantConnection connection, CancellationToken cancellationToken);

    /// <summary>
    /// Download the raw .msapp bytes of a canvas app (including Power Apps
    /// customized SharePoint list forms, which are <c>appType=FormApp</c>
    /// canvas apps). Walks the Power Apps app metadata to find the
    /// <c>documentUri</c> on a private blob storage endpoint, then issues
    /// a bearer-auth GET to pull the bytes.
    ///
    /// Used by the form-migration pipeline: source export → msapp rewrite
    /// → target publish. The returned bytes are an opaque zip whose
    /// internals are handled by <see cref="IMsappRewriter"/>.
    /// </summary>
    /// <param name="environment">Owning Power Platform environment.</param>
    /// <param name="appId">Canvas app GUID (the value in
    /// <see cref="CustomFormBinding.AppId"/> for form-apps).</param>
    Task<byte[]> ExportCanvasAppMsappAsync(
        PowerPlatformEnvironment environment,
        string appId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Publish a rewritten .msapp blob as a new canvas app on the target
    /// environment. Three steps under the hood:
    ///   1. POST generateResourceStorage → get a SAS-style upload URL
    ///   2. PUT msappBytes to the upload URL
    ///   3. PUT /providers/Microsoft.PowerApps/apps/{newGuid} with a
    ///      body referencing the uploaded blob → creates the app
    /// Returns the new app's GUID so the caller can re-link it to the
    /// target SharePoint list via <see cref="ICustomFormMigrator"/>.
    /// </summary>
    /// <param name="environment">Target Power Platform environment.</param>
    /// <param name="displayName">Display name for the new app (typically
    /// "{target list name} — Form").</param>
    /// <param name="msappBytes">Rewritten .msapp content produced by
    /// <see cref="IMsappRewriter"/>.</param>
    Task<string> PublishCanvasAppAsync(
        PowerPlatformEnvironment environment,
        string displayName,
        byte[] msappBytes,
        CancellationToken cancellationToken);

    /// <summary>
    /// Export a Canvas App as a Power Apps "package" zip (the format used
    /// by make.powerapps.com's Export button). This is the SAME zip
    /// shape that <see cref="ImportCanvasAppPackageAsync"/> consumes —
    /// round-tripping a form-app via export + rewrite + import is the
    /// path Microsoft's UI uses internally.
    ///
    /// Endpoint:
    /// <code>
    /// POST /providers/Microsoft.PowerApps/environments/{envId}/exportPackage
    /// </code>
    /// Body lists resourceIds + creator/displayName. Response returns
    /// a status link to poll; the result has a sharedAccessSignature
    /// pointing at the produced zip in Azure Blob storage.
    /// </summary>
    Task<byte[]> ExportCanvasAppPackageAsync(
        PowerPlatformEnvironment environment,
        string appId,
        string packageDisplayName,
        CancellationToken cancellationToken);

    /// <summary>
    /// Import a Canvas App package zip (same shape as
    /// <see cref="ExportCanvasAppPackageAsync"/> output) into the target
    /// environment. Returns the new app's GUID once the import succeeds.
    ///
    /// Flow:
    ///   1. POST generateResourceStorage → SAS URL for upload
    ///   2. PUT zip bytes to the SAS URL
    ///   3. POST importPackage with the uploaded URL — async, returns
    ///      a status link
    ///   4. Poll the status until "Succeeded" or "Failed"
    ///   5. Extract the new app id from the resources block
    /// </summary>
    Task<string> ImportCanvasAppPackageAsync(
        PowerPlatformEnvironment environment,
        byte[] packageZip,
        string targetDisplayName,
        CancellationToken cancellationToken);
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
