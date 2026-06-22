using System.Net.Http.Headers;
using LINKK.Domain;
using PnP.Core.Services;

namespace LINKK.Infrastructure.SharePoint;

/// <summary>
/// PnP.Core <see cref="IAuthenticationProvider"/> that delegates token
/// acquisition to <see cref="ISharePointTokenProvider"/> (implemented by
/// the Power Platform auth singleton).
///
/// Why this exists: PnP.Core's stock <c>InteractiveAuthenticationProvider</c>
/// creates its own MSAL public-client with its own token cache. The Power
/// Platform auth path does the same. Two MSAL clients = two caches = two
/// popups even when both are configured with the same app registration —
/// which is exactly the friction the user reported. By routing PnP.Core
/// through this provider, every SharePoint REST call goes through the
/// SAME MSAL client + cache as BAP / PowerApps / Graph: one popup, one
/// consent, one cached account.
///
/// Prerequisite: the user's app reg must have SharePoint delegated
/// permissions (otherwise the popup fails — same constraint as before).
/// </summary>
public sealed class SharedMsalAuthProvider : IAuthenticationProvider
{
    private readonly ISharePointTokenProvider _tokens;
    private readonly Guid _tenantId;
    private readonly Guid _appClientId;

    public SharedMsalAuthProvider(ISharePointTokenProvider tokens, Guid tenantId, Guid appClientId = default)
    {
        _tokens = tokens;
        _tenantId = tenantId;
        _appClientId = appClientId;
    }

    public async Task AuthenticateRequestAsync(Uri resource, HttpRequestMessage request)
    {
        var token = await GetAccessTokenAsync(resource).ConfigureAwait(false);
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
    }

    public Task<string> GetAccessTokenAsync(Uri resource, string[] scopes) => GetAccessTokenAsync(resource);

    public Task<string> GetAccessTokenAsync(Uri resource)
    {
        var spHost = $"{resource.Scheme}://{resource.Host}";
        return _tokens.GetSharePointTokenAsync(spHost, _tenantId, _appClientId, CancellationToken.None);
    }
}
