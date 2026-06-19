using LINKK.Broker.Auth;
using LINKK.Broker.Contracts;
using LINKK.Broker.Data;
using LINKK.Broker.Tokens;

namespace LINKK.Broker.Endpoints;

public static class TokenEndpoints
{
    public static void MapTokenEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/token", async (
            TokenRequest req,
            HttpRequest http,
            IApiKeyAuthenticator authn,
            ITenantAuthorizer authz,
            ITokenMinter minter,
            IBrokerStore store,
            IClock clock,
            ILoggerFactory logs,
            CancellationToken ct) =>
        {
            var log = logs.CreateLogger("TokenEndpoint");

            var apiKey = http.Headers["X-Api-Key"].ToString();
            var licensee = await authn.AuthenticateAsync(apiKey, ct);
            if (licensee is null) return Results.Unauthorized();

            if (!await authz.IsAuthorizedAsync(licensee.Id, req.TenantId, ct))
                return Results.Json(new { error = "tenant_not_authorized" }, statusCode: 403);

            MintedToken token;
            try
            {
                token = await minter.MintAsync(req.TenantId, req.Resource, ct);
            }
            catch (ArgumentException ex)
            {
                return Results.Json(new { error = "invalid_resource", detail = ex.Message }, statusCode: 400);
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Mint failed for tenant {Tenant}", req.TenantId);
                return Results.Json(new { error = "mint_failed" }, statusCode: 502);
            }

            await store.AddMintAuditAsync(
                new MintAuditEntry(Guid.NewGuid(), licensee.Id, req.TenantId, req.Resource.TrimEnd('/'), clock.NowUnix),
                ct);

            return Results.Ok(new TokenResponse(token.AccessToken, token.ExpiresOn));
        });
    }
}
