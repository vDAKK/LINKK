using System.Security.Cryptography.X509Certificates;
using Azure.Identity;
using Azure.Security.KeyVault.Secrets;
using LINKK.Broker.Config;
using Microsoft.Extensions.Options;

namespace LINKK.Broker.Tokens;

public sealed class KeyVaultCertificateProvider : ICertificateProvider
{
    private readonly Func<X509Certificate2> _loader;
    private readonly Lazy<X509Certificate2> _cached;

    public KeyVaultCertificateProvider(IOptions<KeyVaultOptions> options)
        : this(() => LoadFromKeyVault(options.Value)) { }

    private KeyVaultCertificateProvider(Func<X509Certificate2> loader)
    {
        _loader = loader;
        _cached = new Lazy<X509Certificate2>(() => _loader());
    }

    public static KeyVaultCertificateProvider ForTesting(Func<X509Certificate2> loader) => new(loader);

    public X509Certificate2 Get() => _cached.Value;

    // The cert's private key lives in the Key Vault *secret* backing the
    // certificate (PFX, base64). Downloading the secret yields a cert WITH
    // private key — required for MSAL client assertions.
    private static X509Certificate2 LoadFromKeyVault(KeyVaultOptions o)
    {
        var secrets = new SecretClient(new Uri(o.VaultUri), new DefaultAzureCredential());
        KeyVaultSecret secret = secrets.GetSecret(o.CertificateName);
        var pfxBytes = Convert.FromBase64String(secret.Value);
        return X509CertificateLoader.LoadPkcs12(
            pfxBytes, password: null,
            keyStorageFlags: X509KeyStorageFlags.EphemeralKeySet);
    }
}
