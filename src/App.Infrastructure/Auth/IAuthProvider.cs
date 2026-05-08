using LINKK.Domain;

namespace LINKK.Infrastructure.Auth;

public interface IAuthProvider
{
    /// <summary>
    /// Acquire an access token for the specified tenant and resource (Graph or SharePoint).
    /// Uses certificate-based app-only auth when a thumbprint is provided on the connection,
    /// otherwise falls back to delegated interactive auth via MSAL.
    /// </summary>
    Task<string> GetAccessTokenAsync(TenantConnection connection, string resourceUri, CancellationToken cancellationToken);
}
