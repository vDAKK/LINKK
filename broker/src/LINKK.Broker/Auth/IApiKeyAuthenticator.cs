using LINKK.Broker.Data;

namespace LINKK.Broker.Auth;

public interface IApiKeyAuthenticator
{
    Task<Licensee?> AuthenticateAsync(string? apiKey, CancellationToken ct);
}
