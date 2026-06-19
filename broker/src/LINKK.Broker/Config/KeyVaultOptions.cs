namespace LINKK.Broker.Config;

public sealed class KeyVaultOptions
{
    public string VaultUri { get; set; } = "";
    public string CertificateName { get; set; } = "";
}
