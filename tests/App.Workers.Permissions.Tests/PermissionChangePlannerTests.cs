using LINKK.Workers.Permissions.Matrix;

namespace LINKK.Workers.Permissions.Tests;

/// <summary>
/// The planner is the safety layer between a basket of clicks and writes to a
/// production SharePoint ACL. Every rule here exists because getting it wrong
/// silently destroys access: an operation applied in the wrong order is undone
/// by the next one, a missing break makes a grant fail, and a restore applied
/// late wipes everything that was just written.
/// </summary>
public sealed class PermissionChangePlannerTests
{
    private static readonly Guid ListA = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private const string KeyA = "list:aaaaaaaa-0000-0000-0000-000000000001";
    private const string KeyB = "list:bbbbbbbb-0000-0000-0000-000000000002";

    private static PermissionChange Change(
        PermissionChangeKind kind,
        string objectKey = KeyA,
        string? principal = "alice@contoso.com",
        string? role = "Read",
        bool copyOnBreak = true) => new()
        {
            Kind = kind,
            Scope = PermissionScopeKind.List,
            ObjectKey = objectKey,
            ObjectTitle = objectKey == KeyA ? "Archives" : "Documents",
            ListId = ListA,
            PrincipalLogin = kind is PermissionChangeKind.BreakInheritance
                or PermissionChangeKind.RestoreInheritance ? null : principal,
            PrincipalDisplayName = "Alice",
            RoleName = role,
            CopyExistingOnBreak = copyOnBreak,
        };

    [Fact]
    public void An_empty_basket_plans_nothing()
    {
        var plan = PermissionChangePlanner.Plan([], []);

        plan.Ordered.Should().BeEmpty();
        plan.Notes.Should().BeEmpty();
    }

    [Fact]
    public void Granting_on_an_inheriting_object_inserts_the_break_first()
    {
        // SharePoint cannot grant on an object that still inherits. Without
        // this the operation just fails at apply time.
        var plan = PermissionChangePlanner.Plan(
            [Change(PermissionChangeKind.GrantRole)],
            objectsThatInherit: [KeyA]);

        plan.Ordered.Should().HaveCount(2);
        plan.Ordered[0].Kind.Should().Be(PermissionChangeKind.BreakInheritance);
        plan.Ordered[0].IsImplied.Should().BeTrue("the user did not ask for it and must be told");
        plan.Ordered[0].CopyExistingOnBreak.Should().BeTrue("breaking empty would lock everyone out");
        plan.Ordered[1].Kind.Should().Be(PermissionChangeKind.GrantRole);
        plan.Notes.Should().ContainSingle().Which.Should().Contain("automatiquement");
    }

    [Fact]
    public void No_implied_break_when_the_object_already_has_unique_permissions()
    {
        var plan = PermissionChangePlanner.Plan(
            [Change(PermissionChangeKind.GrantRole)],
            objectsThatInherit: []);

        plan.Ordered.Should().ContainSingle();
        plan.Notes.Should().BeEmpty();
    }

    [Fact]
    public void No_duplicate_break_when_the_user_already_asked_for_one()
    {
        var plan = PermissionChangePlanner.Plan(
        [
            Change(PermissionChangeKind.BreakInheritance),
            Change(PermissionChangeKind.GrantRole),
        ], objectsThatInherit: [KeyA]);

        plan.Ordered.Count(c => c.Kind == PermissionChangeKind.BreakInheritance).Should().Be(1);
    }

    [Fact]
    public void Only_one_break_is_inserted_for_several_edits_on_the_same_object()
    {
        var plan = PermissionChangePlanner.Plan(
        [
            Change(PermissionChangeKind.GrantRole, principal: "alice@contoso.com"),
            Change(PermissionChangeKind.GrantRole, principal: "bob@contoso.com"),
        ], objectsThatInherit: [KeyA]);

        plan.Ordered.Count(c => c.Kind == PermissionChangeKind.BreakInheritance).Should().Be(1);
        plan.Ordered.Should().HaveCount(3);
    }

    [Fact]
    public void The_last_edit_on_a_cell_wins()
    {
        // Clicking Contribute then Read on one cell must produce ONE write.
        var plan = PermissionChangePlanner.Plan(
        [
            Change(PermissionChangeKind.ChangeRole, role: "Contribute"),
            Change(PermissionChangeKind.ChangeRole, role: "Read"),
        ], []);

        plan.Ordered.Should().ContainSingle();
        plan.Ordered[0].RoleName.Should().Be("Read");
    }

    [Fact]
    public void A_removal_supersedes_an_earlier_grant_on_the_same_cell()
    {
        var plan = PermissionChangePlanner.Plan(
        [
            Change(PermissionChangeKind.GrantRole, role: "Contribute"),
            Change(PermissionChangeKind.RemoveAccess, role: null),
        ], []);

        plan.Ordered.Should().ContainSingle();
        plan.Ordered[0].Kind.Should().Be(PermissionChangeKind.RemoveAccess);
    }

    [Fact]
    public void Edits_on_different_principals_are_all_kept()
    {
        var plan = PermissionChangePlanner.Plan(
        [
            Change(PermissionChangeKind.GrantRole, principal: "alice@contoso.com"),
            Change(PermissionChangeKind.GrantRole, principal: "bob@contoso.com"),
        ], []);

        plan.Ordered.Should().HaveCount(2);
    }

    [Fact]
    public void Edits_on_different_objects_are_all_kept()
    {
        var plan = PermissionChangePlanner.Plan(
        [
            Change(PermissionChangeKind.GrantRole, objectKey: KeyA),
            Change(PermissionChangeKind.GrantRole, objectKey: KeyB),
        ], []);

        plan.Ordered.Should().HaveCount(2);
    }

    [Fact]
    public void Restoring_inheritance_cancels_per_principal_edits_on_that_object()
    {
        // The restore wipes the unique ACL, so writing the grant first would be
        // work whose result is immediately thrown away - and the user would
        // believe it took effect.
        var plan = PermissionChangePlanner.Plan(
        [
            Change(PermissionChangeKind.GrantRole),
            Change(PermissionChangeKind.RestoreInheritance),
        ], []);

        plan.Ordered.Should().ContainSingle();
        plan.Ordered[0].Kind.Should().Be(PermissionChangeKind.RestoreInheritance);
        plan.Notes.Should().ContainSingle().Which.Should().Contain("ignoré");
    }

    [Fact]
    public void A_restore_on_one_object_leaves_another_object_alone()
    {
        var plan = PermissionChangePlanner.Plan(
        [
            Change(PermissionChangeKind.GrantRole, objectKey: KeyB),
            Change(PermissionChangeKind.RestoreInheritance, objectKey: KeyA),
        ], []);

        plan.Ordered.Should().HaveCount(2);
        plan.Ordered.Should().Contain(c => c.ObjectKey == KeyB && c.Kind == PermissionChangeKind.GrantRole);
    }

    [Fact]
    public void Restores_run_last_so_they_cannot_wipe_what_was_just_written()
    {
        var plan = PermissionChangePlanner.Plan(
        [
            Change(PermissionChangeKind.RestoreInheritance, objectKey: KeyA),
            Change(PermissionChangeKind.GrantRole, objectKey: KeyB),
        ], []);

        plan.Ordered.Last().Kind.Should().Be(PermissionChangeKind.RestoreInheritance);
    }

    [Fact]
    public void Breaks_run_before_the_grants_that_depend_on_them()
    {
        var plan = PermissionChangePlanner.Plan(
        [
            Change(PermissionChangeKind.GrantRole),
            Change(PermissionChangeKind.BreakInheritance),
        ], []);

        plan.Ordered[0].Kind.Should().Be(PermissionChangeKind.BreakInheritance);
        plan.Ordered[1].Kind.Should().Be(PermissionChangeKind.GrantRole);
    }

    [Fact]
    public void Breaking_without_copying_the_parent_acl_is_called_out()
    {
        var plan = PermissionChangePlanner.Plan(
            [Change(PermissionChangeKind.BreakInheritance, copyOnBreak: false)],
            []);

        plan.Notes.Should().ContainSingle()
            .Which.Should().Contain("SANS conserver");
    }

    // ── Destructiveness, which drives the confirmation ──────────────────────

    [Theory]
    [InlineData(PermissionChangeKind.RemoveAccess, true)]
    [InlineData(PermissionChangeKind.RestoreInheritance, true)]
    [InlineData(PermissionChangeKind.GrantRole, false)]
    [InlineData(PermissionChangeKind.ChangeRole, false)]
    public void Destructive_changes_are_identified(PermissionChangeKind kind, bool expected)
    {
        Change(kind).IsDestructive.Should().Be(expected);
    }

    [Fact]
    public void A_break_that_keeps_existing_access_is_not_destructive()
    {
        Change(PermissionChangeKind.BreakInheritance, copyOnBreak: true)
            .IsDestructive.Should().BeFalse();
    }

    [Fact]
    public void A_break_that_empties_the_acl_is_destructive()
    {
        Change(PermissionChangeKind.BreakInheritance, copyOnBreak: false)
            .IsDestructive.Should().BeTrue();
    }

    [Fact]
    public void Descriptions_say_what_will_be_lost()
    {
        var remove = Change(PermissionChangeKind.RemoveAccess) with
        {
            PreviousRoles = ["Contribute", "Read"],
        };

        remove.Description.Should().Contain("Alice");
        remove.Description.Should().Contain("Archives");
        remove.Description.Should().Contain("perd : Contribute, Read");
    }
}
