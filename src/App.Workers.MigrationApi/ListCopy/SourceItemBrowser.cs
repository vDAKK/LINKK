using System.Net.Http.Headers;
using System.Text.Json;
using LINKK.Domain;
using LINKK.Infrastructure.SharePoint;
using Microsoft.Extensions.Logging;

namespace LINKK.Workers.MigrationApi.ListCopy;

/// <summary>
/// Reads source items via raw SharePoint REST (same path the copy pipeline
/// uses) so we sidestep PnP.Core 1.15's FORMS enum-deser bug for lists with
/// non-default ListExperience values. Auth is taken from the shared PnP
/// context's <c>AuthenticationProvider</c> — MSAL token cache stays warm,
/// no extra popup at picker open time.
/// </summary>
public sealed class SourceItemBrowser : ISourceItemBrowser
{
    private readonly IPnPContextProvider _contexts;
    private readonly System.Net.Http.IHttpClientFactory _httpFactory;
    private readonly ILogger<SourceItemBrowser> _logger;

    public SourceItemBrowser(
        IPnPContextProvider contexts,
        System.Net.Http.IHttpClientFactory httpFactory,
        ILogger<SourceItemBrowser> logger)
    {
        _contexts = contexts;
        _httpFactory = httpFactory;
        _logger = logger;
    }

    public async Task<SourceItemPage> BrowseAsync(
        TenantConnection source,
        Guid sourceListId,
        string? searchText,
        string? continuationToken,
        int pageSize,
        CancellationToken cancellationToken)
    {
        if (pageSize <= 0) pageSize = 200;
        if (pageSize > 2000) pageSize = 2000;

        var ctx = await _contexts.GetOrCreateAsync(source, cancellationToken).ConfigureAwait(false);

        string url;
        if (!string.IsNullOrEmpty(continuationToken))
        {
            // Server hands us back an absolute URL — use it verbatim. The
            // token already encodes $select / $top / $skiptoken so we don't
            // re-add anything.
            url = continuationToken;
        }
        else
        {
            var apiBase = $"{ctx.Uri.GetLeftPart(UriPartial.Path).TrimEnd('/')}/_api/Web/Lists(guid'{sourceListId:D}')/Items";
            // Minimal $select — the picker grid only renders these four
            // columns. Editor expanded inline so we get the display name
            // without a second round-trip per row.
            var selectClause = "Id,Title,Modified,Editor/Title";
            var query = new List<string>
            {
                $"$top={pageSize}",
                $"$select={Uri.EscapeDataString(selectClause).Replace("%2C", ",", StringComparison.Ordinal)}",
                "$expand=Editor",
                "$orderby=Id desc",
            };
            if (!string.IsNullOrWhiteSpace(searchText))
            {
                // OData substringof('foo', Title) — case-sensitive on the
                // server side, but SP normalises Title's locale collation
                // for ASCII so this is "good enough" for the picker. We
                // also escape single quotes.
                var safe = searchText.Replace("'", "''");
                query.Add($"$filter={Uri.EscapeDataString($"substringof('{safe}', Title)")}");
            }
            url = $"{apiBase}?{string.Join("&", query)}";
        }

        cancellationToken.ThrowIfCancellationRequested();

        string body;
        using (var http = _httpFactory.CreateClient("LinkkRest"))
        using (var req = new HttpRequestMessage(HttpMethod.Get, url))
        {
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            req.Headers.Add("OData-Version", "");
            await ctx.AuthenticationProvider.AuthenticateRequestAsync(ctx.Uri, req).ConfigureAwait(false);
            using var resp = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
            body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogWarning("Source items browse failed: {Code} {Body}", (int)resp.StatusCode, Truncate(body, 300));
                throw new InvalidOperationException($"REST GET items {(int)resp.StatusCode}");
            }
        }

        using var doc = JsonDocument.Parse(body);
        JsonElement valueArr;
        bool foundArr = false;
        if (doc.RootElement.TryGetProperty("value", out var vEl) && vEl.ValueKind == JsonValueKind.Array)
        {
            valueArr = vEl;
            foundArr = true;
        }
        else if (doc.RootElement.TryGetProperty("d", out var dEl)
                 && dEl.TryGetProperty("results", out var rEl)
                 && rEl.ValueKind == JsonValueKind.Array)
        {
            valueArr = rEl;
            foundArr = true;
        }
        else
        {
            valueArr = default;
        }
        if (!foundArr)
        {
            return new SourceItemPage([], null);
        }

        var rows = new List<SourceItem>(pageSize);
        foreach (var itemEl in valueArr.EnumerateArray())
        {
            int id = 0;
            if (itemEl.TryGetProperty("Id", out var idEl) && idEl.ValueKind == JsonValueKind.Number) id = idEl.GetInt32();
            string title = "";
            if (itemEl.TryGetProperty("Title", out var titleEl) && titleEl.ValueKind == JsonValueKind.String) title = titleEl.GetString() ?? "";
            DateTime? modified = null;
            if (itemEl.TryGetProperty("Modified", out var modEl) && modEl.ValueKind == JsonValueKind.String
                && DateTime.TryParse(modEl.GetString(), out var parsed)) modified = parsed;
            string? editor = null;
            if (itemEl.TryGetProperty("Editor", out var edEl) && edEl.ValueKind == JsonValueKind.Object
                && edEl.TryGetProperty("Title", out var edTitleEl) && edTitleEl.ValueKind == JsonValueKind.String)
            {
                editor = edTitleEl.GetString();
            }
            rows.Add(new SourceItem(id, title, modified, editor));
        }

        // Pagination token: SP REST returns either OData v3 ("__next" inside
        // "d") or v4 ("@odata.nextLink" at the root). We accept both, same
        // as the copy pipeline.
        string? nextToken = null;
        if (doc.RootElement.TryGetProperty("@odata.nextLink", out var nextEl) && nextEl.ValueKind == JsonValueKind.String)
        {
            nextToken = nextEl.GetString();
        }
        else if (doc.RootElement.TryGetProperty("d", out var dRoot)
                 && dRoot.TryGetProperty("__next", out var nEl) && nEl.ValueKind == JsonValueKind.String)
        {
            nextToken = nEl.GetString();
        }

        return new SourceItemPage(rows, nextToken);
    }

    private static string Truncate(string s, int n) => s.Length <= n ? s : s[..n] + "…";
}
