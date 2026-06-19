namespace LINKK.Broker.Tokens;

public sealed class TokenMinter : ITokenMinter
{
    private readonly ITokenAcquirer _acquirer;
    public TokenMinter(ITokenAcquirer acquirer) => _acquirer = acquirer;

    public Task<MintedToken> MintAsync(Guid tenantId, string spHost, CancellationToken ct)
    {
        var scope = BuildScope(spHost);
        return _acquirer.AcquireAsync(tenantId, scope, ct);
    }

    private static string BuildScope(string spHost)
    {
        if (string.IsNullOrWhiteSpace(spHost))
            throw new ArgumentException("spHost required", nameof(spHost));

        var trimmed = spHost.TrimEnd('/');
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || uri.AbsolutePath is not ("" or "/"))
        {
            throw new ArgumentException($"spHost must be a bare https host, got '{spHost}'", nameof(spHost));
        }
        return $"{trimmed}/.default";
    }
}
