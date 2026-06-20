using LINKK.Domain;

namespace LINKK.Workers.Identity;

public interface ISharePointPrincipalEnsurer
{
    /// <summary>EnsureUser on the target web; returns the target login name or null.</summary>
    Task<string?> EnsureAsync(TenantConnection target, string loginOrUpn, CancellationToken ct);
}
