using LINKK.Domain;

namespace LINKK.Infrastructure.Governance;

/// <summary>
/// Default <see cref="IGraphTokenProvider"/> registered by <c>AddLinkkGovernance</c>
/// when no broker is wired.  The container resolves normally; the error surfaces
/// only when a scan is actually attempted without a configured broker.
/// </summary>
/// <remarks>
/// To enable app-only Graph tokens, call <c>AddLinkkBroker</c> after
/// <c>AddLinkkGovernance</c> and register a real <see cref="IGraphTokenProvider"/>
/// implementation (e.g. <c>BrokerGraphTokenProvider</c>).
/// </remarks>
internal sealed class DeferredGraphTokenProvider : IGraphTokenProvider
{
    public Task<string> GetTokenAsync(TenantConnection connection, CancellationToken ct) =>
        throw new InvalidOperationException(
            "Graph token unavailable — no broker is configured. " +
            "Call AddLinkkBroker() and supply a broker base URL to enable app-only Graph access.");
}
