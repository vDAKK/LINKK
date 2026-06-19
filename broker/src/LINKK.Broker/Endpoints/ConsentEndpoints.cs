using LINKK.Broker.Auth;
using LINKK.Broker.Config;
using LINKK.Broker.Data;
using Microsoft.Extensions.Options;

namespace LINKK.Broker.Endpoints;

public static class ConsentEndpoints
{
    private static readonly string[] ValidRoles = ["source", "target"];

    public static void MapConsentEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/consent/start", async (
            string role,
            string host,
            HttpRequest http,
            IApiKeyAuthenticator authn,
            IStateProtector protector,
            IClock clock,
            IOptions<BrokerOptions> opts,
            CancellationToken ct) =>
        {
            // Read API key from header first; fall back to query param so the
            // desktop can launch this URL in the system browser (which cannot
            // set custom headers). Security note: the key then appears in the
            // consent URL (browser history); acceptable for slice 1, to be
            // replaced by a one-time consent ticket later.
            var apiKey = http.Headers["X-Api-Key"].ToString();
            if (string.IsNullOrEmpty(apiKey)) apiKey = http.Query["apiKey"].ToString();
            var licensee = await authn.AuthenticateAsync(apiKey, ct);
            if (licensee is null) return Results.Unauthorized();

            if (!ValidRoles.Contains(role)) return Results.BadRequest(new { error = "invalid_role" });
            if (!Uri.TryCreate(host.TrimEnd('/'), UriKind.Absolute, out var hostUri)
                || hostUri.Scheme != Uri.UriSchemeHttps)
                return Results.BadRequest(new { error = "invalid_host" });

            var o = opts.Value;
            var nonce = Guid.NewGuid().ToString("N");
            var state = protector.Protect(new ConsentState(licensee.Id, role, nonce, clock.NowUnix));

            var scope = Uri.EscapeDataString($"{hostUri.GetLeftPart(UriPartial.Authority)}/.default");
            var url =
                "https://login.microsoftonline.com/organizations/v2.0/adminconsent" +
                $"?client_id={Uri.EscapeDataString(o.PublisherAppId)}" +
                $"&redirect_uri={Uri.EscapeDataString(o.RedirectUri)}" +
                $"&scope={scope}" +
                $"&state={Uri.EscapeDataString(state)}";

            return Results.Redirect(url);
        });

        app.MapGet("/consent/callback", async (
            HttpRequest http,
            IStateProtector protector,
            IBrokerStore store,
            IClock clock,
            IOptions<BrokerOptions> opts,
            CancellationToken ct) =>
        {
            var q = http.Query;
            var state = q["state"].ToString();
            var adminConsent = q["admin_consent"].ToString();
            var tenant = q["tenant"].ToString();
            var error = q["error"].ToString();

            if (!protector.TryUnprotect(state, opts.Value.StateMaxAge, clock.NowUnix, out var parsed)
                || parsed is null)
                return Results.Content(Html("Échec : state invalide ou expiré."), "text/html", null, 400);

            if (!string.IsNullOrEmpty(error) || !string.Equals(adminConsent, "True", StringComparison.OrdinalIgnoreCase))
                return Results.Content(Html($"Consentement refusé ou annulé ({error})."), "text/html", null, 400);

            if (!Guid.TryParse(tenant, out var tenantId))
                return Results.Content(Html("Échec : tenant manquant."), "text/html", null, 400);

            await store.UpsertTenantAuthzAsync(parsed.LicenseeId, tenantId, parsed.Role, clock.NowUnix, ct);
            return Results.Content(Html($"Tenant {tenantId} autorisé. Vous pouvez fermer cette fenêtre."), "text/html");
        });
    }

    private static string Html(string body)
        => $"<!doctype html><html><body style='font-family:sans-serif'><p>{body}</p></body></html>";
}
