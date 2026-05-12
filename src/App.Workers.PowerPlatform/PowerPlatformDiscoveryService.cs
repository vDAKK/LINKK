using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using LINKK.Domain;
using LINKK.Infrastructure.SharePoint;
using Microsoft.Extensions.Logging;

namespace LINKK.Workers.PowerPlatform;

/// <summary>
/// Calls BAP and Dataverse Web API directly via <see cref="HttpClient"/>.
/// We deliberately avoid the <c>Microsoft.PowerPlatform.Dataverse.Client</c>
/// SDK for the POC — it pulls a large dependency surface (CSOM-ish wrappers,
/// proxy types) and we only need three REST calls. Plain HTTP keeps the
/// reasoning tight and the diff small.
/// </summary>
public sealed class PowerPlatformDiscoveryService : IPowerPlatformDiscoveryService
{
    private readonly IPowerPlatformAuth _auth;
    private readonly IPnPContextProvider _contexts;
    private readonly IHttpClientFactory _httpFactory;
    private readonly ILogger<PowerPlatformDiscoveryService> _logger;

    public PowerPlatformDiscoveryService(
        IPowerPlatformAuth auth,
        IPnPContextProvider contexts,
        IHttpClientFactory httpFactory,
        ILogger<PowerPlatformDiscoveryService> logger)
    {
        _auth = auth;
        _contexts = contexts;
        _httpFactory = httpFactory;
        _logger = logger;
    }

    public async Task<IReadOnlyList<PowerPlatformEnvironment>> ListEnvironmentsAsync(CancellationToken cancellationToken)
    {
        var token = await _auth.GetBapTokenAsync(cancellationToken).ConfigureAwait(false);

        // The "user view" endpoint — returns the envs the signed-in user can
        // access without requiring tenant-admin scope. The admin variant
        // (".../scopes/admin/environments") is broader but needs the
        // PowerPlatform admin role. POC uses the user view.
        const string url = "https://api.bap.microsoft.com/providers/Microsoft.BusinessAppPlatform/environments?api-version=2020-06-01&$expand=properties";

        using var http = _httpFactory.CreateClient("LinkkPp");
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var resp = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            _logger.LogWarning("BAP environments list failed {Code}: {Body}", (int)resp.StatusCode, Truncate(body, 400));
            throw new InvalidOperationException($"BAP API {(int)resp.StatusCode}");
        }

        var envs = new List<PowerPlatformEnvironment>();
        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("value", out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return envs;
        }
        foreach (var env in arr.EnumerateArray())
        {
            var id = env.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String
                ? nEl.GetString() ?? "" : "";
            var props = env.TryGetProperty("properties", out var pEl) && pEl.ValueKind == JsonValueKind.Object ? pEl : default;
            var display = props.ValueKind == JsonValueKind.Object && props.TryGetProperty("displayName", out var dEl) && dEl.ValueKind == JsonValueKind.String
                ? dEl.GetString() ?? id : id;
            var region = props.ValueKind == JsonValueKind.Object && props.TryGetProperty("azureRegion", out var rEl) && rEl.ValueKind == JsonValueKind.String
                ? rEl.GetString() : null;
            var isDefault = props.ValueKind == JsonValueKind.Object && props.TryGetProperty("isDefault", out var defEl) && defEl.ValueKind == JsonValueKind.True;
            string? dataverseUrl = null;
            if (props.ValueKind == JsonValueKind.Object
                && props.TryGetProperty("linkedEnvironmentMetadata", out var lemEl)
                && lemEl.ValueKind == JsonValueKind.Object
                && lemEl.TryGetProperty("instanceApiUrl", out var apiEl)
                && apiEl.ValueKind == JsonValueKind.String)
            {
                dataverseUrl = apiEl.GetString();
            }
            envs.Add(new PowerPlatformEnvironment(id, display, dataverseUrl, isDefault, region));
        }
        return envs;
    }

    public async Task<IReadOnlyList<PowerPlatformSolution>> ListSolutionsAsync(PowerPlatformEnvironment environment, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(environment.DataverseUrl))
        {
            _logger.LogWarning("Environment '{Name}' has no Dataverse URL — cannot list solutions.", environment.DisplayName);
            return [];
        }

        var token = await _auth.GetDataverseTokenAsync(environment.DataverseUrl, cancellationToken).ConfigureAwait(false);
        // $select keeps the payload small; $filter hides system & managed-only-
        // out-of-the-box solutions so the user sees just their own.
        var url = environment.DataverseUrl.TrimEnd('/')
            + "/api/data/v9.2/solutions?$select=uniquename,friendlyname,version,ismanaged,isvisible&$filter=isvisible eq true";

        using var http = _httpFactory.CreateClient("LinkkPp");
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        // Dataverse OData v4 prefers these prefer-headers; otherwise lookup
        // navigations come back as @odata-annotated GUIDs.
        req.Headers.Add("OData-Version", "4.0");
        req.Headers.Add("OData-MaxVersion", "4.0");

        using var resp = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            _logger.LogWarning("Dataverse solutions list failed {Code}: {Body}", (int)resp.StatusCode, Truncate(body, 400));
            throw new InvalidOperationException($"Dataverse {(int)resp.StatusCode}");
        }

        var solutions = new List<PowerPlatformSolution>();
        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("value", out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return solutions;
        }
        foreach (var s in arr.EnumerateArray())
        {
            var unique = GetString(s, "uniquename");
            var friendly = GetString(s, "friendlyname") ?? unique ?? "(unnamed)";
            var version = GetString(s, "version") ?? "";
            var ismanaged = s.TryGetProperty("ismanaged", out var mEl) && mEl.ValueKind == JsonValueKind.True;
            var isvisible = !s.TryGetProperty("isvisible", out var vEl) || vEl.ValueKind != JsonValueKind.False;
            if (string.IsNullOrEmpty(unique)) continue;
            solutions.Add(new PowerPlatformSolution(unique!, friendly, version, ismanaged, isvisible));
        }
        return solutions;
    }

    public async Task<byte[]> ExportSolutionAsync(PowerPlatformEnvironment environment, string solutionUniqueName, bool managed, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(environment.DataverseUrl))
            throw new InvalidOperationException("Environment has no Dataverse URL.");

        var token = await _auth.GetDataverseTokenAsync(environment.DataverseUrl, cancellationToken).ConfigureAwait(false);
        var url = environment.DataverseUrl.TrimEnd('/') + "/api/data/v9.2/ExportSolution";

        // ExportSolution action: synchronous, returns base64 zip in the
        // response body. Larger solutions may time out — ExportSolutionAsync
        // + polling is the next iteration. The "Export*" boolean knobs let
        // the caller include sales/customization/calendar settings; we keep
        // them all false for the POC (lean export, faster + smaller zip).
        var payload = new
        {
            SolutionName = solutionUniqueName,
            Managed = managed,
            ExportAutoNumberingSettings = false,
            ExportCalendarSettings = false,
            ExportCustomizationSettings = false,
            ExportEmailTrackingSettings = false,
            ExportGeneralSettings = false,
            ExportMarketingSettings = false,
            ExportOutlookSynchronizationSettings = false,
            ExportRelationshipRoles = false,
            ExportIsvConfig = false,
            ExportSales = false,
            ExportExternalApplications = false,
        };
        var json = JsonSerializer.Serialize(payload);

        using var http = _httpFactory.CreateClient("LinkkPp");
        http.Timeout = TimeSpan.FromMinutes(5); // exports can be slow on first call
        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Add("OData-Version", "4.0");
        req.Headers.Add("OData-MaxVersion", "4.0");
        req.Content = new StringContent(json, Encoding.UTF8, "application/json");

        using var resp = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            _logger.LogWarning("Dataverse ExportSolution failed {Code}: {Body}", (int)resp.StatusCode, Truncate(body, 400));
            throw new InvalidOperationException($"ExportSolution {(int)resp.StatusCode}");
        }

        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("ExportSolutionFile", out var fileEl) || fileEl.ValueKind != JsonValueKind.String)
        {
            throw new InvalidOperationException("ExportSolution response missing ExportSolutionFile.");
        }
        var base64 = fileEl.GetString() ?? "";
        return Convert.FromBase64String(base64);
    }

    public async Task<Guid> StartImportSolutionAsync(
        PowerPlatformEnvironment environment, byte[] zip,
        bool overwriteUnmanagedCustomizations, bool publishWorkflows,
        IReadOnlyDictionary<string, string>? connectionReferenceBindings,
        IReadOnlyDictionary<string, string>? environmentVariableValues,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(environment.DataverseUrl))
            throw new InvalidOperationException("Environment has no Dataverse URL.");

        var token = await _auth.GetDataverseTokenAsync(environment.DataverseUrl, cancellationToken).ConfigureAwait(false);
        var url = environment.DataverseUrl.TrimEnd('/') + "/api/data/v9.2/ImportSolutionAsync";

        // ImportSolutionAsync expects ImportJobId pre-generated by the caller
        // — Dataverse uses it as the asyncoperation correlation id. We need
        // this id back so the caller can poll status; it's not in the
        // response body of the action, only in the location header. To keep
        // the flow simple we generate it client-side.
        var importJobId = Guid.NewGuid();

        // ComponentParameters carries per-component overrides Dataverse
        // applies during import. Two kinds matter here:
        //   - connection references → pre-bind to a target-env connection
        //   - environment variable values → set the per-env value at import time
        // Both entry kinds use the OData @type discriminator + the relevant
        // identifying field + the value field. Combined into one array
        // because Dataverse takes a single ComponentParameters property.
        var componentParametersList = new List<object>();
        if (connectionReferenceBindings is { Count: > 0 })
        {
            componentParametersList.AddRange(connectionReferenceBindings.Select(kv =>
                (object)new Dictionary<string, object>
                {
                    ["@odata.type"] = "Microsoft.Dynamics.CRM.connectionreference",
                    ["connectionreferencelogicalname"] = kv.Key,
                    ["connectionid"] = kv.Value,
                }));
        }
        if (environmentVariableValues is { Count: > 0 })
        {
            componentParametersList.AddRange(environmentVariableValues
                .Where(kv => !string.IsNullOrEmpty(kv.Value))
                .Select(kv => (object)new Dictionary<string, object>
                {
                    ["@odata.type"] = "Microsoft.Dynamics.CRM.environmentvariablevalue",
                    ["schemaname"] = kv.Key,
                    ["value"] = kv.Value,
                }));
        }
        object[]? componentParameters = componentParametersList.Count > 0
            ? componentParametersList.ToArray()
            : null;

        var payload = new Dictionary<string, object?>
        {
            ["CustomizationFile"] = Convert.ToBase64String(zip),
            ["OverwriteUnmanagedCustomizations"] = overwriteUnmanagedCustomizations,
            ["PublishWorkflows"] = publishWorkflows,
            ["ImportJobId"] = importJobId,
            ["SkipProductUpdateDependencies"] = true,
            ["ConvertToManaged"] = false,
            ["HoldingSolution"] = false,
        };
        if (componentParameters is not null)
        {
            payload["ComponentParameters"] = componentParameters;
        }
        var json = JsonSerializer.Serialize(payload);

        using var http = _httpFactory.CreateClient("LinkkPp");
        http.Timeout = TimeSpan.FromMinutes(5);
        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Add("OData-Version", "4.0");
        req.Headers.Add("OData-MaxVersion", "4.0");
        // Prefer respond-async tells Dataverse to enqueue rather than block.
        req.Headers.Add("Prefer", "respond-async");
        req.Content = new StringContent(json, Encoding.UTF8, "application/json");

        using var resp = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        // Async actions return 202 Accepted with a Location header pointing
        // at the asyncoperation; we don't need to follow it because we already
        // have the ImportJobId for polling.
        if ((int)resp.StatusCode != 202 && !resp.IsSuccessStatusCode)
        {
            _logger.LogWarning("Dataverse ImportSolutionAsync failed {Code}: {Body}", (int)resp.StatusCode, Truncate(body, 400));
            throw new InvalidOperationException($"ImportSolutionAsync {(int)resp.StatusCode}");
        }
        _logger.LogInformation("ImportSolutionAsync enqueued (importJobId={Id}) on env {Env}.", importJobId, environment.DisplayName);
        return importJobId;
    }

    public async Task<ImportProgress> GetImportStatusAsync(
        PowerPlatformEnvironment environment, Guid importJobId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(environment.DataverseUrl))
            throw new InvalidOperationException("Environment has no Dataverse URL.");

        var token = await _auth.GetDataverseTokenAsync(environment.DataverseUrl, cancellationToken).ConfigureAwait(false);
        // The importjob entity tracks progress + the asyncoperation it spawned
        // tracks completion state. We query both with one round-trip via
        // $expand isn't possible (no nav between them) so two GETs is the
        // simplest reliable pattern.
        var importJobUrl = environment.DataverseUrl.TrimEnd('/')
            + $"/api/data/v9.2/importjobs({importJobId:D})?$select=progress,data,solutionname,completedon";

        using var http = _httpFactory.CreateClient("LinkkPp");
        using var req = new HttpRequestMessage(HttpMethod.Get, importJobUrl);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Add("OData-Version", "4.0");

        using var resp = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            // Job hasn't been registered yet — Dataverse needs ~1-2s after
            // enqueue to spawn the importjob row. Treat as "still 0%".
            return new ImportProgress(0.0, false, false, null);
        }
        if (!resp.IsSuccessStatusCode)
        {
            _logger.LogWarning("Dataverse importjob poll failed {Code}: {Body}", (int)resp.StatusCode, Truncate(body, 400));
            throw new InvalidOperationException($"importjobs poll {(int)resp.StatusCode}");
        }

        using var doc = JsonDocument.Parse(body);
        double progress = 0;
        if (doc.RootElement.TryGetProperty("progress", out var pEl) && pEl.ValueKind == JsonValueKind.Number)
            progress = pEl.GetDouble();
        string? data = null;
        if (doc.RootElement.TryGetProperty("data", out var dEl) && dEl.ValueKind == JsonValueKind.String)
            data = dEl.GetString();
        var completedOn = doc.RootElement.TryGetProperty("completedon", out var cEl) && cEl.ValueKind == JsonValueKind.String
            ? cEl.GetString() : null;
        var completed = !string.IsNullOrEmpty(completedOn) || progress >= 100.0;
        // Completion alone doesn't mean success — Dataverse can mark the
        // import as completed-with-errors. We treat "completed with progress
        // == 100" as success and "completed with progress < 100" as failure.
        // The data XML has the precise verdict for the failure-reason UI.
        var succeeded = completed && progress >= 100.0;
        return new ImportProgress(progress, completed, succeeded, data);
    }

    public async Task<IReadOnlyDictionary<string, string>> GetEnvironmentVariableValuesAsync(
        PowerPlatformEnvironment environment, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(environment.DataverseUrl))
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var token = await _auth.GetDataverseTokenAsync(environment.DataverseUrl, cancellationToken).ConfigureAwait(false);
        // Walk each definition + its related values via $expand. The relation
        // name on the definition side is the auto-generated
        // "environmentvariabledefinition_environmentvariablevalue" navigation;
        // we ask for value only — the rest is metadata noise.
        var url = environment.DataverseUrl.TrimEnd('/')
            + "/api/data/v9.2/environmentvariabledefinitions"
            + "?$select=schemaname"
            + "&$expand=environmentvariabledefinition_environmentvariablevalue($select=value)";

        using var http = _httpFactory.CreateClient("LinkkPp");
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Add("OData-Version", "4.0");
        req.Headers.Add("OData-MaxVersion", "4.0");

        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var resp = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            _logger.LogWarning("Dataverse env var values fetch failed {Code}: {Body}", (int)resp.StatusCode, Truncate(body, 300));
            return result;
        }

        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("value", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return result;

        foreach (var def in arr.EnumerateArray())
        {
            var schema = GetString(def, "schemaname");
            if (string.IsNullOrEmpty(schema)) continue;
            if (!def.TryGetProperty("environmentvariabledefinition_environmentvariablevalue", out var valuesEl)
                || valuesEl.ValueKind != JsonValueKind.Array
                || valuesEl.GetArrayLength() == 0)
                continue;
            var first = valuesEl[0];
            var v = GetString(first, "value");
            if (v is not null) result[schema!] = v;
        }
        return result;
    }

    public async Task<IReadOnlyList<PowerPlatformConnection>> ListConnectionsAsync(
        PowerPlatformEnvironment environment, string connectorName, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(connectorName)) return [];
        var token = await _auth.GetPowerAppsTokenAsync(cancellationToken).ConfigureAwait(false);
        // The Power Apps service exposes connections under
        // /apis/{connectorName}/connections, filtered by environment id.
        // The connectorName here is the *short* name (e.g. shared_sharepointonline),
        // which we get from the connection reference's connectorid tail.
        var url = $"https://api.powerapps.com/providers/Microsoft.PowerApps/apis/{Uri.EscapeDataString(connectorName)}/connections"
            + $"?api-version=2016-11-01&$filter=environment eq '{Uri.EscapeDataString(environment.Id)}'";

        using var http = _httpFactory.CreateClient("LinkkPp");
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var resp = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            _logger.LogWarning("PowerApps connections list failed {Code} for {Connector}: {Body}", (int)resp.StatusCode, connectorName, Truncate(body, 300));
            return [];
        }

        var result = new List<PowerPlatformConnection>();
        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("value", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return result;

        foreach (var c in arr.EnumerateArray())
        {
            var id = GetString(c, "name") ?? "";
            if (string.IsNullOrEmpty(id)) continue;
            var props = c.TryGetProperty("properties", out var pEl) && pEl.ValueKind == JsonValueKind.Object ? pEl : default;
            var display = props.ValueKind == JsonValueKind.Object ? GetString(props, "displayName") : null;
            var status = props.ValueKind == JsonValueKind.Object && props.TryGetProperty("statuses", out var sEl) && sEl.ValueKind == JsonValueKind.Array && sEl.GetArrayLength() > 0
                ? GetString(sEl[0], "status")
                : null;
            result.Add(new PowerPlatformConnection(id, display ?? id, connectorName, status));
        }
        return result;
    }

    public async Task<IReadOnlyList<SharePointListSummary>> ListSiteListsAsync(TenantConnection connection, CancellationToken cancellationToken)
    {
        if (connection is null) return [];

        // We hit SP REST directly instead of Microsoft Graph. Why:
        // Graph's /sites/{id}/lists endpoint silently returns "value":[]
        // (200 OK) when the first-party app we use for delegated auth
        // doesn't have Sites.Read.All pre-consented in the tenant —
        // observed against qiminfo365.sharepoint.com via Azure PowerShell
        // appId. SP REST under the user's own delegated context bypasses
        // the Graph scope quirk entirely: anything the signed-in user can
        // see in the SP UI, the API returns. We use PnPContextProvider's
        // AuthenticationProvider for the bearer token — same path as the
        // migration tool uses for every other SP REST call, so SP-side
        // permissions / re-auth behavior is identical (and the user's
        // app-registration credentials on the TenantConnection apply).
        var uri = connection.SiteUrl;
        var spHost = $"{uri.Scheme}://{uri.Host}";
        var sitePath = uri.AbsolutePath.TrimEnd('/');
        var siteUrl = connection.SiteUrl.ToString();
        var ctx = await _contexts.GetOrCreateAsync(connection, cancellationToken).ConfigureAwait(false);

        // SP REST /web/lists. We add $filter=Hidden eq false because by
        // default SP returns every system list (User Information List,
        // Form Templates, etc.) and the picker wants user-facing only.
        // $select trims the payload to the 3 fields we actually parse.
        var apiUrl = $"{spHost}{sitePath}/_api/web/lists?$filter=Hidden eq false&$select=Id,Title,BaseTemplate";

        using var http = _httpFactory.CreateClient("LinkkPp");
        using var req = new HttpRequestMessage(HttpMethod.Get, apiUrl);
        // Accept nometadata so the response uses the simple {value:[...]}
        // shape instead of the verbose {d:{results:[...]}} envelope.
        // Single-arg MediaTypeWithQualityHeaderValue ctor rejects OData
        // parameters in the type string — TryAddWithoutValidation works.
        req.Headers.TryAddWithoutValidation("Accept", "application/json;odata=nometadata");
        req.Headers.Add("OData-Version", "4.0");
        // PnP's auth provider handles MSAL scope selection for the SP
        // host and adds the bearer header in-place.
        await ctx.AuthenticationProvider.AuthenticateRequestAsync(ctx.Uri, req).ConfigureAwait(false);

        using var resp = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            _logger.LogWarning("SP REST /web/lists {Code} for {Url}: {Body}",
                (int)resp.StatusCode, siteUrl, Truncate(body, 400));
            return [];
        }

        var result = new List<SharePointListSummary>();
        using var doc = JsonDocument.Parse(body);
        int rawCount = 0;
        if (doc.RootElement.TryGetProperty("value", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            rawCount = arr.GetArrayLength();
            foreach (var item in arr.EnumerateArray())
            {
                // SP REST uses uppercase field names (Id, Title) — Pascal
                // case matters for case-sensitive JSON parsing.
                var id = GetString(item, "Id");
                if (string.IsNullOrEmpty(id)) continue;
                var title = GetString(item, "Title") ?? id;
                // BaseTemplate is an int; 100 = generic list, 101 = doc lib,
                // etc. We surface it as a string for the same WebTemplate
                // slot Graph used to populate (just for logging — the
                // standalone view doesn't filter on it any more).
                string? template = null;
                if (item.TryGetProperty("BaseTemplate", out var tEl) && tEl.ValueKind == JsonValueKind.Number)
                {
                    template = tEl.GetInt32().ToString();
                }
                result.Add(new SharePointListSummary(id, title, template));
            }
        }
        _logger.LogInformation(
            "SP REST /web/lists for site {Site}: {Raw} raw, {Parsed} parsed. First few: {Sample}",
            siteUrl, rawCount, result.Count,
            string.Join(" | ", result.Take(5).Select(r => $"'{r.DisplayName}' ({r.Id})")));
        return result;
    }

    public async Task<byte[]> ExportCanvasAppMsappAsync(
        PowerPlatformEnvironment environment,
        string appId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(appId))
            throw new ArgumentException("appId is required.", nameof(appId));

        var token = await _auth.GetPowerAppsTokenAsync(cancellationToken).ConfigureAwait(false);

        // Step 1: get the app metadata to find documentUri. Power Apps
        // stores the live canvas document on a private Azure Blob URL
        // exposed via properties.appUris.documentUri.value — that's what
        // Power Apps Studio downloads when you open an app for editing.
        // The URL is NOT directly addressable: we need to pass our bearer
        // token in the Authorization header to bypass the Azure Storage
        // anonymous-access denial.
        var metaUrl = $"https://api.powerapps.com/providers/Microsoft.PowerApps/apps/{Uri.EscapeDataString(appId)}"
            + $"?api-version=2017-08-01&$expand=unpublishedAppDefinition";

        using var http = _httpFactory.CreateClient("LinkkPp");
        http.Timeout = TimeSpan.FromMinutes(5); // big forms can take a while
        using var metaReq = new HttpRequestMessage(HttpMethod.Get, metaUrl);
        metaReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        metaReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var metaResp = await http.SendAsync(metaReq, cancellationToken).ConfigureAwait(false);
        var metaBody = await metaResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!metaResp.IsSuccessStatusCode)
        {
            _logger.LogWarning(
                "PowerApps app metadata fetch {Code} for {AppId}: {Body}",
                (int)metaResp.StatusCode, appId, Truncate(metaBody, 400));
            throw new InvalidOperationException($"PowerApps app metadata {(int)metaResp.StatusCode}");
        }

        // The shape of appUris varies: older apps have
        // {appUris: { documentUri: { value: "..." } }}; some newer ones use
        // an array at appUris.documents[]. Walk both shapes defensively.
        string? documentUri = null;
        using (var doc = JsonDocument.Parse(metaBody))
        {
            if (doc.RootElement.TryGetProperty("properties", out var props)
                && props.TryGetProperty("appUris", out var appUris))
            {
                // Shape 1: appUris.documentUri.value
                if (appUris.TryGetProperty("documentUri", out var docUriEl))
                {
                    documentUri = docUriEl.ValueKind == JsonValueKind.Object
                        ? GetString(docUriEl, "value")
                        : (docUriEl.ValueKind == JsonValueKind.String ? docUriEl.GetString() : null);
                }
                // Shape 2: appUris.documents[].value
                if (documentUri is null
                    && appUris.TryGetProperty("documents", out var docsArr)
                    && docsArr.ValueKind == JsonValueKind.Array
                    && docsArr.GetArrayLength() > 0)
                {
                    documentUri = GetString(docsArr[0], "value");
                }
            }
        }
        if (string.IsNullOrEmpty(documentUri))
        {
            throw new InvalidOperationException(
                $"PowerApps app {appId} returned metadata without a documentUri — cannot export the .msapp.");
        }

        // Step 2: download the .msapp bytes. The documentUri shape varies:
        //   (a) https://pafe-*.cloudapp.azure.com/...?sv=...&sig=...  (SAS query string)
        //   (b) https://api.powerapps.com/...               (bearer-protected)
        //   (c) https://pafe-*.azureedge.net/...            (CDN, sometimes SAS)
        // We try without bearer first (case a/c — SAS auth in URL). If that
        // fails with 401, retry with the PowerApps service bearer token
        // (case b). Logs the documentUri so failed tenants can be diagnosed.
        _logger.LogInformation(
            "Downloading .msapp for app {AppId} from {Url}",
            appId, Truncate(documentUri ?? "", 250));

        async Task<HttpResponseMessage> AttemptAsync(bool withBearer)
        {
            var req = new HttpRequestMessage(HttpMethod.Get, documentUri);
            if (withBearer)
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream"));
            return await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
        }

        var blobResp = await AttemptAsync(withBearer: false).ConfigureAwait(false);
        if ((int)blobResp.StatusCode == 401 || (int)blobResp.StatusCode == 403)
        {
            _logger.LogInformation("First .msapp download attempt got {Code} (SAS unauth) — retrying with PowerApps bearer.", (int)blobResp.StatusCode);
            blobResp.Dispose();
            blobResp = await AttemptAsync(withBearer: true).ConfigureAwait(false);
        }
        try
        {
            if (!blobResp.IsSuccessStatusCode)
            {
                var errBody = await blobResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                _logger.LogWarning(
                    "PowerApps msapp download {Code} for {AppId}: {Body}",
                    (int)blobResp.StatusCode, appId, Truncate(errBody, 400));
                throw new InvalidOperationException($"msapp blob download {(int)blobResp.StatusCode}");
            }
            var bytes = await blobResp.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            _logger.LogInformation(
                "Exported .msapp for app {AppId} on env {Env}: {Size:N0} bytes.",
                appId, environment.DisplayName, bytes.Length);
            return bytes;
        }
        finally
        {
            blobResp.Dispose();
        }
    }

    public async Task<string> PublishCanvasAppAsync(
        PowerPlatformEnvironment environment,
        string displayName,
        byte[] msappBytes,
        CancellationToken cancellationToken)
    {
        var token = await _auth.GetPowerAppsTokenAsync(cancellationToken).ConfigureAwait(false);
        using var http = _httpFactory.CreateClient("LinkkPp");
        http.Timeout = TimeSpan.FromMinutes(10); // large msapps + chained calls

        // Step 1: ask Power Apps for a document-upload URL. We try several
        // endpoint variants because Power Apps API has rotated this surface
        // across versions and Microsoft doesn't publish a stable spec.
        // The variants in order:
        //   1. POST /apps/getDocumentUploadUrl?api-version=2017-08-01 (body: { environment })
        //   2. GET  /apps/getDocumentUploadUrl?api-version=2017-08-01
        //   3. POST /environments/{env}/getDocumentUploadUrl?api-version=2017-08-01
        // First non-405/404 response wins.
        string? uploadUrl = null;
        var attempts = new (HttpMethod method, string url, string? body)[]
        {
            (HttpMethod.Post,
             "https://api.powerapps.com/providers/Microsoft.PowerApps/apps/getDocumentUploadUrl?api-version=2017-08-01",
             JsonSerializer.Serialize(new { environment = environment.Id })),
            (HttpMethod.Get,
             "https://api.powerapps.com/providers/Microsoft.PowerApps/apps/getDocumentUploadUrl?api-version=2017-08-01",
             null),
            (HttpMethod.Post,
             $"https://api.powerapps.com/providers/Microsoft.PowerApps/environments/{Uri.EscapeDataString(environment.Id)}/getDocumentUploadUrl?api-version=2017-08-01",
             null),
        };
        Exception? lastError = null;
        foreach (var (method, url, body) in attempts)
        {
            try
            {
                using var sreq = new HttpRequestMessage(method, url);
                sreq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                sreq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                if (body is not null)
                {
                    sreq.Content = new StringContent(body, Encoding.UTF8, "application/json");
                }
                using var sresp = await http.SendAsync(sreq, cancellationToken).ConfigureAwait(false);
                var sbody = await sresp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (!sresp.IsSuccessStatusCode)
                {
                    _logger.LogInformation("Upload URL attempt {Method} {Url} → {Code}: {Body}",
                        method.Method, url, (int)sresp.StatusCode, Truncate(sbody, 200));
                    continue;
                }
                using var sdoc = JsonDocument.Parse(sbody);
                uploadUrl = GetString(sdoc.RootElement, "value")
                    ?? GetString(sdoc.RootElement, "sharedAccessSignature")
                    ?? GetString(sdoc.RootElement, "uploadUrl");
                if (!string.IsNullOrEmpty(uploadUrl))
                {
                    _logger.LogInformation("Upload URL acquired via {Method} {Url}", method.Method, url);
                    break;
                }
            }
            catch (Exception ex) { lastError = ex; }
        }
        if (string.IsNullOrEmpty(uploadUrl))
        {
            throw new InvalidOperationException(
                "Could not acquire a Power Apps document-upload URL. The endpoint shape has rotated " +
                "and none of the known variants worked on this tenant. The reliable workaround: " +
                "manually click 'Customize forms' on the target list once (creates a blank form-app " +
                "shell bound to the target list), then re-run — LINKK will detect the existing app " +
                "and UPDATE its msapp instead of trying to CREATE a new one." +
                (lastError is not null ? $" Last error: {lastError.Message}" : ""));
        }

        // Step 2: PUT the msapp bytes to the SAS URL. We append a file
        // name segment because Azure Storage's container SAS expects one;
        // some Power Apps tenants return a SAS already including the path.
        var uploadTargetUri = uploadUrl!.Contains("/", StringComparison.Ordinal)
            && uploadUrl.Contains("?", StringComparison.Ordinal)
                ? InsertFileSegment(uploadUrl, "document.msapp")
                : uploadUrl;

        using (var ureq = new HttpRequestMessage(HttpMethod.Put, uploadTargetUri))
        {
            // Azure Blob storage required headers for a block-blob PUT.
            ureq.Content = new ByteArrayContent(msappBytes);
            ureq.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            ureq.Headers.Add("x-ms-blob-type", "BlockBlob");
            // No Authorization header here — SAS auth is in the URL.
            using var uresp = await http.SendAsync(ureq, cancellationToken).ConfigureAwait(false);
            if (!uresp.IsSuccessStatusCode)
            {
                var ebody = await uresp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                _logger.LogWarning(
                    "msapp blob upload failed {Code}: {Body}",
                    (int)uresp.StatusCode, Truncate(ebody, 400));
                throw new InvalidOperationException($"msapp blob PUT {(int)uresp.StatusCode}");
            }
        }

        // Step 3: create the app. PUT /providers/Microsoft.PowerApps/apps/{newGuid}
        // with a body that references the uploaded document.
        var newAppId = Guid.NewGuid().ToString("D");
        var createUrl = $"https://api.powerapps.com/providers/Microsoft.PowerApps/apps/{Uri.EscapeDataString(newAppId)}?api-version=2017-08-01";
        var createPayload = new
        {
            properties = new
            {
                displayName,
                environment = new { id = environment.Id, name = environment.DisplayName },
                appUris = new
                {
                    documentUri = new { value = uploadTargetUri },
                },
                appOpenProtocolUri = (string?)null,
            },
        };
        var createJson = JsonSerializer.Serialize(createPayload);

        using (var creq = new HttpRequestMessage(HttpMethod.Put, createUrl))
        {
            creq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            creq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            creq.Content = new StringContent(createJson, Encoding.UTF8, "application/json");
            using var cresp = await http.SendAsync(creq, cancellationToken).ConfigureAwait(false);
            var cbody = await cresp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!cresp.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "PowerApps app create failed {Code}: {Body}",
                    (int)cresp.StatusCode, Truncate(cbody, 600));
                throw new InvalidOperationException(
                    $"App create {(int)cresp.StatusCode}: {Truncate(cbody, 200)}");
            }
            _logger.LogInformation(
                "Published canvas app on env {Env}: name={Name} id={Id} size={Size:N0} bytes.",
                environment.DisplayName, displayName, newAppId, msappBytes.Length);
            return newAppId;
        }
    }

    public async Task<byte[]> ExportCanvasAppPackageAsync(
        PowerPlatformEnvironment environment,
        string appId,
        string packageDisplayName,
        CancellationToken cancellationToken)
    {
        // Power Apps "exportPackage" endpoint — the same one
        // make.powerapps.com's "Export package" UI calls. Internal-but-
        // stable since 2017. Two-step flow:
        //   1. POST exportPackage with the app resourceId → returns
        //      an "Operation" object with status. Poll until Succeeded.
        //   2. The succeeded response contains a packageLink with a
        //      sharedAccessSignature URL — GET that to download the zip.
        var token = await _auth.GetPowerAppsTokenAsync(cancellationToken).ConfigureAwait(false);
        using var http = _httpFactory.CreateClient("LinkkPp");
        http.Timeout = TimeSpan.FromMinutes(10);

        var resourceId = $"/providers/Microsoft.PowerApps/apps/{appId}";

        // Regional routing — Power Apps API endpoints are NOT served by the
        // global `api.powerapps.com` for env-scoped operations. HAR captures
        // from make.powerapps.com show the host depends on:
        //   1. Env region (lowercased, e.g. "switzerland" or "europe")
        //   2. OR the modern per-tenant URL "{tenant-id-no-dashes-suffix}.tenant.api.powerplatform.com"
        // We probe BOTH the regional and the modern tenant-specific URL.
        var region = (environment.Region ?? "europe").ToLowerInvariant().Replace(" ", "");
        var endpointBases = new[]
        {
            // Regional Power Apps API (where the env actually lives).
            $"https://{region}.api.powerapps.com/providers/Microsoft.PowerApps/environments/{Uri.EscapeDataString(environment.Id)}",
            $"https://{region}.api.powerapps.com/providers/Microsoft.BusinessAppPlatform/scopes/admin/environments/{Uri.EscapeDataString(environment.Id)}",
            // Fallback to global (some tenants still respond here).
            $"https://api.powerapps.com/providers/Microsoft.BusinessAppPlatform/scopes/admin/environments/{Uri.EscapeDataString(environment.Id)}",
            $"https://api.bap.microsoft.com/providers/Microsoft.BusinessAppPlatform/scopes/admin/environments/{Uri.EscapeDataString(environment.Id)}",
            $"https://api.powerapps.com/providers/Microsoft.PowerApps/scopes/admin/environments/{Uri.EscapeDataString(environment.Id)}",
            $"https://api.powerapps.com/providers/Microsoft.PowerApps/environments/{Uri.EscapeDataString(environment.Id)}",
        };
        _logger.LogInformation("exportPackage probing endpoints for region '{Region}'", region);

        // Step 1: build resource list. Try listPackageResources first; on
        // 404 fall back to a hand-built list containing only the app itself.
        var includedIds = new List<string>();
        foreach (var baseUrl in endpointBases)
        {
            var listUrl = $"{baseUrl}/listPackageResources?api-version=2016-11-01";
            using var lreq = new HttpRequestMessage(HttpMethod.Post, listUrl);
            lreq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            lreq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            lreq.Content = new StringContent(
                JsonSerializer.Serialize(new { baseResourceIds = new[] { resourceId } }),
                Encoding.UTF8, "application/json");
            using var lresp = await http.SendAsync(lreq, cancellationToken).ConfigureAwait(false);
            var rbody = await lresp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!lresp.IsSuccessStatusCode)
            {
                _logger.LogInformation("listPackageResources {Base} → {Code}", baseUrl, (int)lresp.StatusCode);
                continue;
            }
            using var rdoc = JsonDocument.Parse(rbody);
            if (rdoc.RootElement.TryGetProperty("resources", out var resourcesEl)
                && resourcesEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in resourcesEl.EnumerateObject()) includedIds.Add(prop.Name);
            }
            _logger.LogInformation("listPackageResources OK via {Base}: {Count} resources", baseUrl, includedIds.Count);
            break;
        }
        if (includedIds.Count == 0)
        {
            // Fallback: just include the app itself. MS will figure out
            // connection refs etc. on its side.
            _logger.LogInformation("listPackageResources unavailable — exporting just the app resource directly.");
            includedIds.Add(resourceId);
        }

        var exportPayload = JsonSerializer.Serialize(new
        {
            includedResourceIds = includedIds,
            details = new
            {
                displayName = packageDisplayName,
                description = "Exported by LINKK",
                creator = "LINKK",
                sourceEnvironment = environment.DisplayName,
            },
        });

        // Step 2: try each endpoint variant for exportPackage.
        string? statusUrl = null;
        string? packageLink = null;
        bool exportInitiated = false;
        foreach (var baseUrl in endpointBases)
        {
            var exportUrl = $"{baseUrl}/exportPackage?api-version=2016-11-01";
            using var ereq = new HttpRequestMessage(HttpMethod.Post, exportUrl);
            ereq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            ereq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            ereq.Content = new StringContent(exportPayload, Encoding.UTF8, "application/json");
            using var eresp = await http.SendAsync(ereq, cancellationToken).ConfigureAwait(false);
            var ebody = await eresp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!eresp.IsSuccessStatusCode && (int)eresp.StatusCode != 202)
            {
                _logger.LogInformation("exportPackage {Base} → {Code}: {Body}",
                    baseUrl, (int)eresp.StatusCode, Truncate(ebody, 200));
                continue;
            }
            _logger.LogInformation("exportPackage OK via {Base}", baseUrl);
            if (eresp.Headers.Location is { } loc) statusUrl = loc.ToString();
            if (!string.IsNullOrEmpty(ebody))
            {
                using var edoc = JsonDocument.Parse(ebody);
                packageLink = TryReadPackageLink(edoc.RootElement);
            }
            exportInitiated = true;
            break;
        }
        if (!exportInitiated)
        {
            throw new InvalidOperationException("exportPackage failed on all known endpoint variants — Microsoft may have moved this endpoint.");
        }

        // Step 3: poll status until Succeeded (if async).
        if (string.IsNullOrEmpty(packageLink) && !string.IsNullOrEmpty(statusUrl))
        {
            packageLink = await PollExportStatusAsync(http, statusUrl!, token, cancellationToken).ConfigureAwait(false);
        }
        if (string.IsNullOrEmpty(packageLink))
        {
            throw new InvalidOperationException("exportPackage completed but no packageLink was returned.");
        }

        // Step 4: download the produced zip from the SAS URL.
        _logger.LogInformation("Downloading exported package from {Url}", Truncate(packageLink!, 200));
        using var dreq = new HttpRequestMessage(HttpMethod.Get, packageLink);
        // SAS auth is in the URL — no bearer needed. Adding the bearer
        // breaks some Azure Storage SAS validations.
        using var dresp = await http.SendAsync(dreq, cancellationToken).ConfigureAwait(false);
        if (!dresp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Package blob download {(int)dresp.StatusCode}");
        }
        var bytes = await dresp.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("Exported package: {Size:N0} bytes", bytes.Length);
        return bytes;
    }

    public async Task<string> ImportCanvasAppPackageAsync(
        PowerPlatformEnvironment environment,
        byte[] packageZip,
        string targetDisplayName,
        CancellationToken cancellationToken)
    {
        var token = await _auth.GetPowerAppsTokenAsync(cancellationToken).ConfigureAwait(false);
        using var http = _httpFactory.CreateClient("LinkkPp");
        http.Timeout = TimeSpan.FromMinutes(15);

        // Step 1: generate resource storage SAS URL. Try regional Power
        // Apps API first (where the env is hosted), then global fallbacks.
        var region = (environment.Region ?? "europe").ToLowerInvariant().Replace(" ", "");
        var endpointBases = new[]
        {
            $"https://{region}.api.powerapps.com/providers/Microsoft.PowerApps/environments/{Uri.EscapeDataString(environment.Id)}",
            $"https://{region}.api.powerapps.com/providers/Microsoft.BusinessAppPlatform/scopes/admin/environments/{Uri.EscapeDataString(environment.Id)}",
            $"https://api.powerapps.com/providers/Microsoft.BusinessAppPlatform/scopes/admin/environments/{Uri.EscapeDataString(environment.Id)}",
            $"https://api.bap.microsoft.com/providers/Microsoft.BusinessAppPlatform/scopes/admin/environments/{Uri.EscapeDataString(environment.Id)}",
            $"https://api.powerapps.com/providers/Microsoft.PowerApps/scopes/admin/environments/{Uri.EscapeDataString(environment.Id)}",
            $"https://api.powerapps.com/providers/Microsoft.PowerApps/environments/{Uri.EscapeDataString(environment.Id)}",
        };
        _logger.LogInformation("importPackage probing endpoints for region '{Region}'", region);
        string? uploadUrl = null;
        string? successfulBase = null;
        foreach (var baseUrl in endpointBases)
        foreach (var ver in new[] { "2016-11-01", "2018-01-01" })
        {
            var storageUrl = $"{baseUrl}/generateResourceStorage?api-version={ver}";
            using var sreq = new HttpRequestMessage(HttpMethod.Post, storageUrl);
            sreq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            sreq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            sreq.Content = new StringContent("{}", Encoding.UTF8, "application/json");
            using var sresp = await http.SendAsync(sreq, cancellationToken).ConfigureAwait(false);
            var sbody = await sresp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (sresp.IsSuccessStatusCode)
            {
                using var sdoc = JsonDocument.Parse(sbody);
                uploadUrl = GetString(sdoc.RootElement, "sharedAccessSignature");
                if (!string.IsNullOrEmpty(uploadUrl))
                {
                    _logger.LogInformation("generateResourceStorage OK via {Base} api-version={Ver}", baseUrl, ver);
                    successfulBase = baseUrl;
                    break;
                }
            }
            else
            {
                _logger.LogInformation("generateResourceStorage {Base} api-version={Ver} → {Code}",
                    baseUrl, ver, (int)sresp.StatusCode);
            }
        }
        if (string.IsNullOrEmpty(uploadUrl) || successfulBase is null)
        {
            throw new InvalidOperationException(
                "generateResourceStorage failed on all known endpoint variants. Microsoft may have moved the endpoint again.");
        }

        // Step 2: PUT the package zip to the SAS URL.
        var uploadTargetUri = uploadUrl!.Contains('?', StringComparison.Ordinal)
            ? InsertFileSegment(uploadUrl, "package.zip")
            : uploadUrl;
        using (var ureq = new HttpRequestMessage(HttpMethod.Put, uploadTargetUri))
        {
            ureq.Content = new ByteArrayContent(packageZip);
            ureq.Content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
            ureq.Headers.Add("x-ms-blob-type", "BlockBlob");
            using var uresp = await http.SendAsync(ureq, cancellationToken).ConfigureAwait(false);
            if (!uresp.IsSuccessStatusCode)
            {
                var ebody = await uresp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                _logger.LogWarning("package upload {Code}: {Body}", (int)uresp.StatusCode, Truncate(ebody, 400));
                throw new InvalidOperationException($"package blob PUT {(int)uresp.StatusCode}");
            }
        }

        // Step 3: POST importPackage. Body has packageLink + a resources
        // dict describing what to create / update. For a fresh canvas app
        // import we pass selectedCreationType=New and rely on MS to
        // generate a new GUID. Use the same base path that worked for
        // generateResourceStorage above — these endpoints are co-located.
        var importUrl = $"{successfulBase}/importPackage?api-version=2016-11-01";

        // Discover the resources inside the uploaded package by calling
        // listImportPackageResources first (MS's preflight). Some tenants
        // require this; on others a minimal body works.
        var importPayload = JsonSerializer.Serialize(new
        {
            packageLink = new { value = uploadTargetUri },
            details = new
            {
                displayName = targetDisplayName,
                description = "Imported by LINKK",
                creator = "LINKK",
            },
        });

        string? importStatusUrl = null;
        string? importInlineBody = null;
        using (var ireq = new HttpRequestMessage(HttpMethod.Post, importUrl))
        {
            ireq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            ireq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            ireq.Content = new StringContent(importPayload, Encoding.UTF8, "application/json");
            using var iresp = await http.SendAsync(ireq, cancellationToken).ConfigureAwait(false);
            importInlineBody = await iresp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!iresp.IsSuccessStatusCode && (int)iresp.StatusCode != 202)
            {
                _logger.LogWarning("importPackage {Code}: {Body}", (int)iresp.StatusCode, Truncate(importInlineBody, 600));
                throw new InvalidOperationException($"importPackage {(int)iresp.StatusCode}: {Truncate(importInlineBody, 300)}");
            }
            if (iresp.Headers.Location is { } loc) importStatusUrl = loc.ToString();
        }

        // Step 4: poll the import operation. Returns the new resource list.
        var newAppId = await PollImportStatusAsync(http, importStatusUrl, importInlineBody, token, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(newAppId))
        {
            throw new InvalidOperationException("importPackage succeeded but no new app id could be extracted.");
        }
        _logger.LogInformation("Imported canvas app on env {Env}: new id={AppId}", environment.DisplayName, newAppId);
        return newAppId!;
    }

    /// <summary>
    /// Walk an exportPackage response to find the packageLink (the SAS
    /// URL pointing at the produced zip). Schema varies: sometimes top-
    /// level, sometimes nested under "properties" or "result".
    /// </summary>
    private static string? TryReadPackageLink(JsonElement root)
    {
        if (root.TryGetProperty("packageLink", out var pl))
        {
            if (pl.ValueKind == JsonValueKind.String) return pl.GetString();
            if (pl.ValueKind == JsonValueKind.Object && pl.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.String)
                return v.GetString();
        }
        if (root.TryGetProperty("properties", out var props) && props.ValueKind == JsonValueKind.Object)
        {
            return TryReadPackageLink(props);
        }
        return null;
    }

    private async Task<string?> PollExportStatusAsync(
        HttpClient http, string statusUrl, string token, CancellationToken cancellationToken)
    {
        var start = DateTime.UtcNow;
        while (DateTime.UtcNow - start < TimeSpan.FromMinutes(10))
        {
            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
            using var req = new HttpRequestMessage(HttpMethod.Get, statusUrl);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var resp = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogDebug("export poll {Code}: {Body}", (int)resp.StatusCode, Truncate(body, 200));
                continue;
            }
            using var doc = JsonDocument.Parse(body);
            var status = GetString(doc.RootElement, "status");
            if (string.Equals(status, "Succeeded", StringComparison.OrdinalIgnoreCase))
            {
                return TryReadPackageLink(doc.RootElement);
            }
            if (string.Equals(status, "Failed", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"exportPackage failed: {Truncate(body, 400)}");
            }
        }
        throw new InvalidOperationException("exportPackage timed out after 10 minutes.");
    }

    private async Task<string?> PollImportStatusAsync(
        HttpClient http, string? statusUrl, string? inlineBody, string token, CancellationToken cancellationToken)
    {
        // First check inline body — some tenants return the final state in
        // the initial response with no Location header.
        if (!string.IsNullOrEmpty(inlineBody))
        {
            try
            {
                using var idoc = JsonDocument.Parse(inlineBody);
                var inlineId = ExtractFirstAppIdFromResources(idoc.RootElement);
                if (!string.IsNullOrEmpty(inlineId)) return inlineId;
            }
            catch { /* fallthrough to poll */ }
        }
        if (string.IsNullOrEmpty(statusUrl))
        {
            return null;
        }
        var start = DateTime.UtcNow;
        while (DateTime.UtcNow - start < TimeSpan.FromMinutes(15))
        {
            await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
            using var req = new HttpRequestMessage(HttpMethod.Get, statusUrl);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var resp = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogDebug("import poll {Code}: {Body}", (int)resp.StatusCode, Truncate(body, 200));
                continue;
            }
            using var doc = JsonDocument.Parse(body);
            var status = GetString(doc.RootElement, "status");
            if (string.Equals(status, "Succeeded", StringComparison.OrdinalIgnoreCase))
            {
                return ExtractFirstAppIdFromResources(doc.RootElement);
            }
            if (string.Equals(status, "Failed", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"importPackage failed: {Truncate(body, 400)}");
            }
        }
        throw new InvalidOperationException("importPackage timed out.");
    }

    /// <summary>
    /// importPackage response includes a "resources" dict where each
    /// entry has a "creationType" + the new resource's id under
    /// "result.name" or similar. We pick the first Microsoft.PowerApps/apps
    /// resource and return its new id.
    /// </summary>
    private static string? ExtractFirstAppIdFromResources(JsonElement root)
    {
        if (!root.TryGetProperty("resources", out var resources)
            || resources.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        foreach (var prop in resources.EnumerateObject())
        {
            var entry = prop.Value;
            if (entry.ValueKind != JsonValueKind.Object) continue;
            // Try multiple shapes:
            //   { "type": "Microsoft.PowerApps/apps", "name": "<guid>" }
            //   { "type": "Microsoft.PowerApps/apps", "id": "/providers/.../apps/<guid>" }
            //   { "type": "Microsoft.PowerApps/apps", "details": { "appId": "<guid>" } }
            var type = GetString(entry, "type");
            if (type is not null && !type.Contains("Microsoft.PowerApps/apps", StringComparison.OrdinalIgnoreCase))
                continue;
            var name = GetString(entry, "name");
            if (!string.IsNullOrEmpty(name) && Guid.TryParse(name, out _)) return name;
            var id = GetString(entry, "id");
            if (!string.IsNullOrEmpty(id))
            {
                var slash = id!.LastIndexOf('/');
                var tail = slash >= 0 ? id[(slash + 1)..] : id;
                if (Guid.TryParse(tail, out _)) return tail;
            }
            if (entry.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Object)
            {
                var aid = GetString(details, "appId") ?? GetString(details, "id");
                if (!string.IsNullOrEmpty(aid) && Guid.TryParse(aid, out _)) return aid;
            }
        }
        return null;
    }

    /// <summary>
    /// Inserts a file segment into a SAS URL right before the query string,
    /// turning <c>https://x.blob.core.windows.net/cont?sig=...</c> into
    /// <c>https://x.blob.core.windows.net/cont/document.msapp?sig=...</c>.
    /// Different Power Apps tenants return slightly different SAS shapes;
    /// we normalize so the PUT lands on a well-formed blob URL.
    /// </summary>
    private static string InsertFileSegment(string sasUrl, string fileName)
    {
        var qIdx = sasUrl.IndexOf('?');
        if (qIdx < 0) return sasUrl + "/" + fileName;
        var prefix = sasUrl[..qIdx].TrimEnd('/');
        var query = sasUrl[qIdx..];
        return $"{prefix}/{fileName}{query}";
    }

    private static string? GetString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string Truncate(string s, int n) => s.Length <= n ? s : s[..n] + "…";
}
