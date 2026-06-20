using LINKK.Application.Audit;
using LINKK.Infrastructure.Broker;

namespace LINKK.Infrastructure.Audit;

public sealed class BrokerAuditSigner : IAuditSigner
{
    private readonly IBrokerClient _broker;
    private readonly IApiKeyProvider _keys;

    public BrokerAuditSigner(IBrokerClient broker, IApiKeyProvider keys)
    {
        _broker = broker;
        _keys = keys;
    }

    public async Task<AuditSignature?> SignAsync(string digestHex, CancellationToken ct)
    {
        try
        {
            var key = await _keys.GetApiKeyAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrEmpty(key)) return null;
            var r = await _broker.SignAuditAsync(key, digestHex, ct).ConfigureAwait(false);
            return new AuditSignature(r.Signature, r.CertThumbprint, r.Algorithm);
        }
        catch
        {
            // Offline / broker error → unsigned export with a warning upstream.
            return null;
        }
    }
}
