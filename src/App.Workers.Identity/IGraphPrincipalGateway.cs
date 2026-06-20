using LINKK.Domain;

namespace LINKK.Workers.Identity;

public sealed record GraphPrincipalMatch(
    string ObjectId, string UserPrincipalName, string DisplayName, bool IsGroup, string LoginName);

public interface IGraphPrincipalGateway
{
    Task<GraphPrincipalMatch?> FindUserAsync(TenantConnection target, string upnOrMail, CancellationToken ct);
    Task<GraphPrincipalMatch?> FindGroupAsync(TenantConnection target, string displayNameOrMail, CancellationToken ct);
}
