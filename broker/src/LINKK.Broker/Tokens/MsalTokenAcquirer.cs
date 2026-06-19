using System.Collections.Concurrent;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Identity.Client;

namespace LINKK.Broker.Tokens;

/// <summary>
/// Builds one <see cref="IConfidentialClientApplication"/> per client tenant
/// (authority differs per tenant). MSAL's in-memory app token cache handles
/// per-(authority,scope) caching and refresh, so the broker holds no manual
/// token cache.
/// </summary>
public sealed class MsalTokenAcquirer : ITokenAcquirer
{
    private readonly string _publisherAppId;
    private readonly Func<X509Certificate2> _certProvider;
    private readonly ConcurrentDictionary<Guid, IConfidentialClientApplication> _apps = new();

    public MsalTokenAcquirer(string publisherAppId, Func<X509Certificate2> certProvider)
    {
        _publisherAppId = publisherAppId;
        _certProvider = certProvider;
    }

    public async Task<MintedToken> AcquireAsync(Guid tenantId, string scope, CancellationToken ct)
    {
        var app = _apps.GetOrAdd(tenantId, tid =>
            ConfidentialClientApplicationBuilder.Create(_publisherAppId)
                .WithCertificate(_certProvider(), sendX5C: true)
                .WithAuthority($"https://login.microsoftonline.com/{tid:D}")
                .Build());

        var result = await app.AcquireTokenForClient(new[] { scope })
            .ExecuteAsync(ct)
            .ConfigureAwait(false);

        return new MintedToken(result.AccessToken, result.ExpiresOn);
    }
}
