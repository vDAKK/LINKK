using System.Security.Cryptography.X509Certificates;

namespace LINKK.Broker.Tokens;

public sealed class KeyVaultCertificateProvider : ICertificateProvider
{
    public X509Certificate2 Get()
        => throw new NotImplementedException("Implemented in Task 10 (Key Vault wiring).");
}
