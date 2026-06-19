using System.Data;
using LINKK.Broker.Data;
using Microsoft.Data.Sqlite;

namespace LINKK.Broker.Tests;

public sealed class SqlBrokerStoreTests : IDisposable
{
    private readonly SqliteConnection _keepAlive; // shared in-memory db stays alive while open
    private readonly SqlBrokerStore _store;

    public SqlBrokerStoreTests()
    {
        // One named shared in-memory db; the kept-open connection preserves it.
        const string cs = "Data Source=brokertests;Mode=Memory;Cache=Shared";
        _keepAlive = new SqliteConnection(cs);
        _keepAlive.Open();
        Schema.EnsureCreated(_keepAlive);
        _store = new SqlBrokerStore(() =>
        {
            var c = new SqliteConnection(cs);
            c.Open();
            return c;
        });
    }

    public void Dispose() => _keepAlive.Dispose();

    private async Task<Guid> SeedLicensee(string hash)
    {
        var id = Guid.NewGuid();
        await using var c = new SqliteConnection("Data Source=brokertests;Mode=Memory;Cache=Shared");
        await c.OpenAsync();
        var cmd = c.CreateCommand();
        cmd.CommandText =
            "INSERT INTO Licensee(Id,Name,Status,CreatedAtUnix) VALUES($id,'Acme','active',0);" +
            "INSERT INTO ApiKey(Hash,LicenseeId,CreatedAtUnix) VALUES($h,$id,0);";
        cmd.Parameters.AddWithValue("$id", id.ToString());
        cmd.Parameters.AddWithValue("$h", hash);
        await cmd.ExecuteNonQueryAsync();
        return id;
    }

    [Fact]
    public async Task FindLicenseeByApiKeyHash_returns_active_licensee()
    {
        var id = await SeedLicensee("hash-aaa");
        var lic = await _store.FindLicenseeByApiKeyHashAsync("hash-aaa", default);
        lic.Should().NotBeNull();
        lic!.Id.Should().Be(id);
    }

    [Fact]
    public async Task FindLicenseeByApiKeyHash_unknown_returns_null()
        => (await _store.FindLicenseeByApiKeyHashAsync("nope", default)).Should().BeNull();

    [Fact]
    public async Task Upsert_then_Find_tenant_authz_roundtrips()
    {
        var id = await SeedLicensee("hash-bbb");
        var tenant = Guid.NewGuid();
        await _store.UpsertTenantAuthzAsync(id, tenant, "target", 123, default);

        var authz = await _store.FindTenantAuthzAsync(id, tenant, default);
        authz.Should().NotBeNull();
        authz!.Role.Should().Be("target");
        authz.RevokedAtUnix.Should().BeNull();
    }

    [Fact]
    public async Task Revoked_tenant_authz_is_not_returned_as_active()
    {
        var id = await SeedLicensee("hash-ccc");
        var tenant = Guid.NewGuid();
        await _store.UpsertTenantAuthzAsync(id, tenant, "source", 1, default);
        await _store.RevokeTenantAuthzAsync(id, tenant, 2, default);

        (await _store.FindTenantAuthzAsync(id, tenant, default)).Should().BeNull();
    }

    [Fact]
    public async Task List_returns_only_active_authz_for_licensee()
    {
        var id = await SeedLicensee("hash-ddd");
        var t1 = Guid.NewGuid();
        var t2 = Guid.NewGuid();
        await _store.UpsertTenantAuthzAsync(id, t1, "source", 1, default);
        await _store.UpsertTenantAuthzAsync(id, t2, "target", 1, default);
        await _store.RevokeTenantAuthzAsync(id, t2, 2, default);

        var list = await _store.ListTenantAuthzAsync(id, default);
        list.Should().ContainSingle().Which.TenantId.Should().Be(t1);
    }

    [Fact]
    public async Task AddMintAudit_inserts_row()
    {
        var id = await SeedLicensee("hash-eee");
        await _store.AddMintAuditAsync(
            new MintAuditEntry(Guid.NewGuid(), id, Guid.NewGuid(), "https://x.sharepoint.com", 5), default);
        // No throw == success; audit is append-only with no read API in slice 1.
    }
}
