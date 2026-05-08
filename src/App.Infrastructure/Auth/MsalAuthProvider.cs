using Microsoft.Extensions.Logging;
using LINKK.Domain;

namespace LINKK.Infrastructure.Auth;

/// <summary>
/// Phase 0 stub. Real implementation (Phase 1) will:
///   - Build a ConfidentialClientApplication with X509 certificate when thumbprint is set
///   - Build a PublicClientApplication with WAM broker / EmbeddedWebView fallback when delegated
///   - Cache tokens in DPAPI / Keychain / libsecret via Microsoft.Identity.Client.Extensions.Msal
/// </summary>
public sealed class MsalAuthProvider : IAuthProvider
{
    private readonly ILogger<MsalAuthProvider> _logger;

    public MsalAuthProvider(ILogger<MsalAuthProvider> logger)
    {
        _logger = logger;
    }

    public Task<string> GetAccessTokenAsync(TenantConnection connection, string resourceUri, CancellationToken cancellationToken)
    {
        _logger.LogDebug("Stub: would acquire token for tenant {TenantId} resource {Resource}", connection.TenantId, resourceUri);
        throw new NotImplementedException("Phase 0 stub — implemented in Phase 1.");
    }
}
