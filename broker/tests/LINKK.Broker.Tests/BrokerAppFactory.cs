using System.Data;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using LINKK.Broker;
using LINKK.Broker.Auth;
using LINKK.Broker.Data;
using LINKK.Broker.Tokens;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace LINKK.Broker.Tests;

/// <summary>
/// Test host: real store over a shared in-memory SQLite db, fake token
/// acquirer, fixed clock, deterministic HMAC key. Seeds one licensee with
/// api key "test-key".
/// </summary>
public sealed class BrokerAppFactory : WebApplicationFactory<Program>
{
    public const string ApiKey = "test-key";
    public Guid LicenseeId { get; } = Guid.NewGuid();
    public ITokenAcquirer Acquirer { get; } = Substitute.For<ITokenAcquirer>();
    public FixedClock Clock { get; } = new();
    public X509Certificate2 TestCert { get; } = CreateSelfSignedCert();

    private readonly SqliteConnection _keepAlive;
    private readonly string _cs = $"Data Source=brokertest-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";

    public BrokerAppFactory()
    {
        _keepAlive = new SqliteConnection(_cs);
        _keepAlive.Open();
        Schema.EnsureCreated(_keepAlive);
        SeedLicensee();
    }

    private void SeedLicensee()
    {
        var cmd = _keepAlive.CreateCommand();
        cmd.CommandText =
            "INSERT INTO Licensee(Id,Name,Status,CreatedAtUnix) VALUES($id,'Test','active',0);" +
            "INSERT INTO ApiKey(Hash,LicenseeId,CreatedAtUnix) VALUES($h,$id,0);";
        cmd.Parameters.AddWithValue("$id", LicenseeId.ToString());
        cmd.Parameters.AddWithValue("$h", ApiKeyHasher.Hash(ApiKey));
        cmd.ExecuteNonQuery();
    }

    public void Authorize(Guid tenantId, string role = "source")
    {
        var cmd = _keepAlive.CreateCommand();
        cmd.CommandText =
            "INSERT INTO TenantAuthz(LicenseeId,TenantId,Role,ConsentedAtUnix,RevokedAtUnix)" +
            " VALUES($l,$t,$r,0,NULL);";
        cmd.Parameters.AddWithValue("$l", LicenseeId.ToString());
        cmd.Parameters.AddWithValue("$t", tenantId.ToString());
        cmd.Parameters.AddWithValue("$r", role);
        cmd.ExecuteNonQuery();
    }

    protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
    {
        builder.UseSetting("Broker:StateHmacKeyBase64",
            Convert.ToBase64String(new byte[32])); // deterministic test key
        builder.UseSetting("Broker:PublisherAppId", "00000000-0000-0000-0000-000000000001");
        builder.UseSetting("Broker:RedirectUri", "https://broker.test/consent/callback");

        builder.ConfigureServices(services =>
        {
            Replace<IBrokerStore>(services, new SqlBrokerStore(() =>
            {
                IDbConnection c = new SqliteConnection(_cs);
                c.Open();
                return c;
            }));
            Replace<ITokenAcquirer>(services, Acquirer);
            Replace<IClock>(services, Clock);
            Replace<ICertificateProvider>(services, new FakeCertificateProvider(TestCert));
        });
    }

    private static void Replace<T>(IServiceCollection services, T impl) where T : class
    {
        var d = services.SingleOrDefault(s => s.ServiceType == typeof(T));
        if (d is not null) services.Remove(d);
        services.AddSingleton(impl);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _keepAlive.Dispose();
        base.Dispose(disposing);
    }

    private static X509Certificate2 CreateSelfSignedCert()
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=BrokerTest", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(365));
        // Export with private key so GetRSAPrivateKey() works in test host
        return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pkcs12), password: null);
    }

    private sealed class FakeCertificateProvider(X509Certificate2 cert) : ICertificateProvider
    {
        public X509Certificate2 Get() => cert;
    }
}

public sealed class FixedClock : IClock
{
    public long NowUnix { get; set; } = 1_000_000;
}
