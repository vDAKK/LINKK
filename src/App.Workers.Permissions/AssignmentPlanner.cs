using LINKK.Workers.Identity;
using PnP.Core.Model.SharePoint;

namespace LINKK.Workers.Permissions;

public sealed record BoundRole(string RoleName, RoleType RoleTypeKind);

public sealed record SourceAssignment(string PrincipalSourceKey, bool IsGroup, IReadOnlyList<BoundRole> Roles);

public sealed record AssignmentPlan(string TargetLogin, IReadOnlyList<string> TargetRoleDefNames);

public static class AssignmentPlanner
{
    public static AssignmentPlan? Plan(PrincipalResolution resolution, IReadOnlyList<BoundRole> roles, RoleDefinitionMap map)
    {
        if (resolution.TargetLogin is not { Length: > 0 } login) return null;

        var names = roles
            .Select(r => map.Resolve(r.RoleName, r.RoleTypeKind))
            .Where(n => n is { Length: > 0 })
            .Select(n => n!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return names.Count == 0 ? null : new AssignmentPlan(login, names);
    }
}
