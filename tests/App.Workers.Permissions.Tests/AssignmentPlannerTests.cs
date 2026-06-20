using LINKK.Workers.Identity;
using PnP.Core.Model.SharePoint;

namespace LINKK.Workers.Permissions.Tests;

public class AssignmentPlannerTests
{
    private static RoleDefinitionMap Map() => new(
        customByName: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Contribute+Delete"] = "Contribute+Delete" },
        oobByType: new Dictionary<RoleType, string> { [RoleType.Editor] = "Edit", [RoleType.Reader] = "Read" },
        created: 0);

    [Fact]
    public void Resolved_principal_with_oob_role_yields_plan()
    {
        var res = new PrincipalResolution("i:0#.f|membership|a@tgt.com", ResolutionMethod.Mapping, false);
        var roles = new List<BoundRole> { new("Edit", RoleType.Editor) };

        var plan = AssignmentPlanner.Plan(res, roles, Map());

        plan.Should().NotBeNull();
        plan!.TargetLogin.Should().Be("i:0#.f|membership|a@tgt.com");
        plan.TargetRoleDefNames.Should().ContainSingle().Which.Should().Be("Edit");
    }

    [Fact]
    public void Custom_role_bound_by_name()
    {
        var res = new PrincipalResolution("login", ResolutionMethod.Graph, false);
        var roles = new List<BoundRole> { new("Contribute+Delete", RoleType.None) };

        AssignmentPlanner.Plan(res, roles, Map())!.TargetRoleDefNames.Should().Contain("Contribute+Delete");
    }

    [Fact]
    public void Unresolved_principal_yields_null()
    {
        var res = PrincipalResolution.Unresolved;
        AssignmentPlanner.Plan(res, new List<BoundRole> { new("Edit", RoleType.Editor) }, Map()).Should().BeNull();
    }

    [Fact]
    public void Limited_access_only_yields_null()
    {
        var res = new PrincipalResolution("login", ResolutionMethod.Mapping, false);
        var roles = new List<BoundRole> { new("Limited Access", RoleType.Guest) };
        AssignmentPlanner.Plan(res, roles, Map()).Should().BeNull();
    }
}
