using System.Data;
using Dapper;

namespace LINKK.Broker.Data;

public sealed class SqlBrokerStore : IBrokerStore
{
    private readonly Func<IDbConnection> _connect;

    public SqlBrokerStore(Func<IDbConnection> connectionFactory) => _connect = connectionFactory;

    public async Task<Licensee?> FindLicenseeByApiKeyHashAsync(string hash, CancellationToken ct)
    {
        using var c = _connect();
        return await c.QuerySingleOrDefaultAsync<Licensee>(
            @"SELECT l.Id, l.Name, l.Status, l.CreatedAtUnix
              FROM Licensee l JOIN ApiKey k ON k.LicenseeId = l.Id
              WHERE k.Hash = @hash AND k.RevokedAtUnix IS NULL AND l.Status = 'active'",
            new { hash });
    }

    public async Task UpsertTenantAuthzAsync(Guid licenseeId, Guid tenantId, string role, long consentedAtUnix, CancellationToken ct)
    {
        using var c = _connect();
        // Delete-then-insert keeps it portable (no MERGE / ON CONFLICT dialect split).
        await c.ExecuteAsync(
            "DELETE FROM TenantAuthz WHERE LicenseeId=@l AND TenantId=@t;",
            new { l = licenseeId.ToString(), t = tenantId.ToString() });
        await c.ExecuteAsync(
            @"INSERT INTO TenantAuthz(LicenseeId,TenantId,Role,ConsentedAtUnix,RevokedAtUnix)
              VALUES(@l,@t,@r,@c,NULL);",
            new { l = licenseeId.ToString(), t = tenantId.ToString(), r = role, c = consentedAtUnix });
    }

    public async Task<TenantAuthz?> FindTenantAuthzAsync(Guid licenseeId, Guid tenantId, CancellationToken ct)
    {
        using var c = _connect();
        return await c.QuerySingleOrDefaultAsync<TenantAuthz>(
            @"SELECT LicenseeId, TenantId, Role, ConsentedAtUnix, RevokedAtUnix
              FROM TenantAuthz
              WHERE LicenseeId=@l AND TenantId=@t AND RevokedAtUnix IS NULL",
            new { l = licenseeId.ToString(), t = tenantId.ToString() });
    }

    public async Task<IReadOnlyList<TenantAuthz>> ListTenantAuthzAsync(Guid licenseeId, CancellationToken ct)
    {
        using var c = _connect();
        var rows = await c.QueryAsync<TenantAuthz>(
            @"SELECT LicenseeId, TenantId, Role, ConsentedAtUnix, RevokedAtUnix
              FROM TenantAuthz WHERE LicenseeId=@l AND RevokedAtUnix IS NULL",
            new { l = licenseeId.ToString() });
        return rows.ToList();
    }

    public async Task RevokeTenantAuthzAsync(Guid licenseeId, Guid tenantId, long revokedAtUnix, CancellationToken ct)
    {
        using var c = _connect();
        await c.ExecuteAsync(
            "UPDATE TenantAuthz SET RevokedAtUnix=@rv WHERE LicenseeId=@l AND TenantId=@t;",
            new { rv = revokedAtUnix, l = licenseeId.ToString(), t = tenantId.ToString() });
    }

    public async Task AddMintAuditAsync(MintAuditEntry entry, CancellationToken ct)
    {
        using var c = _connect();
        await c.ExecuteAsync(
            @"INSERT INTO MintAudit(Id,LicenseeId,TenantId,Resource,AtUnix)
              VALUES(@Id,@LicenseeId,@TenantId,@Resource,@AtUnix);",
            new
            {
                Id = entry.Id.ToString(),
                LicenseeId = entry.LicenseeId.ToString(),
                TenantId = entry.TenantId.ToString(),
                entry.Resource,
                entry.AtUnix,
            });
    }
}
