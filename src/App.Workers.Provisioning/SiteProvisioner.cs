using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using LINKK.Domain;
using LINKK.Infrastructure.SharePoint;
using Microsoft.Extensions.Logging;

namespace LINKK.Workers.Provisioning;

/// <summary>
/// Calls SharePoint's <c>/_api/SPSiteManager/Create</c> directly via
/// HTTP. We use raw REST (not PnP.Core's SiteCollectionManager) because:
///   - The endpoint is stable, well-documented, and avoids pulling more
///     of PnP.Core's site-collection abstractions into the build.
///   - Auth piggybacks on <see cref="IPnPContextProvider"/> — the user
///     is already MSAL-authenticated for any site on the tenant, and
///     SPSiteManager/Create accepts that same token.
///   - The response shape (SiteStatus polling) is small enough to handle
///     inline without a heavier client.
/// </summary>
public sealed class SiteProvisioner : ISiteProvisioner
{
    private readonly IPnPContextProvider _contexts;
    private readonly IHttpClientFactory _httpFactory;
    private readonly ILogger<SiteProvisioner> _logger;

    public SiteProvisioner(
        IPnPContextProvider contexts,
        IHttpClientFactory httpFactory,
        ILogger<SiteProvisioner> logger)
    {
        _contexts = contexts;
        _httpFactory = httpFactory;
        _logger = logger;
    }

    public async Task<Uri> CreateModernSiteAsync(SiteCreationRequest request, CancellationToken cancellationToken)
    {
        if (request is null) throw new ArgumentNullException(nameof(request));
        if (string.IsNullOrWhiteSpace(request.DisplayName))
            throw new ArgumentException("DisplayName required", nameof(request));

        // Acquire an existing PnP context against the user's chosen admin
        // tenant URL — we only need its AuthenticationProvider. The
        // SPSiteManager endpoint lives on the tenant ROOT, so we hit
        // {scheme}://{host}/_api/SPSiteManager/Create regardless of the
        // context's site path.
        var ctx = await _contexts.GetOrCreateAsync(request.AdminContextConnection, cancellationToken).ConfigureAwait(false);
        var tenantRoot = new Uri($"{request.NewSiteUrl.Scheme}://{request.NewSiteUrl.Host}");
        var createUrl = new Uri(tenantRoot, "/_api/SPSiteManager/Create");

        // SPSiteManager templates:
        //   SITEPAGEPUBLISHING#0 = Communication site
        //   STS#3                 = Modern Team site (no M365 group)
        //   GROUP#0               = Group-connected team (different
        //                           endpoint, not handled here)
        var webTemplate = request.Template switch
        {
            SiteTemplate.Communication => "SITEPAGEPUBLISHING#0",
            SiteTemplate.TeamWithoutGroup => "STS#3",
            _ => throw new ArgumentOutOfRangeException(nameof(request.Template)),
        };

        var payload = new
        {
            request = new
            {
                Title = request.DisplayName,
                Url = request.NewSiteUrl.ToString().TrimEnd('/'),
                Lcid = request.LanguageLcid,
                ShareByEmailEnabled = false,
                Description = "",
                WebTemplate = webTemplate,
                SiteDesignId = "00000000-0000-0000-0000-000000000000",
                Owner = request.OwnerLogin ?? "",
                WebTemplateExtensionId = "00000000-0000-0000-0000-000000000000",
            }
        };
        var json = JsonSerializer.Serialize(payload);

        using var http = _httpFactory.CreateClient("LinkkRest");
        http.Timeout = TimeSpan.FromMinutes(10); // provisioning can be slow first time
        using var req = new HttpRequestMessage(HttpMethod.Post, createUrl);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Add("OData-Version", "4.0");
        await ctx.AuthenticationProvider.AuthenticateRequestAsync(tenantRoot, req).ConfigureAwait(false);
        req.Content = new StringContent(json, Encoding.UTF8, "application/json");

        _logger.LogInformation("Creating modern site '{Title}' at {Url} (template={Template})…",
            request.DisplayName, request.NewSiteUrl, webTemplate);

        using var resp = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            _logger.LogWarning("SPSiteManager/Create failed {Code}: {Body}", (int)resp.StatusCode, Truncate(body, 600));
            throw new InvalidOperationException(
                $"Création du site échouée ({(int)resp.StatusCode}) : {ExtractErrorMessage(body)}");
        }

        // Response shape (Site Designs documentation):
        //   { "SiteId": "<guid>", "SiteStatus": 1|2, "SiteUrl": "https://…" }
        //   SiteStatus = 2 → ready
        //   SiteStatus = 1 → still provisioning, poll Status endpoint
        //   SiteStatus = 3 → error
        using var doc = JsonDocument.Parse(body);
        var status = ReadInt(doc.RootElement, "SiteStatus");
        var siteUrl = ReadString(doc.RootElement, "SiteUrl");
        if (status == 3)
        {
            throw new InvalidOperationException(
                $"SharePoint a refusé la création (SiteStatus=3) : {ExtractErrorMessage(body)}");
        }
        if (string.IsNullOrEmpty(siteUrl))
            throw new InvalidOperationException("Réponse SPSiteManager sans SiteUrl.");

        if (status != 2)
        {
            // Status=1 → poll Status until 2 (ready) or 3 (error). Cap at
            // ~3 minutes (36 × 5s) so we don't hang on a genuinely stuck
            // provisioning; SP normally completes in 10-30s for modern sites.
            await PollStatusAsync(ctx, tenantRoot, siteUrl!, cancellationToken).ConfigureAwait(false);
        }
        _logger.LogInformation("Site provisioned: {Url}", siteUrl);
        return new Uri(siteUrl!);
    }

    private async Task PollStatusAsync(
        PnP.Core.Services.PnPContext ctx, Uri tenantRoot, string siteUrl, CancellationToken cancellationToken)
    {
        var statusUrl = new Uri(tenantRoot, $"/_api/SPSiteManager/Status?url='{Uri.EscapeDataString(siteUrl)}'");
        for (int i = 0; i < 36; i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
            using var http = _httpFactory.CreateClient("LinkkRest");
            using var req = new HttpRequestMessage(HttpMethod.Get, statusUrl);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            await ctx.AuthenticationProvider.AuthenticateRequestAsync(tenantRoot, req).ConfigureAwait(false);
            using var resp = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) continue;
            var body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            var s = ReadInt(doc.RootElement, "SiteStatus");
            if (s == 2) return;
            if (s == 3) throw new InvalidOperationException("Provisioning failed (SiteStatus=3).");
        }
        throw new InvalidOperationException("Provisioning timed out (3 min) — vérifier manuellement.");
    }

    private static int ReadInt(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;

    private static string? ReadString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string ExtractErrorMessage(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var err)
                && err.TryGetProperty("message", out var msg))
            {
                if (msg.ValueKind == JsonValueKind.String) return msg.GetString() ?? body;
                if (msg.ValueKind == JsonValueKind.Object && msg.TryGetProperty("value", out var v)
                    && v.ValueKind == JsonValueKind.String) return v.GetString() ?? body;
            }
        }
        catch { }
        return body.Length > 400 ? body[..400] + "…" : body;
    }

    private static string Truncate(string s, int n) => s.Length <= n ? s : s[..n] + "…";
}
