using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using LINKK.Broker.Tokens;

namespace LINKK.Broker.Tests;

public sealed class KeyVaultCertificateProviderTests
{
    private static X509Certificate2 SelfSigned()
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return req.CreateSelfSigned(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1));
    }

    [Fact]
    public void Get_loads_once_and_caches()
    {
        var cert = SelfSigned();
        var calls = 0;
        var provider = KeyVaultCertificateProvider.ForTesting(() => { calls++; return cert; });

        provider.Get().Should().BeSameAs(cert);
        provider.Get().Should().BeSameAs(cert);
        calls.Should().Be(1);
    }
}
