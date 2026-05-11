using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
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
    private readonly IHttpClientFactory _httpFactory;
    private readonly ILogger<PowerPlatformDiscoveryService> _logger;

    public PowerPlatformDiscoveryService(
        IPowerPlatformAuth auth,
        IHttpClientFactory httpFactory,
        ILogger<PowerPlatformDiscoveryService> logger)
    {
        _auth = auth;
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

    public async Task<IReadOnlyList<SharePointListSummary>> ListSiteListsAsync(string siteUrl, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(siteUrl)) return [];
        if (!Uri.TryCreate(siteUrl.Trim(), UriKind.Absolute, out var uri)) return [];

        var token = await _auth.GetGraphTokenAsync(cancellationToken).ConfigureAwait(false);

        // Graph addresses a site by hostname + the server-relative path
        // segments split with colons:
        //   /v1.0/sites/{host}:/sites/{slug}:
        // The trailing colon is mandatory — Graph treats omitting it as
        // "get me the root of the host" instead.
        var path = uri.AbsolutePath.TrimStart('/').TrimEnd('/');
        var siteAddr = string.IsNullOrEmpty(path)
            ? uri.Host
            : $"{uri.Host}:/{path}:";
        var lookupUrl = $"https://graph.microsoft.com/v1.0/sites/{siteAddr}?$select=id";

        using var http = _httpFactory.CreateClient("LinkkPp");

        string siteId;
        using (var req = new HttpRequestMessage(HttpMethod.Get, lookupUrl))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var resp = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogWarning("Graph site lookup {Code} for {Url}: {Body}", (int)resp.StatusCode, siteUrl, Truncate(body, 300));
                return [];
            }
            using var doc = JsonDocument.Parse(body);
            siteId = GetString(doc.RootElement, "id") ?? "";
            if (string.IsNullOrEmpty(siteId)) return [];
        }

        // Now the lists. $select keeps the payload focused on what the picker
        // needs (id + displayName + the list template so we can split lists
        // from doc libraries). Hidden system lists are filtered server-side.
        var listsUrl = $"https://graph.microsoft.com/v1.0/sites/{Uri.EscapeDataString(siteId)}/lists?$select=id,name,displayName,list&$top=200";
        var result = new List<SharePointListSummary>();
        using var lreq = new HttpRequestMessage(HttpMethod.Get, listsUrl);
        lreq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        lreq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var lresp = await http.SendAsync(lreq, cancellationToken).ConfigureAwait(false);
        var lbody = await lresp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!lresp.IsSuccessStatusCode)
        {
            _logger.LogWarning("Graph lists fetch {Code} for site {Id}: {Body}", (int)lresp.StatusCode, siteId, Truncate(lbody, 300));
            return result;
        }
        using var ldoc = JsonDocument.Parse(lbody);
        if (ldoc.RootElement.TryGetProperty("value", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                var id = GetString(item, "id");
                if (string.IsNullOrEmpty(id)) continue;
                var name = GetString(item, "displayName") ?? GetString(item, "name") ?? id;
                string? template = null;
                if (item.TryGetProperty("list", out var listEl) && listEl.ValueKind == JsonValueKind.Object)
                    template = GetString(listEl, "template");
                result.Add(new SharePointListSummary(id, name, template));
            }
        }
        return result;
    }

    private static string? GetString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string Truncate(string s, int n) => s.Length <= n ? s : s[..n] + "…";
}
