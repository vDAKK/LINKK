namespace LINKK.Broker.Tokens;

/// <summary>Thin MSAL boundary: acquire one app-only token for a tenant + scope.</summary>
public interface ITokenAcquirer
{
    Task<MintedToken> AcquireAsync(Guid tenantId, string scope, CancellationToken ct);
}
