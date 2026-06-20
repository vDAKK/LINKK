using LINKK.Domain;
using Microsoft.Graph;
using Microsoft.Kiota.Abstractions;
using Microsoft.Kiota.Abstractions.Authentication;

namespace LINKK.Infrastructure.Governance;

/// <summary>
/// Builds a <see cref="GraphServiceClient"/> backed by a LINKK broker Graph token.
/// The Kiota <see cref="BaseBearerTokenAuthenticationProvider"/> + <see cref="IAccessTokenProvider"/>
/// pattern is used so the bearer token is injected per-request.
/// </summary>
public sealed class GraphClientFactory : IGraphClientFactory
{
    private readonly IGraphTokenProvider _tokens;

    public GraphClientFactory(IGraphTokenProvider tokens) => _tokens = tokens;

    public Task<GraphServiceClient> CreateAsync(TenantConnection connection, CancellationToken ct)
    {
        var accessTokenProvider = new BrokerAccessTokenProvider(_tokens, connection);
        var authProvider = new BaseBearerTokenAuthenticationProvider(accessTokenProvider);
        var client = new GraphServiceClient(authProvider);
        return Task.FromResult(client);
    }

    /// <summary>
    /// Bridges <see cref="IGraphTokenProvider"/> to Kiota's <see cref="IAccessTokenProvider"/>.
    /// </summary>
    private sealed class BrokerAccessTokenProvider : IAccessTokenProvider
    {
        private readonly IGraphTokenProvider _tokens;
        private readonly TenantConnection _connection;

        public BrokerAccessTokenProvider(IGraphTokenProvider tokens, TenantConnection connection)
        {
            _tokens = tokens;
            _connection = connection;
        }

        public AllowedHostsValidator AllowedHostsValidator { get; } = new(["graph.microsoft.com"]);

        public Task<string> GetAuthorizationTokenAsync(
            Uri uri,
            Dictionary<string, object>? additionalAuthenticationContext = null,
            CancellationToken cancellationToken = default)
            => _tokens.GetTokenAsync(_connection, cancellationToken);
    }
}
