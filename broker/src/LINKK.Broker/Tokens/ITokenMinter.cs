namespace LINKK.Broker.Tokens;

public interface ITokenMinter
{
    Task<MintedToken> MintAsync(Guid tenantId, string spHost, CancellationToken ct);
}
