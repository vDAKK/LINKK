using LINKK.Domain;
using PnP.Core.Services;

namespace LINKK.Infrastructure.SharePoint;

public interface IPnPContextProvider
{
    /// <summary>
    /// Returns a cached PnPContext for the given connection, or creates a new one
    /// (which will trigger interactive auth on first use).
    /// </summary>
    Task<PnPContext> GetOrCreateAsync(TenantConnection connection, CancellationToken cancellationToken);

    Task DisconnectAsync(TenantConnection connection);

    /// <summary>
    /// Drops the cached PnPContext for the given connection without disposing
    /// the auth provider. The next <see cref="GetOrCreateAsync"/> call will
    /// build a fresh context. MSAL keeps the token cache, so this does NOT
    /// trigger a re-sign-in popup.
    ///
    /// Used after a list copy to recover from PnP.Core 1.15 internal-state
    /// corruption: when one list's items enumeration fails on the recurring
    /// FORMS enum bug, the context's Web.Lists collection becomes unusable
    /// (even Count() throws), poisoning every subsequent list copy on that
    /// connection. A reset between list copies sidesteps the rot.
    /// </summary>
    Task ResetAsync(TenantConnection connection);
}
