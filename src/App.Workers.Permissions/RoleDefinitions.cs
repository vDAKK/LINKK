using LINKK.Domain;
using PnP.Core.Model.SharePoint;

namespace LINKK.Workers.Permissions;

public sealed record RoleDef(
    string Name, string? Description, RoleType Kind,
    long BasePermissionsLow, long BasePermissionsHigh, bool Hidden);

public interface IRoleDefinitionGateway
{
    Task<IReadOnlyList<RoleDef>> GetAsync(TenantConnection conn, CancellationToken ct);
    Task CreateAsync(TenantConnection target, RoleDef def, CancellationToken ct);
}

/// <summary>Resolves a source role assignment's bound level to a target role-definition name.</summary>
public sealed class RoleDefinitionMap
{
    private readonly IReadOnlyDictionary<string, string> _customByName;   // source custom name → target name (same name)
    private readonly IReadOnlyDictionary<RoleType, string> _oobByType;    // target OOB type → target name

    public RoleDefinitionMap(IReadOnlyDictionary<string, string> customByName, IReadOnlyDictionary<RoleType, string> oobByType, int created)
    {
        _customByName = customByName;
        _oobByType = oobByType;
        Created = created;
    }

    public int Created { get; }

    public string? Resolve(string roleName, RoleType kind)
    {
        if (string.Equals(roleName, "Limited Access", StringComparison.OrdinalIgnoreCase)) return null;
        if (kind != RoleType.None && _oobByType.TryGetValue(kind, out var oob)) return oob;
        return _customByName.TryGetValue(roleName, out var c) ? c : null;
    }
}

public interface IRoleDefinitionMigrator
{
    Task<RoleDefinitionMap> EnsureAsync(TenantConnection source, TenantConnection target, CancellationToken ct);
}
