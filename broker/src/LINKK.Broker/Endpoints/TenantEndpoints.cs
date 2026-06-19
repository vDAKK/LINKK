using LINKK.Broker.Auth;
using LINKK.Broker.Contracts;
using LINKK.Broker.Data;

namespace LINKK.Broker.Endpoints;

public static class TenantEndpoints
{
    public static void MapTenantEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/tenants", async (
            HttpRequest http, IApiKeyAuthenticator authn, IBrokerStore store, CancellationToken ct) =>
        {
            var licensee = await authn.AuthenticateAsync(http.Headers["X-Api-Key"].ToString(), ct);
            if (licensee is null) return Results.Unauthorized();

            var rows = await store.ListTenantAuthzAsync(licensee.Id, ct);
            var infos = rows.Select(r => new TenantInfo(r.TenantId, r.Role, r.ConsentedAtUnix)).ToArray();
            return Results.Ok(infos);
        });

        app.MapDelete("/tenants/{id:guid}", async (
            Guid id, HttpRequest http, IApiKeyAuthenticator authn, IBrokerStore store, IClock clock, CancellationToken ct) =>
        {
            var licensee = await authn.AuthenticateAsync(http.Headers["X-Api-Key"].ToString(), ct);
            if (licensee is null) return Results.Unauthorized();

            await store.RevokeTenantAuthzAsync(licensee.Id, id, clock.NowUnix, ct);
            return Results.NoContent();
        });
    }
}
