namespace LINKK.Broker.Tokens;

public interface ITokenMinter
{
    Task<MintedToken> MintAsync(Guid tenantId, string resource, CancellationToken ct);
}
