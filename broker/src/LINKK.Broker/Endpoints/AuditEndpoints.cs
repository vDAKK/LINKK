using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using LINKK.Broker.Auth;
using LINKK.Broker.Contracts;
using LINKK.Broker.Tokens;

namespace LINKK.Broker.Endpoints;

public static class AuditEndpoints
{
    public static void MapAuditEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/audit/sign", async (
            SignRequest req,
            HttpRequest http,
            IApiKeyAuthenticator authn,
            ICertificateProvider certs,
            CancellationToken ct) =>
        {
            var apiKey = http.Headers["X-Api-Key"].ToString();
            var licensee = await authn.AuthenticateAsync(apiKey, ct);
            if (licensee is null) return Results.Unauthorized();

            if (string.IsNullOrWhiteSpace(req.Digest))
                return Results.Json(new { error = "invalid_digest" }, statusCode: 400);

            var cert = certs.Get();
            using var rsa = cert.GetRSAPrivateKey()
                ?? throw new InvalidOperationException("Signing certificate has no RSA private key.");
            var sig = rsa.SignData(Encoding.UTF8.GetBytes(req.Digest),
                HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

            return Results.Ok(new SignResponse(
                Convert.ToBase64String(sig), cert.Thumbprint, "RS256"));
        });
    }
}
