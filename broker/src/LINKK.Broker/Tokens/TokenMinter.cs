namespace LINKK.Broker.Tokens;

public sealed class TokenMinter : ITokenMinter
{
    private const string GraphResource = "https://graph.microsoft.com";
    private readonly ITokenAcquirer _acquirer;

    public TokenMinter(ITokenAcquirer acquirer) => _acquirer = acquirer;

    public Task<MintedToken> MintAsync(Guid tenantId, string resource, CancellationToken ct)
    {
        var scope = BuildScope(resource);
        return _acquirer.AcquireAsync(tenantId, scope, ct);
    }

    private static string BuildScope(string resource)
    {
        if (string.IsNullOrWhiteSpace(resource))
            throw new ArgumentException("resource required", nameof(resource));

        var trimmed = resource.TrimEnd('/');

        if (string.Equals(trimmed, GraphResource, StringComparison.OrdinalIgnoreCase))
            return $"{GraphResource}/.default";

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || uri.AbsolutePath is not ("" or "/"))
        {
            throw new ArgumentException($"resource must be the Graph host or a bare https SP host, got '{resource}'", nameof(resource));
        }
        return $"{trimmed}/.default";
    }
}
