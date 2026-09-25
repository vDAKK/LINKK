using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using LINKK.Domain;
using LINKK.Infrastructure.SharePoint;
using Microsoft.Extensions.Logging;

namespace LINKK.Workers.PowerPlatform;

/// <summary>
/// Default <see cref="ICustomFormDetector"/> backed by the public Power Apps
/// REST API. Implementation notes:
///
/// 1. The endpoint <c>/providers/Microsoft.PowerApps/apps</c> returns every
///    canvas app the signed-in user can see in a given environment. We add
///    an OData filter on <c>properties/environment/name</c> to scope to one
///    env and on <c>properties/appType</c> to keep only Power Apps customized
///    forms ("FormApp"). Some older form apps were emitted with the legacy
///    type "ListForm" — we accept both to avoid silently missing apps from
///    pre-2020 tenants.
///
/// 2. The bound SharePoint (siteUrl, listId) pair is buried in
///    <c>properties.connectionReferences</c> — each entry there has a
///    nested <c>dataSources</c> dict whose keys are the data-source names
///    in the app. For SP forms, exactly one of those data sources points
///    at the list the form was generated from; its <c>dataSetName</c>
///    holds the site URL and <c>tableName</c> the list GUID. We extract
///    that pair (defensively, since the JSON shape has shifted across
///    Power Apps releases).
///
/// 3. The Power Apps API does NOT expose a "list this app by appType" path
///    short of the global apps list — there's no per-env appType endpoint.
///    Pagination via <c>@odata.nextLink</c> handles tenants with many
///    apps; we follow it transparently.
/// </summary>
public sealed class CustomFormDetector : ICustomFormDetector
{
    private readonly IPowerPlatformAuth _auth;
    private readonly IPowerPlatformDiscoveryService _discovery;
    private readonly IPnPContextProvider _contexts;
    private readonly IHttpClientFactory _httpFactory;
    private readonly ILogger<CustomFormDetector> _logger;

    /// <summary>Regex that pulls a GUID out of any string. Used to extract
    /// the form-app id from a property-bag value that may be either the
    /// raw GUID or an URL/JSON wrapper containing one.</summary>
    private static readonly Regex GuidRegex = new(
        @"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}",
        RegexOptions.Compiled);

    public CustomFormDetector(
        IPowerPlatformAuth auth,
        IPowerPlatformDiscoveryService discovery,
        IPnPContextProvider contexts,
        IHttpClientFactory httpFactory,
        ILogger<CustomFormDetector> logger)
    {
        _auth = auth;
        _discovery = discovery;
        _contexts = contexts;
        _httpFactory = httpFactory;
        _logger = logger;
    }

    public async Task<IReadOnlyDictionary<Guid, CustomFormBinding>> ScanAsync(
        PowerPlatformEnvironment environment,
        string spSiteUrl,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(spSiteUrl))
            return new Dictionary<Guid, CustomFormBinding>();

        var siteUrlNormalized = NormalizeSiteUrl(spSiteUrl);
        var token = await _auth.GetPowerAppsTokenAsync(cancellationToken).ConfigureAwait(false);

        // Page through every app in the env. We can't OData-filter on
        // appType server-side reliably (the Power Apps API rejects filters
        // on nested properties in some tenants) so we filter client-side.
        var result = new Dictionary<Guid, CustomFormBinding>();
        var nextUrl = $"https://api.powerapps.com/providers/Microsoft.PowerApps/apps"
            + $"?api-version=2017-08-01"
            + $"&$filter=environment eq '{Uri.EscapeDataString(environment.Id)}'";

        using var http = _httpFactory.CreateClient("LinkkPp");
        var pageCount = 0;
        while (!string.IsNullOrEmpty(nextUrl) && pageCount < 50) // safety cap on pagination
        {
            pageCount++;
            using var req = new HttpRequestMessage(HttpMethod.Get, nextUrl);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var resp = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "PowerApps apps list failed {Code} on env {Env}: {Body}",
                    (int)resp.StatusCode, environment.DisplayName, Truncate(body, 400));
                break;
            }

            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("value", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                _logger.LogInformation(
                    "Env {Env} page {Page}: {Count} canvas-app envelope(s) returned by PowerApps API. Scanning each for SP form bindings…",
                    environment.DisplayName, pageCount, arr.GetArrayLength());
                foreach (var app in arr.EnumerateArray())
                {
                    TryAddBinding(app, environment.Id, siteUrlNormalized, result);
                }
            }

            nextUrl = doc.RootElement.TryGetProperty("nextLink", out var nextEl)
                && nextEl.ValueKind == JsonValueKind.String
                ? nextEl.GetString() ?? ""
                : "";
        }

        _logger.LogInformation(
            "Custom form scan on env {Env}: {Count} binding(s) found for site {Site}.",
            environment.DisplayName, result.Count, spSiteUrl);
        return result;
    }

    public async Task<IReadOnlyDictionary<Guid, CustomFormBinding>> ScanAllEnvironmentsAsync(
        string spSiteUrl,
        CancellationToken cancellationToken)
    {
        var merged = new Dictionary<Guid, CustomFormBinding>();
        IReadOnlyList<PowerPlatformEnvironment> envs;
        try
        {
            envs = await _discovery.ListEnvironmentsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not enumerate Power Platform envs — custom form scan skipped.");
            return merged;
        }

        // Scan envs sequentially. Parallel would be tempting but each env
        // costs an MSAL silent-token acquisition + a few REST calls, and
        // most tenants have <10 envs so the latency win isn't worth the
        // throttling risk.
        foreach (var env in envs)
        {
            try
            {
                var perEnv = await ScanAsync(env, spSiteUrl, cancellationToken).ConfigureAwait(false);
                foreach (var (listId, binding) in perEnv)
                {
                    // First env wins — if a list happens to have forms in
                    // two envs (rare; usually a copy-of) we surface the
                    // first one and log. The UI displays the env on the
                    // row so the user can disambiguate.
                    if (!merged.TryAdd(listId, binding))
                    {
                        _logger.LogInformation(
                            "List {ListId} has form-apps in multiple envs; kept {Kept}, ignored {Ignored}.",
                            listId, merged[listId].EnvironmentId, env.DisplayName);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Scan of env {Env} failed; continuing.", env.DisplayName);
            }
        }
        return merged;
    }

    public async Task<CustomFormBinding?> DetectFormForListAsync(
        TenantConnection connection,
        Guid listId,
        CancellationToken cancellationToken)
    {
        var ctx = await _contexts.GetOrCreateAsync(connection, cancellationToken).ConfigureAwait(false);
        var spHost = ctx.Uri.GetLeftPart(UriPartial.Authority);
        var sitePath = ctx.Uri.AbsolutePath.TrimEnd('/');
        // The RootFolder.Properties endpoint returns the full bag in one
        // shot. Property-bag entries are typed (string / bool / int) but
        // the form-app id we want is always a string.
        var apiUrl = $"{spHost}{sitePath}/_api/web/lists(guid'{listId:D}')/RootFolder/Properties";

        using var http = _httpFactory.CreateClient("LinkkPp");
        using var req = new HttpRequestMessage(HttpMethod.Get, apiUrl);
        req.Headers.TryAddWithoutValidation("Accept", "application/json;odata=nometadata");
        req.Headers.Add("OData-Version", "4.0");
        await ctx.AuthenticationProvider.AuthenticateRequestAsync(ctx.Uri, req).ConfigureAwait(false);

        using var resp = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            _logger.LogWarning(
                "RootFolder.Properties read failed {Code} for list {ListId}: {Body}",
                (int)resp.StatusCode, listId, Truncate(body, 300));
            return null;
        }

        // Walk every property name and look for the Power Apps form-app
        // markers. Microsoft has used several keys over the years; we
        // accept any of them. The value is either a raw GUID (the app id)
        // or a URL/JSON wrapper containing one — GuidRegex pulls it out
        // regardless.
        string? appId = null;
        string? markerKey = null;
        string? markerRaw = null;
        using (var doc = JsonDocument.Parse(body))
        {
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (!IsCandidatePropertyKey(prop.Name)) continue;
                if (prop.Value.ValueKind != JsonValueKind.String) continue;
                var raw = prop.Value.GetString() ?? "";
                var match = GuidRegex.Match(raw);
                if (!match.Success) continue;
                appId = match.Value;
                markerKey = prop.Name;
                // Keep the RAW value, not just the extracted GUID: re-binding
                // the target list replays this exact shape with the new app id
                // swapped in, so a URL or JSON wrapper survives intact.
                markerRaw = raw;
                break;
            }
        }

        if (string.IsNullOrEmpty(appId))
        {
            _logger.LogInformation(
                "No Power Apps form-app marker found in property bag of list {ListId} on {Site}.",
                listId, ctx.Uri);
            return null;
        }

        _logger.LogInformation(
            "List {ListId} has a Power Apps form (app {AppId}, marker={Marker}).",
            listId, appId, markerKey);

        // Try to enrich with a friendly app display name + the owning env
        // via PowerApps API. Best-effort: a 401/404 here just means we
        // surface the GUID without a name. The migration pipeline only
        // needs the GUID + env id, both of which we can still find.
        var (displayName, envId) = await ResolveAppMetadataAsync(appId!, cancellationToken).ConfigureAwait(false);

        return new CustomFormBinding(
            ListId: listId,
            AppId: appId!,
            AppName: displayName ?? appId!,
            DisplayName: displayName ?? appId!,
            SiteUrl: ctx.Uri.ToString(),
            SiteId: null,
            EnvironmentId: envId ?? "",
            MarkerKey: markerKey,
            MarkerRawValue: markerRaw);
    }

    /// <summary>True when a property-bag key name matches one of the known
    /// Power Apps form-app marker shapes. Microsoft has used at least
    /// three over the years — accept all + a generic fallback for any
    /// future renames.</summary>
    private static bool IsCandidatePropertyKey(string key) =>
        key.Contains("listformwebpartappid", StringComparison.OrdinalIgnoreCase)
        || key.Contains("listformwebpartjslink", StringComparison.OrdinalIgnoreCase)
        || key.Contains("powerapp", StringComparison.OrdinalIgnoreCase)
        || (key.Contains("form", StringComparison.OrdinalIgnoreCase)
            && key.Contains("app", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Walk every reachable env and find the app by id. Returns the
    /// display name + the owning env id. Best-effort: returns (null, null)
    /// if the lookup fails (no auth, no access, etc.). Cached via the
    /// underlying discovery service.
    /// </summary>
    private async Task<(string? displayName, string? envId)> ResolveAppMetadataAsync(
        string appId,
        CancellationToken cancellationToken)
    {
        try
        {
            var token = await _auth.GetPowerAppsTokenAsync(cancellationToken).ConfigureAwait(false);
            // The /apps/{appId} singular endpoint requires knowing the env
            // — but we can use the BAP-wide search via /apps?$filter=name eq
            // '{appId}' to find it without env context. The shape returned
            // is the same envelope as the list endpoint; we just need
            // properties.displayName + properties.environment.name.
            var searchUrl = $"https://api.powerapps.com/providers/Microsoft.PowerApps/apps/{Uri.EscapeDataString(appId)}"
                + "?api-version=2017-08-01";
            using var http = _httpFactory.CreateClient("LinkkPp");
            using var req = new HttpRequestMessage(HttpMethod.Get, searchUrl);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var resp = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return (null, null);
            var body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("properties", out var props)) return (null, null);
            var display = GetString(props, "displayName");
            string? envId = null;
            if (props.TryGetProperty("environment", out var envEl) && envEl.ValueKind == JsonValueKind.Object)
            {
                envId = GetString(envEl, "name");
            }
            return (display, envId);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not resolve metadata for app {AppId}", appId);
            return (null, null);
        }
    }

    /// <summary>
    /// Extracts a binding from one app JSON envelope. Returns silently when
    /// the app isn't a Power Apps customized form or when its data source
    /// can't be matched to <paramref name="targetSiteUrl"/>. Verbose
    /// diagnostic logging so missed detections leave a trail.
    /// </summary>
    private void TryAddBinding(
        JsonElement app,
        string envId,
        string targetSiteUrl,
        Dictionary<Guid, CustomFormBinding> sink)
    {
        if (!app.TryGetProperty("properties", out var props) || props.ValueKind != JsonValueKind.Object)
            return;

        var appType = GetString(props, "appType");
        var appId = GetString(app, "name") ?? "";
        var appDisplay = GetString(props, "displayName") ?? appId;

        // Power Apps customized SharePoint list forms have shipped under
        // several appType labels over the years. Microsoft hasn't published
        // a complete list. Known values seen in the wild: "FormApp",
        // "ListForm", "SharepointForm". We accept anything containing
        // "form" (case-insensitive) — the binding-extraction step below
        // is the real gate. False positives are harmless (they don't
        // match a SP site so they're skipped); false negatives are the
        // real problem (we'd miss the user's form).
        var looksLikeForm = !string.IsNullOrEmpty(appType)
            && appType.Contains("form", StringComparison.OrdinalIgnoreCase);

        // Also accept apps whose properties expose sharepointFormAppInfo
        // OR a connectionReference to SharePoint — the appType field can
        // be absent on certain solution-imported forms. If either
        // structural marker is present, treat as a candidate even with
        // a missing/unknown appType.
        var hasSpInfo = props.TryGetProperty("sharepointFormAppInfo", out _);
        var hasSpConn = HasSharePointConnectionRef(props);
        if (!looksLikeForm && !hasSpInfo && !hasSpConn)
        {
            return;
        }

        if (string.IsNullOrEmpty(appId)) return;

        var appName = GetString(props, "appName") ?? appDisplay;

        // The (siteUrl, listId) binding can live in a few places depending
        // on tenant age. Try the dedicated nested struct first
        // (props.sharepointFormAppInfo / similar), then fall back to the
        // generic connectionReferences walk that's been the shape since 2019.
        if (!TryReadSharePointFormInfo(props, out var siteUrl, out var listId)
            && !TryReadConnectionReferences(props, out siteUrl, out listId))
        {
            _logger.LogInformation(
                "App '{Name}' ({AppId}) appType={Type} hasSpInfo={HasInfo} hasSpConn={HasConn} — no parseable SP binding, skipped.",
                appDisplay, appId, appType, hasSpInfo, hasSpConn);
            return;
        }

        // Match against the requested site. We compare host + path
        // case-insensitively because SP URLs come back with inconsistent
        // casing across endpoints. Listing the app for a different site is
        // not interesting in the migration context (the user picked one
        // source site).
        var siteNormalized = NormalizeSiteUrl(siteUrl);
        if (!string.Equals(siteNormalized, targetSiteUrl, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogInformation(
                "App '{Name}' ({AppId}) is a SP form bound to {Bound} — does not match scan target {Target}, skipped.",
                appDisplay, appId, siteNormalized, targetSiteUrl);
            return;
        }

        if (!Guid.TryParse(listId, out var listGuid))
        {
            _logger.LogInformation(
                "App '{Name}' ({AppId}) SP binding listId='{ListId}' is not a valid GUID, skipped.",
                appDisplay, appId, listId);
            return;
        }

        _logger.LogInformation(
            "Form-app detected: '{Name}' ({AppId}) → list {ListId} on {Site}.",
            appDisplay, appId, listGuid, siteNormalized);
        sink[listGuid] = new CustomFormBinding(
            ListId: listGuid,
            AppId: appId,
            AppName: appName,
            DisplayName: appDisplay,
            SiteUrl: siteUrl,
            SiteId: null, // resolved later in the export step when we need it
            EnvironmentId: envId);
    }

    /// <summary>Quick check for any connectionreference pointing at
    /// SharePoint Online. Used as a structural-marker fallback when
    /// the appType field is missing/unknown.</summary>
    private static bool HasSharePointConnectionRef(JsonElement props)
    {
        if (!props.TryGetProperty("connectionReferences", out var crs) || crs.ValueKind != JsonValueKind.Object)
            return false;
        foreach (var conn in crs.EnumerateObject())
        {
            var id = (conn.Value.ValueKind == JsonValueKind.Object) ? GetString(conn.Value, "id") : null;
            if (!string.IsNullOrEmpty(id) && id!.Contains("sharepointonline", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Reads the dedicated SharePoint-form info struct emitted by modern
    /// Power Apps. Shape (when present):
    /// <code>
    /// "sharepointFormAppInfo": {
    ///   "siteCollectionUrl": "https://contoso.sharepoint.com/sites/foo",
    ///   "listUrl":   "Lists/MyList",
    ///   "listId":    "11111111-2222-3333-4444-555555555555"
    /// }
    /// </code>
    /// Older apps don't carry this and we fall through to
    /// <see cref="TryReadConnectionReferences"/>.
    /// </summary>
    private static bool TryReadSharePointFormInfo(JsonElement props, out string siteUrl, out string listId)
    {
        siteUrl = ""; listId = "";
        if (!props.TryGetProperty("sharepointFormAppInfo", out var info) || info.ValueKind != JsonValueKind.Object)
            return false;
        var s = GetString(info, "siteCollectionUrl");
        var l = GetString(info, "listId");
        if (string.IsNullOrEmpty(s) || string.IsNullOrEmpty(l)) return false;
        siteUrl = s!;
        listId = l!;
        return true;
    }

    /// <summary>
    /// Falls back to walking the app's <c>connectionReferences</c> dict.
    /// Each entry shape (abridged):
    /// <code>
    /// "shared_sharepointonline_abc": {
    ///   "id": "/providers/Microsoft.PowerApps/apis/shared_sharepointonline",
    ///   "dataSources": {
    ///     "MyList": {
    ///       "dataSetName": "https://contoso.sharepoint.com/sites/foo",
    ///       "tableName":   "11111111-2222-3333-4444-555555555555",
    ///       ...
    ///     }
    ///   }
    /// }
    /// </code>
    /// The first SP data source we find wins — a Power Apps customized
    /// form is bound to exactly one parent list by design (additional
    /// data sources, if present, are for lookups and don't represent the
    /// form's parent).
    /// </summary>
    private static bool TryReadConnectionReferences(JsonElement props, out string siteUrl, out string listId)
    {
        siteUrl = ""; listId = "";
        if (!props.TryGetProperty("connectionReferences", out var crs) || crs.ValueKind != JsonValueKind.Object)
            return false;

        foreach (var conn in crs.EnumerateObject())
        {
            var cv = conn.Value;
            if (cv.ValueKind != JsonValueKind.Object) continue;
            var id = GetString(cv, "id") ?? "";
            if (!id.Contains("sharepointonline", StringComparison.OrdinalIgnoreCase)) continue;

            if (!cv.TryGetProperty("dataSources", out var dsDict) || dsDict.ValueKind != JsonValueKind.Object)
                continue;
            foreach (var ds in dsDict.EnumerateObject())
            {
                var dsv = ds.Value;
                if (dsv.ValueKind != JsonValueKind.Object) continue;
                var s = GetString(dsv, "dataSetName");
                var t = GetString(dsv, "tableName");
                if (!string.IsNullOrEmpty(s) && !string.IsNullOrEmpty(t)
                    && Guid.TryParse(t, out _))
                {
                    siteUrl = s!;
                    listId = t!;
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>
    /// Trim, lowercase host, normalize trailing slash. SP URLs come back
    /// from various endpoints with different casing and trailing-slash
    /// conventions — we normalize so that string equality "just works".
    /// </summary>
    private static string NormalizeSiteUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "";
        var trimmed = url.Trim().TrimEnd('/');
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var u))
        {
            return $"{u.Scheme.ToLowerInvariant()}://{u.Host.ToLowerInvariant()}{u.AbsolutePath.TrimEnd('/')}";
        }
        return trimmed.ToLowerInvariant();
    }

    private static string? GetString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string Truncate(string s, int n) => s.Length <= n ? s : s[..n] + "…";
}
