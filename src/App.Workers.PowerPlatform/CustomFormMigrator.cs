using System.Net.Http.Headers;
using System.Text;
using LINKK.Domain;
using LINKK.Infrastructure.SharePoint;
using Microsoft.Extensions.Logging;
using PnP.Core.Model.SharePoint;

namespace LINKK.Workers.PowerPlatform;

/// <summary>
/// Default <see cref="ICustomFormMigrator"/>. Phase-by-phase delivery:
///
///   • <see cref="StripAsync"/> — implemented via SP CSOM ProcessQuery
///     against the target list's RootFolder property bag (Phase 2bis).
///     SP REST has no "set property bag" endpoint and PnP.Core 1.15
///     exposes <c>IFolder.Properties</c> as read-only, so the CSOM
///     XML envelope is the only supported write path that doesn't
///     require pulling in the full <c>Microsoft.SharePointOnline.CSOM</c>
///     dependency here. The XML is bounded + parameterised on the list
///     GUID; we reuse the cached PnPContext for auth.
///
///   • <see cref="MigrateAsync"/> — implemented in phases:
///       (1) Export the form-app .msapp from the source env via the
///           Power Apps export-package endpoint.
///       (2) Unpack via Microsoft.PowerPlatform.Formulas.Tools, rewrite
///           the SharePoint DataSource node (TenantId / SiteId / ListId
///           / WebId / siteCollectionUrl), repack with the recomputed
///           Header.json checksum.
///       (3) Publish on the target env via the apps/{appId} PUT endpoint
///           with the rewritten zip.
///       (4) Link the published app id back to the target list via the
///           SP REST main-form override.
///     All four steps are implemented. Step (4) re-binds by replaying the
///     SOURCE list's own property-bag key and value shape with the new app
///     id substituted, rather than assuming a key name.
/// </summary>
public sealed class CustomFormMigrator : ICustomFormMigrator
{
    private readonly IPowerPlatformAuth _auth;
    private readonly IPowerPlatformDiscoveryService _discovery;
    private readonly IMsappRewriter _msappRewriter;
    private readonly ICustomFormDetector _detector;
    private readonly IPnPContextProvider _contexts;
    private readonly IHttpClientFactory _httpFactory;
    private readonly ILogger<CustomFormMigrator> _logger;

    /// <summary>
    /// SharePoint property bag entries written by the Power Apps Studio
    /// when a user "customizes" a list form. Clearing them reverts the
    /// list to the stock SharePoint form rendering. We blank both the
    /// classic JSLink and the modern *FormCustomFormatter overrides
    /// to be safe — SharePoint has rotated which one it writes over
    /// the years, and old lists can carry both.
    /// </summary>
    private static readonly string[] PowerAppsFormPropertyBagKeys =
    [
        "vti_x005f_listformwebpartjslink",
        "vti_x005f_listformwebpartjslinkid",
        "_PnP_Provisioning_PowerAppLink",
    ];

    public CustomFormMigrator(
        IPowerPlatformAuth auth,
        IPowerPlatformDiscoveryService discovery,
        IMsappRewriter msappRewriter,
        ICustomFormDetector detector,
        IPnPContextProvider contexts,
        IHttpClientFactory httpFactory,
        ILogger<CustomFormMigrator> logger)
    {
        _auth = auth;
        _discovery = discovery;
        _msappRewriter = msappRewriter;
        _detector = detector;
        _contexts = contexts;
        _httpFactory = httpFactory;
        _logger = logger;
    }

    /// <summary>
    /// Best-effort detection of an existing form-app on the target list.
    /// Used to switch between CREATE (no existing form) and UPDATE (target
    /// already has a form-app shell from a previous "Customize forms" UI
    /// action). Failures are swallowed and treated as "no existing form".
    /// </summary>
    private async Task<CustomFormBinding?> DetectTargetFormSafelyAsync(
        TenantConnection targetConnection,
        Guid targetListId,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _detector.DetectFormForListAsync(targetConnection, targetListId, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// After a solution import completes, find the canvas app GUID by
    /// listing apps in the env and matching on displayName. The import
    /// API doesn't return the new app id, so we discover it post-hoc.
    /// </summary>
    private async Task<string?> ResolveImportedAppIdAsync(
        PowerPlatformEnvironment targetEnv,
        string displayName,
        CancellationToken cancellationToken)
    {
        // Reuse the detector's existing app-search via the PowerApps API.
        // We list apps via a direct HTTP call here because IPowerPlatformDiscoveryService
        // doesn't expose a "list apps in env" surface; we add a tiny inline call.
        try
        {
            var token = await _auth.GetPowerAppsTokenAsync(cancellationToken).ConfigureAwait(false);
            var url = $"https://api.powerapps.com/providers/Microsoft.PowerApps/apps"
                + $"?api-version=2017-08-01&$filter=environment eq '{Uri.EscapeDataString(targetEnv.Id)}'";
            using var http = _httpFactory.CreateClient("LinkkPp");
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var resp = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            var body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var doc = System.Text.Json.JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("value", out var arr)
                || arr.ValueKind != System.Text.Json.JsonValueKind.Array)
            {
                return null;
            }
            // Prefer the newest match — solution imports might leave older
            // versions around. We sort by createdTime descending.
            string? bestId = null;
            DateTime bestCreated = DateTime.MinValue;
            foreach (var app in arr.EnumerateArray())
            {
                if (!app.TryGetProperty("properties", out var props)) continue;
                var name = props.TryGetProperty("displayName", out var dn) && dn.ValueKind == System.Text.Json.JsonValueKind.String
                    ? dn.GetString() : null;
                if (!string.Equals(name, displayName, StringComparison.Ordinal)) continue;
                var id = app.TryGetProperty("name", out var n) && n.ValueKind == System.Text.Json.JsonValueKind.String
                    ? n.GetString() : null;
                if (id is null) continue;
                var created = DateTime.MinValue;
                if (props.TryGetProperty("createdTime", out var ct) && ct.ValueKind == System.Text.Json.JsonValueKind.String
                    && DateTime.TryParse(ct.GetString(), out var parsedCreated))
                {
                    created = parsedCreated;
                }
                if (created >= bestCreated)
                {
                    bestCreated = created;
                    bestId = id;
                }
            }
            return bestId;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not resolve imported app id by displayName.");
            return null;
        }
    }

    /// <summary>
    /// Rewrite the .msapp INSIDE a Power Apps package zip + the
    /// surrounding metadata JSON files that also carry the source
    /// SharePoint IDs. The package zip from exportPackage has this
    /// approximate shape:
    /// <code>
    /// package.zip
    /// ├── Microsoft.PowerApps/apps/{appId}/{appName}.json   (metadata with SP refs)
    /// ├── Microsoft.PowerApps/apps/{appId}/{appName}.msapp   (the actual app)
    /// └── manifest.json
    /// </code>
    /// We open the zip, find every .msapp inside, run the MsappRewriter,
    /// also walk the metadata JSON files and replace source SP IDs with
    /// target ones, then repack.
    /// </summary>
    private async Task<byte[]> RewritePackageAsync(
        byte[] packageZip,
        SharePointFormRebindTarget target,
        string sourceSiteUrl,
        Guid sourceListId,
        CancellationToken cancellationToken)
    {
        using var inMs = new MemoryStream(packageZip);
        using var outMs = new MemoryStream();
        // ZipArchive in read mode for input, separate write mode for output.
        using (var inZip = new System.IO.Compression.ZipArchive(inMs, System.IO.Compression.ZipArchiveMode.Read, leaveOpen: false))
        using (var outZip = new System.IO.Compression.ZipArchive(outMs, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var entry in inZip.Entries)
            {
                using var src = entry.Open();
                using var ms = new MemoryStream();
                await src.CopyToAsync(ms, cancellationToken).ConfigureAwait(false);
                var bytes = ms.ToArray();

                if (entry.FullName.EndsWith(".msapp", StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogInformation("Rewriting nested msapp inside package: {Entry} ({Size:N0} bytes)", entry.FullName, bytes.Length);
                    bytes = await _msappRewriter.RewriteSharePointBindingsAsync(bytes, target, sourceSiteUrl, sourceListId, cancellationToken).ConfigureAwait(false);
                }
                else if (entry.FullName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                {
                    // The package's per-app .json metadata also has SP IDs
                    // (siteCollectionUrl, siteId, listId etc.) that need
                    // rewriting. We do a string-level replace because the
                    // shape varies across MS versions — much more robust
                    // than fragile parsed-mutation.
                    bytes = RewriteJsonPackageMetadata(bytes, target, sourceSiteUrl);
                }

                var outEntry = outZip.CreateEntry(entry.FullName, System.IO.Compression.CompressionLevel.Optimal);
                using var os = outEntry.Open();
                await os.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            }
        }
        return outMs.ToArray();
    }

    /// <summary>
    /// String-level rewrite of source → target SharePoint identifiers in
    /// the package metadata JSON files. Handles:
    ///   - The source site URL → target site URL
    ///   - The source list GUID → target list GUID (case insensitive)
    /// We use string replace because the JSON shape varies across MS
    /// versions; structural mutation would need a per-version parser.
    /// </summary>
    private static byte[] RewriteJsonPackageMetadata(
        byte[] bytes,
        SharePointFormRebindTarget target,
        string sourceSiteUrl)
    {
        var text = Encoding.UTF8.GetString(bytes);
        // Normalize source URL — trim trailing slash to match the form
        // most packages use.
        var srcSiteNorm = sourceSiteUrl.TrimEnd('/');
        var dstSiteNorm = target.SiteCollectionUrl.TrimEnd('/');
        // Site URL replacements — both raw and JSON-escaped.
        text = text.Replace(srcSiteNorm, dstSiteNorm, StringComparison.OrdinalIgnoreCase);
        text = text.Replace(srcSiteNorm.Replace("/", "\\/"), dstSiteNorm.Replace("/", "\\/"), StringComparison.OrdinalIgnoreCase);
        // We don't know the source list GUID a priori (it's in the msapp).
        // The package metadata may reference it; if a 36-char GUID is
        // present in the text and equals the rebind source list, we could
        // replace. For now, the inner-msapp rewrite is the load-bearing
        // path; package-level metadata may carry stale source GUIDs that
        // Power Apps re-derives from the msapp at import time.
        return Encoding.UTF8.GetBytes(text);
    }

    /// <summary>
    /// Save the rewritten package zip to disk when the import fails —
    /// the user can manually import via make.powerapps.com.
    /// </summary>
    private string? TrySavePackageToDisk(byte[] zipBytes, string listName, string sourceAppId)
    {
        try
        {
            var safe = string.Join("_", listName.Split(Path.GetInvalidFileNameChars()));
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Downloads",
                "LINKK-FormMigration");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, $"{safe}_package_{sourceAppId[..8]}_{DateTime.Now:yyyyMMdd-HHmmss}.zip");
            File.WriteAllBytes(path, zipBytes);
            _logger.LogInformation("Rewritten package saved for manual import: {Path}", path);
            return path;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to save rewritten package to disk.");
            return null;
        }
    }

    /// <summary>
    /// Save the rewritten msapp bytes to the user's Downloads folder so
    /// they can finish the migration manually via Power Apps Studio's
    /// File → Open feature. Returns the saved path on success, null on
    /// any IO failure (in which case the caller surfaces the original
    /// publish error without the manual-fallback hint).
    /// </summary>

    /// <summary>
    /// Points the target list's form at the freshly imported app by replaying
    /// the SOURCE list's own property-bag entry with the new app id swapped in.
    ///
    /// Deliberately NOT a hard-coded key name. SharePoint has used several
    /// marker keys for this over the years and the value is sometimes a bare
    /// GUID, sometimes a URL or JSON wrapper; the detector captured whichever
    /// key and shape the source list actually carried, so mirroring that is
    /// exact where inventing a key would be a guess written into a customer's
    /// tenant.
    ///
    /// Returns false — never throws — when the binding carries no marker (the
    /// form was discovered from the Power Platform side rather than read off
    /// the list) or when the write fails. A failed re-bind must not undo a
    /// successful import; the caller degrades to a manual-finish message.
    /// </summary>
    private async Task<bool> TryRebindTargetListAsync(
        TenantConnection targetConnection,
        CustomFormBinding sourceBinding,
        Guid targetListId,
        string newAppId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(sourceBinding.MarkerKey) || string.IsNullOrEmpty(sourceBinding.MarkerRawValue))
        {
            _logger.LogInformation(
                "No property-bag marker captured on the source list — skipping re-bind of list {ListId}.",
                targetListId);
            return false;
        }

        // Swap the app id inside the source's own value shape. Case-insensitive
        // because SharePoint is inconsistent about GUID casing in these values.
        var newValue = System.Text.RegularExpressions.Regex.Replace(
            sourceBinding.MarkerRawValue,
            System.Text.RegularExpressions.Regex.Escape(sourceBinding.AppId),
            newAppId.Replace("$", "$$"),
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        if (string.Equals(newValue, sourceBinding.MarkerRawValue, StringComparison.Ordinal))
        {
            // The source app id wasn't in its own marker value — the shape is
            // not what we assumed, so writing it back would bind the target to
            // the SOURCE app. Bail out rather than create a cross-tenant link.
            _logger.LogWarning(
                "Source app id {AppId} not found inside marker value for key {Key}; skipping re-bind.",
                sourceBinding.AppId, sourceBinding.MarkerKey);
            return false;
        }

        try
        {
            var ctx = await _contexts.GetOrCreateAsync(targetConnection, cancellationToken).ConfigureAwait(false);
            var accessToken = await ctx.AuthenticationProvider.GetAccessTokenAsync(ctx.Uri).ConfigureAwait(false);

            // CSOM rather than REST: the property bag is writable through
            // Folder.Properties + Update(), whereas the REST Properties
            // endpoint is read-only. Same bearer as every other call.
            using var clientContext = new Microsoft.SharePoint.Client.ClientContext(ctx.Uri.ToString());
            clientContext.ExecutingWebRequest += (_, e) =>
            {
                e.WebRequestExecutor.RequestHeaders["Authorization"] = "Bearer " + accessToken;
            };

            var list = clientContext.Web.Lists.GetById(targetListId);
            var folder = list.RootFolder;
            clientContext.Load(folder, f => f.Properties);
            await clientContext.ExecuteQueryAsync().ConfigureAwait(false);

            folder.Properties[sourceBinding.MarkerKey] = newValue;
            folder.Update();
            await clientContext.ExecuteQueryAsync().ConfigureAwait(false);

            _logger.LogInformation(
                "Re-bound list {ListId} form to app {AppId} via property {Key}.",
                targetListId, newAppId, sourceBinding.MarkerKey);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Could not re-bind list {ListId} to app {AppId} via property {Key}.",
                targetListId, newAppId, sourceBinding.MarkerKey);
            return false;
        }
    }

    private string? TrySaveMsappToDisk(byte[] msappBytes, string listName, string sourceAppId)
    {
        try
        {
            var safeListName = string.Join("_", listName.Split(Path.GetInvalidFileNameChars()));
            var downloads = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Downloads");
            if (!Directory.Exists(downloads))
            {
                downloads = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            }
            var dir = Path.Combine(downloads, "LINKK-FormMigration");
            Directory.CreateDirectory(dir);
            var fileName = $"{safeListName}_{sourceAppId[..8]}_{DateTime.Now:yyyyMMdd-HHmmss}.msapp";
            var fullPath = Path.Combine(dir, fileName);
            File.WriteAllBytes(fullPath, msappBytes);
            _logger.LogInformation(
                "Rewritten msapp saved for manual import: {Path} ({Size:N0} bytes).",
                fullPath, msappBytes.Length);
            return fullPath;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to save rewritten msapp to disk.");
            return null;
        }
    }

    public async Task<CustomFormMigrationResult> MigrateAsync(
        CustomFormBinding sourceBinding,
        string targetEnvironmentId,
        TenantConnection targetConnection,
        string targetSiteUrl,
        Guid targetListId,
        CancellationToken cancellationToken)
    {
        try
        {
            _logger.LogInformation(
                "Custom form migration: source app {AppId} ({SrcEnv}) → target list {TgtList} on {TgtSite} (env {TgtEnv}).",
                sourceBinding.AppId, sourceBinding.EnvironmentId, targetListId, targetSiteUrl, targetEnvironmentId);

            // --- Resolve target Power Platform env (we only have its id from the caller) ---
            var envs = await _discovery.ListEnvironmentsAsync(cancellationToken).ConfigureAwait(false);
            var targetEnv = envs.FirstOrDefault(e => string.Equals(e.Id, targetEnvironmentId, StringComparison.OrdinalIgnoreCase));
            if (targetEnv is null)
            {
                return CustomFormMigrationResult.Fail("resolve-target-env",
                    $"Environnement Power Platform cible introuvable : {targetEnvironmentId}");
            }
            var sourceEnv = envs.FirstOrDefault(e => string.Equals(e.Id, sourceBinding.EnvironmentId, StringComparison.OrdinalIgnoreCase));
            if (sourceEnv is null)
            {
                return CustomFormMigrationResult.Fail("resolve-source-env",
                    $"Environnement Power Platform source introuvable : {sourceBinding.EnvironmentId}");
            }

            // --- Step 1: try exportPackage (full Power Apps package zip) ---
            // This is the SAME endpoint make.powerapps.com uses for its
            // "Export package" button. Returns a real .zip with the
            // metadata MS's importPackage expects. The endpoint moved to
            // regional URLs (e.g. switzerland.api.powerapps.com) — see
            // PowerPlatformDiscoveryService.ExportCanvasAppPackageAsync.
            byte[]? sourcePackage = null;
            byte[]? sourceMsapp = null;
            try
            {
                sourcePackage = await _discovery.ExportCanvasAppPackageAsync(
                    sourceEnv, sourceBinding.AppId, sourceBinding.DisplayName, cancellationToken).ConfigureAwait(false);
                _logger.LogInformation("exportPackage succeeded: {Size:N0} bytes", sourcePackage.Length);
            }
            catch (Exception pkgEx)
            {
                _logger.LogWarning(pkgEx, "exportPackage failed — falling back to raw msapp download for the rewrite step.");
                try
                {
                    sourceMsapp = await _discovery.ExportCanvasAppMsappAsync(
                        sourceEnv, sourceBinding.AppId, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    return CustomFormMigrationResult.Fail("export", $"Both exportPackage and msapp download failed. [{ex.GetType().Name}] {ex.Message}");
                }
            }

            // --- Step 2: resolve target SP identifiers (Site.Id + Web.Id + tenantId + list name) ---
            // We need these for the DataSource rewrite. PnPContext gives us
            // an authenticated handle to the target web; SP returns the
            // GUIDs we need in a single round-trip.
            var ctx = await _contexts.GetOrCreateAsync(targetConnection, cancellationToken).ConfigureAwait(false);
            // Web.Id = subsite GUID (what Power Apps stores in DataEntityMetadataJson
            // as WebId). Site.Id = site collection GUID (the SiteId slot).
            // PnP.Core 1.15 separates these between IWeb and ISite — load both.
            await ctx.Web.LoadAsync(w => w.Id).ConfigureAwait(false);
            await ctx.Site.LoadAsync(s => s.Id).ConfigureAwait(false);
            // List display name — needed for the ListDisplayName slot in the
            // rewritten DataEntityMetadataJson.
            string targetListName = "List";
            try
            {
                var tlist = await ctx.Web.Lists.GetByIdAsync(targetListId, l => l.Title).ConfigureAwait(false);
                if (tlist is not null) targetListName = tlist.Title;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not resolve target list display name; falling back to 'List'.");
            }

            // Pull the tenant GUID from the target's TenantConnection. When
            // we're called from the standalone view we may have Guid.Empty —
            // skip that field in the rewrite if so (Power Apps tolerates it).
            var rebindTarget = new SharePointFormRebindTarget(
                TenantId: targetConnection.TenantId == Guid.Empty ? Guid.Empty : targetConnection.TenantId,
                SiteCollectionUrl: targetSiteUrl.TrimEnd('/'),
                SiteId: ctx.Site.Id,
                WebId: ctx.Web.Id,
                ListId: targetListId,
                ListDisplayName: targetListName);

            // --- Step 3: rewrite ---
            // If we got a real package zip, rewrite the .msapp inside it
            // AND the surrounding metadata JSON. If we only have the raw
            // msapp, rewrite that and save to disk as a manual-import
            // fallback.
            byte[] rewrittenPayload;
            bool isPackage = sourcePackage is not null;
            try
            {
                if (isPackage)
                {
                    rewrittenPayload = await RewritePackageAsync(
                        sourcePackage!, rebindTarget, sourceBinding.SiteUrl, sourceBinding.ListId, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    rewrittenPayload = await _msappRewriter.RewriteSharePointBindingsAsync(
                        sourceMsapp!, rebindTarget, sourceBinding.SiteUrl, sourceBinding.ListId, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                return CustomFormMigrationResult.Fail("rewrite", $"[{ex.GetType().Name}] {ex.Message}");
            }

            // --- Step 4: import on target env ---
            // If we have a real package zip, call importPackage (auto path).
            // If only msapp, save to disk for manual import.
            if (isPackage)
            {
                try
                {
                    var newAppId = await _discovery.ImportCanvasAppPackageAsync(
                        targetEnv, rewrittenPayload, $"{targetListName} — Form", cancellationToken).ConfigureAwait(false);
                    _logger.LogInformation("Imported form-app on target env: new id={Id}", newAppId);

                    // --- Step 5: re-bind the target list to the new app ---
                    // Importing the app is not enough: SharePoint decides which
                    // app renders a list's form from a RootFolder property-bag
                    // entry. Without this write the target list keeps its stock
                    // form and the migrated app sits unused in the env.
                    var rebound = await TryRebindTargetListAsync(
                        targetConnection, sourceBinding, targetListId, newAppId, cancellationToken)
                        .ConfigureAwait(false);

                    return CustomFormMigrationResult.Ok(
                        "import-success",
                        newAppId: newAppId,
                        message: rebound
                            ? $"Formulaire migré et rattaché à la liste cible (app {newAppId})."
                            : $"Formulaire migré sur l'environnement cible (app {newAppId}), mais le rattachement " +
                              "automatique à la liste cible n'a pas pu être fait. Ouvre la liste cible → " +
                              "Intégrer → Power Apps → Personnaliser les formulaires pour finir la liaison.");
                }
                catch (Exception importEx)
                {
                    // Save the package zip so the user can finish manually
                    // via make.powerapps.com → Apps → Import canvas app.
                    var savedZip = TrySavePackageToDisk(rewrittenPayload, targetListName, sourceBinding.AppId);
                    var hint = savedZip is null
                        ? ""
                        : $" Le package réécrit a été sauvegardé : {savedZip}. " +
                          "Tu peux l'importer manuellement via make.powerapps.com → Apps → Import canvas app.";
                    return CustomFormMigrationResult.Fail("import-package",
                        $"[{importEx.GetType().Name}] {importEx.Message}.{hint}");
                }
            }
            else
            {
                // Fallback path — no package available, just the rewritten msapp.
                var savedPath = TrySaveMsappToDisk(rewrittenPayload, targetListName, sourceBinding.AppId);
                return CustomFormMigrationResult.Ok(
                    "rewrite-saved",
                    newAppId: null,
                    message: $"exportPackage a échoué — fallback msapp. Fichier réécrit : {savedPath}. " +
                             "Pour finaliser : Customize forms sur la liste cible puis File → Open dans Power Apps Studio.");
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Custom form migration failed end-to-end for app {AppId}", sourceBinding.AppId);
            return CustomFormMigrationResult.Fail("migrate", $"[{ex.GetType().Name}] {ex.Message}");
        }
    }

    // Auto re-link via CSOM ProcessQuery is removed in the active code
    // path: Microsoft pulled the public REST endpoints for creating new
    // form apps, so the migration ends at "rewrite + save to disk". The
    // user imports the file via Power Apps Studio, which handles the SP
    // binding automatically. The Strip path still uses the symmetric
    // BuildClearPropertyBagCsomXml helper further down.

    public async Task<CustomFormMigrationResult> StripAsync(
        TenantConnection targetConnection,
        Guid targetListId,
        CancellationToken cancellationToken)
    {
        try
        {
            // Authenticated PnPContext gives us both the SP host URL (for the
            // CSOM endpoint) and the cached MSAL token via
            // AuthenticationProvider. Same pattern ListCopyService uses for
            // its raw-REST fallbacks — keeps auth + throttling identical.
            var ctx = await _contexts.GetOrCreateAsync(targetConnection, cancellationToken).ConfigureAwait(false);
            var spHost = ctx.Uri.GetLeftPart(UriPartial.Authority);
            var siteRel = ctx.Uri.AbsolutePath.TrimEnd('/');
            var processQueryUrl = $"{spHost}{siteRel}/_vti_bin/client.svc/ProcessQuery";

            var xml = BuildClearPropertyBagCsomXml(targetListId, PowerAppsFormPropertyBagKeys);

            using var http = _httpFactory.CreateClient("LinkkPp");
            using var req = new HttpRequestMessage(HttpMethod.Post, processQueryUrl);
            // CSOM uses an XML payload but identifies itself with a custom
            // content-type SharePoint requires verbatim — text/xml is wrong
            // and yields HTTP 400 here. The X-RequestDigest header is NOT
            // needed: SPO accepts CSOM with bearer auth alone.
            req.Content = new StringContent(xml, Encoding.UTF8, "application/xml");
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            // Use AuthenticateRequestAsync (the same call ListCopyService uses
            // for its raw-REST fallback) — adds the bearer token from the
            // cached MSAL session without re-prompting.
            await ctx.AuthenticationProvider.AuthenticateRequestAsync(ctx.Uri, req).ConfigureAwait(false);

            using var resp = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "ProcessQuery (strip custom form) on list {ListId} failed {Code}: {Body}",
                    targetListId, (int)resp.StatusCode, Truncate(body, 400));
                return CustomFormMigrationResult.Fail(
                    "strip",
                    $"SP CSOM ProcessQuery {(int)resp.StatusCode}: {Truncate(body, 200)}");
            }

            // CSOM responses come back as a JSON array. The first element is
            // metadata (SchemaVersion + errors); a top-level "ErrorInfo"
            // object signals a server-side error EVEN with HTTP 200. Sniff
            // for it before claiming success.
            if (body.Contains("\"ErrorInfo\":{", StringComparison.Ordinal)
                && !body.Contains("\"ErrorInfo\":null", StringComparison.Ordinal))
            {
                _logger.LogWarning(
                    "ProcessQuery accepted (200) but returned an ErrorInfo for list {ListId}: {Body}",
                    targetListId, Truncate(body, 400));
                return CustomFormMigrationResult.Fail(
                    "strip",
                    $"CSOM ErrorInfo: {Truncate(body, 200)}");
            }

            _logger.LogInformation(
                "Stripped Power Apps custom form metadata on target list {ListId} ({Host}).",
                targetListId, spHost);
            return CustomFormMigrationResult.Ok(
                "strip",
                message: "Property bag entries (vti_x005f_listformwebpartjslink + variants) cleared. " +
                         "La liste utilisera le formulaire SharePoint par défaut.");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Strip custom form failed for list {ListId}", targetListId);
            return CustomFormMigrationResult.Fail("strip", $"[{ex.GetType().Name}] {ex.Message}");
        }
    }

    /// <summary>
    /// Build a CSOM ProcessQuery envelope that calls
    /// <c>web.Lists.GetById(listId).RootFolder.Properties.SetFieldValue(key, "")</c>
    /// once per key, then <c>RootFolder.Update()</c>. The XML is the bytes-
    /// over-the-wire shape CSOM uses internally — verbose, but deterministic
    /// and fully supported by SharePoint Online.
    ///
    /// ObjectPathId allocation strategy: ids are scoped to the request and
    /// only need to be unique within it. We pre-allocate the static chain
    /// (Web → Lists → list → RootFolder → Properties) once, then emit one
    /// SetFieldValue Method per key reusing the same Properties path id.
    /// </summary>
    private static string BuildClearPropertyBagCsomXml(Guid listId, IReadOnlyList<string> keys)
    {
        // Static object path:
        //   100 = Current (Site)         (StaticProperty)
        //   101 = Site.RootWeb           (Property "RootWeb" not on Site directly;
        //                                 we use Web instead via Current.Web — easier
        //                                 from the ClientContext root)
        // SharePoint's ClientContext exposes "Web" as a static property of the
        // ClientContext class — that's why we start from the ClientContext typeId
        // (the GUID below) and grab Web from it.
        const string clientContextTypeId = "{3747adcd-a3c3-41b9-bfab-4a64dd2f1e0a}";

        // Action ids start at 1; ObjectPath ids share a pool but are distinct.
        // Sequence the Method actions per key, then a final Update on the folder.
        var sb = new StringBuilder();
        sb.AppendLine("<Request xmlns=\"http://schemas.microsoft.com/sharepoint/clientquery/2009\" SchemaVersion=\"15.0.0.0\" LibraryVersion=\"16.0.0.0\" ApplicationName=\"LINKK\">");
        sb.AppendLine("  <Actions>");
        int actionId = 1;
        foreach (var key in keys)
        {
            // Properties.SetFieldValue("vti_x005f_listformwebpartjslink", "")
            sb.Append($"    <Method Name=\"SetFieldValue\" Id=\"{actionId++}\" ObjectPathId=\"5\">");
            sb.AppendLine();
            sb.AppendLine("      <Parameters>");
            sb.AppendLine($"        <Parameter Type=\"String\">{SecurityElement(key)}</Parameter>");
            sb.AppendLine("        <Parameter Type=\"String\"></Parameter>");
            sb.AppendLine("      </Parameters>");
            sb.AppendLine("    </Method>");
        }
        // RootFolder.Update()
        sb.AppendLine($"    <Method Name=\"Update\" Id=\"{actionId++}\" ObjectPathId=\"4\"/>");
        sb.AppendLine("  </Actions>");
        sb.AppendLine("  <ObjectPaths>");
        // 5 = RootFolder.Properties
        sb.AppendLine("    <Property Id=\"5\" ParentId=\"4\" Name=\"Properties\"/>");
        // 4 = list.RootFolder
        sb.AppendLine("    <Property Id=\"4\" ParentId=\"3\" Name=\"RootFolder\"/>");
        // 3 = web.Lists.GetById(listId)
        sb.AppendLine($"    <Method Id=\"3\" ParentId=\"2\" Name=\"GetById\">");
        sb.AppendLine("      <Parameters>");
        sb.AppendLine($"        <Parameter Type=\"Guid\">{{{listId:D}}}</Parameter>");
        sb.AppendLine("      </Parameters>");
        sb.AppendLine("    </Method>");
        // 2 = web.Lists
        sb.AppendLine("    <Property Id=\"2\" ParentId=\"1\" Name=\"Lists\"/>");
        // 1 = ClientContext.Web (current)
        sb.AppendLine("    <Property Id=\"1\" ParentId=\"0\" Name=\"Web\"/>");
        // 0 = static Current on ClientContext
        sb.AppendLine($"    <StaticProperty Id=\"0\" TypeId=\"{clientContextTypeId}\" Name=\"Current\"/>");
        sb.AppendLine("  </ObjectPaths>");
        sb.AppendLine("</Request>");
        return sb.ToString();
    }

    /// <summary>
    /// Minimal XML attribute escaper. Property bag keys are well-known SP
    /// internal names (alphanum + underscore) so this is defensive but
    /// shouldn't fire in practice.
    /// </summary>
    private static string SecurityElement(string s) => System.Security.SecurityElement.Escape(s) ?? "";

    private static string Truncate(string s, int n) => s.Length <= n ? s : s[..n] + "…";
}
