using LINKK.Domain;
using LINKK.Infrastructure.Governance;
using Microsoft.Extensions.Logging;
using Microsoft.Graph;

namespace LINKK.Workers.Identity;

/// <summary>
/// Real Graph-backed principal lookup on the target tenant. Only registered when the
/// broker Graph path is available (mirrors the governance IGraphTokenProvider guard).
/// Builds SharePoint claims logins from the matched object.
/// </summary>
public sealed class GraphPrincipalGateway : IGraphPrincipalGateway
{
    private readonly IGraphClientFactory _graph;
    private readonly ILogger<GraphPrincipalGateway> _logger;

    public GraphPrincipalGateway(IGraphClientFactory graph, ILogger<GraphPrincipalGateway> logger)
    {
        _graph = graph;
        _logger = logger;
    }

    public async Task<GraphPrincipalMatch?> FindUserAsync(TenantConnection target, string upnOrMail, CancellationToken ct)
    {
        try
        {
            var client = await _graph.CreateAsync(target, ct).ConfigureAwait(false);
            var users = await client.Users.GetAsync(r =>
            {
                r.QueryParameters.Filter = $"userPrincipalName eq '{Escape(upnOrMail)}' or mail eq '{Escape(upnOrMail)}'";
                r.QueryParameters.Top = 2;
                r.QueryParameters.Select = ["id", "userPrincipalName", "displayName"];
            }, ct).ConfigureAwait(false);

            var list = users?.Value;
            if (list is not { Count: 1 }) return null; // ambiguous or none → leave for manual
            var u = list[0];
            return new GraphPrincipalMatch(
                u.Id!,
                u.UserPrincipalName!,
                u.DisplayName ?? u.UserPrincipalName!,
                false,
                $"i:0#.f|membership|{u.UserPrincipalName}");
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Graph user lookup failed for {Upn}", upnOrMail);
            return null;
        }
    }

    public async Task<GraphPrincipalMatch?> FindGroupAsync(TenantConnection target, string displayNameOrMail, CancellationToken ct)
    {
        try
        {
            var client = await _graph.CreateAsync(target, ct).ConfigureAwait(false);
            var groups = await client.Groups.GetAsync(r =>
            {
                r.QueryParameters.Filter = $"displayName eq '{Escape(displayNameOrMail)}' or mail eq '{Escape(displayNameOrMail)}'";
                r.QueryParameters.Top = 2;
                r.QueryParameters.Select = ["id", "displayName", "mail"];
            }, ct).ConfigureAwait(false);

            var list = groups?.Value;
            if (list is not { Count: 1 }) return null;
            var g = list[0];
            return new GraphPrincipalMatch(
                g.Id!,
                g.Mail ?? "",
                g.DisplayName ?? "",
                true,
                $"c:0t.c|tenant|{g.Id}");
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Graph group lookup failed for {Name}", displayNameOrMail);
            return null;
        }
    }

    private static string Escape(string s) => s.Replace("'", "''");
}
