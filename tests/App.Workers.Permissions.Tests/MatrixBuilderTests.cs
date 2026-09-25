using LINKK.Workers.Permissions.Matrix;

namespace LINKK.Workers.Permissions.Tests;

/// <summary>
/// The pivot from flat role assignments to a principals × objects matrix.
///
/// Worth pinning because every mistake here is silent and serious: a merged
/// principal invents access that nobody granted, a dropped inheritance flag
/// turns an inherited read into what looks like a deliberate grant, and a blank
/// cell reads as "no access" whether or not that is true.
/// </summary>
public sealed class MatrixBuilderTests
{
    private static readonly Guid ListA = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid ListB = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");

    private static PermissionGrant Grant(
        string login,
        string display,
        PermissionScopeKind scope,
        string objectTitle,
        string[] roles,
        Guid? listId = null,
        int? itemId = null,
        bool isGroup = false,
        bool inherited = false) => new()
        {
            Scope = scope,
            ObjectTitle = objectTitle,
            ListId = listId,
            ItemId = itemId,
            PrincipalLogin = login,
            PrincipalDisplayName = display,
            IsGroup = isGroup,
            Roles = roles,
            IsInherited = inherited,
        };

    [Fact]
    public void Objects_are_ordered_site_first_then_lists()
    {
        var view = MatrixBuilder.Build(
        [
            Grant("u1", "Alice", PermissionScopeKind.List, "Zèbre", ["Read"], ListB),
            Grant("u1", "Alice", PermissionScopeKind.Site, "Site", ["Full Control"]),
            Grant("u1", "Alice", PermissionScopeKind.List, "Archives", ["Read"], ListA),
        ]);

        view.Objects.Select(o => o.Title).Should().Equal("Site", "Archives", "Zèbre");
    }

    [Fact]
    public void Two_lists_sharing_a_title_stay_separate_columns()
    {
        // Titles are not unique in SharePoint. Keying columns on the title
        // would silently merge two different libraries into one.
        var view = MatrixBuilder.Build(
        [
            Grant("u1", "Alice", PermissionScopeKind.List, "Documents", ["Read"], ListA),
            Grant("u1", "Alice", PermissionScopeKind.List, "Documents", ["Full Control"], ListB),
        ]);

        view.Objects.Should().HaveCount(2);
        view.Rows.Should().ContainSingle();
        view.Rows[0].Cells.Select(c => c.Text).Should().BeEquivalentTo(["Read", "Full Control"]);
    }

    [Fact]
    public void Two_principals_sharing_a_display_name_stay_separate_rows()
    {
        // Same reasoning on the other axis: merging on display name would
        // attribute one person's access to another.
        var view = MatrixBuilder.Build(
        [
            Grant("alice@contoso.com", "Alice Martin", PermissionScopeKind.Site, "Site", ["Read"]),
            Grant("amartin@contoso.com", "Alice Martin", PermissionScopeKind.Site, "Site", ["Full Control"]),
        ]);

        view.Rows.Should().HaveCount(2);
        view.Rows.Select(r => r.Principal.Login)
            .Should().BeEquivalentTo(["alice@contoso.com", "amartin@contoso.com"]);
    }

    [Fact]
    public void Groups_are_listed_before_users()
    {
        // A group row explains the user rows under it, so it reads first.
        var view = MatrixBuilder.Build(
        [
            Grant("alice@contoso.com", "Alice", PermissionScopeKind.Site, "Site", ["Read"]),
            Grant("c:0(.s|true", "Tout le monde", PermissionScopeKind.Site, "Site", ["Read"], isGroup: true),
        ]);

        view.Rows[0].Principal.IsGroup.Should().BeTrue();
        view.Rows[1].Principal.IsGroup.Should().BeFalse();
    }

    [Fact]
    public void A_principal_with_no_grant_on_an_object_gets_an_empty_cell()
    {
        var view = MatrixBuilder.Build(
        [
            Grant("u1", "Alice", PermissionScopeKind.Site, "Site", ["Full Control"]),
            Grant("u2", "Bob", PermissionScopeKind.List, "Archives", ["Read"], ListA),
        ]);

        var alice = view.Rows.Single(r => r.Principal.Login == "u1");
        var archives = view.Objects.Select((o, i) => (o, i)).Single(x => x.o.Title == "Archives").i;

        alice.Cells[archives].HasAccess.Should().BeFalse();
        alice.Cells[archives].Text.Should().BeEmpty();
    }

    [Fact]
    public void Several_assignments_on_one_object_merge_instead_of_overwriting()
    {
        // Legal in SharePoint, rare in practice - and losing one of them would
        // understate what someone can do.
        var view = MatrixBuilder.Build(
        [
            Grant("u1", "Alice", PermissionScopeKind.List, "Archives", ["Read"], ListA),
            Grant("u1", "Alice", PermissionScopeKind.List, "Archives", ["Contribute"], ListA),
        ]);

        view.Rows.Should().ContainSingle();
        view.Rows[0].Cells[0].Roles.Should().BeEquivalentTo(["Read", "Contribute"]);
    }

    [Fact]
    public void A_unique_grant_wins_over_an_inherited_one_in_the_same_cell()
    {
        // If any part of the access was granted deliberately on this object,
        // the cell must not claim the access is merely inherited.
        var view = MatrixBuilder.Build(
        [
            Grant("u1", "Alice", PermissionScopeKind.List, "Archives", ["Read"], ListA, inherited: true),
            Grant("u1", "Alice", PermissionScopeKind.List, "Archives", ["Contribute"], ListA, inherited: false),
        ]);

        view.Rows[0].Cells[0].IsInherited.Should().BeFalse();
    }

    [Fact]
    public void Inherited_only_access_stays_flagged_as_inherited()
    {
        var view = MatrixBuilder.Build(
        [
            Grant("u1", "Alice", PermissionScopeKind.List, "Archives", ["Read"], ListA, inherited: true),
        ]);

        view.Rows[0].Cells[0].IsInherited.Should().BeTrue();
        view.Rows[0].UniqueAccessCount.Should().Be(0);
        view.Rows[0].AccessCount.Should().Be(1);
    }

    [Fact]
    public void Row_counters_separate_total_access_from_deliberate_access()
    {
        var view = MatrixBuilder.Build(
        [
            Grant("u1", "Alice", PermissionScopeKind.Site, "Site", ["Read"]),
            Grant("u1", "Alice", PermissionScopeKind.List, "Archives", ["Read"], ListA, inherited: true),
            Grant("u1", "Alice", PermissionScopeKind.List, "Secret", ["Full Control"], ListB),
        ]);

        var alice = view.Rows.Single();
        alice.AccessCount.Should().Be(3);
        alice.UniqueAccessCount.Should().Be(2, "site root and Secret are not inherited");
    }

    [Fact]
    public void Empty_input_produces_an_empty_matrix_rather_than_throwing()
    {
        var view = MatrixBuilder.Build([]);

        view.Objects.Should().BeEmpty();
        view.Rows.Should().BeEmpty();
    }

    // ── CSV export ──────────────────────────────────────────────────────────

    [Fact]
    public void Csv_has_one_column_per_object_and_one_row_per_principal()
    {
        var csv = MatrixBuilder.ToCsv(MatrixBuilder.Build(
        [
            Grant("u1", "Alice", PermissionScopeKind.Site, "Site", ["Full Control"]),
            Grant("g1", "Équipe RH", PermissionScopeKind.List, "Archives", ["Read"], ListA, isGroup: true),
        ]));

        var lines = csv.TrimEnd().Split('\n').Select(l => l.TrimEnd('\r')).ToList();

        lines[0].Should().Be("Principal;Type;Site;Archives");
        lines.Should().HaveCount(3, "header plus one row per principal");
        lines.Should().Contain(l => l.StartsWith("Équipe RH;Groupe;"));
        lines.Should().Contain(l => l.StartsWith("Alice;Utilisateur;"));
    }

    [Fact]
    public void Csv_marks_inherited_access_so_a_reviewer_can_tell_them_apart()
    {
        var csv = MatrixBuilder.ToCsv(MatrixBuilder.Build(
        [
            Grant("u1", "Alice", PermissionScopeKind.List, "Archives", ["Read"], ListA, inherited: true),
        ]));

        csv.Should().Contain("Read (hérité)");
    }

    [Fact]
    public void Csv_escapes_a_semicolon_in_a_name()
    {
        // The separator is ';' because Excel in fr-FR expects it - so a name
        // containing one has to be quoted or the row shifts by a column.
        var csv = MatrixBuilder.ToCsv(MatrixBuilder.Build(
        [
            Grant("u1", "Martin; Alice", PermissionScopeKind.Site, "Site", ["Read"]),
        ]));

        csv.Should().Contain("\"Martin; Alice\"");
    }
}

/// <summary>
/// Group expansion — the difference between "Équipe RH can contribute" and
/// "Alice can contribute, via Équipe RH". A permissions review asks the second
/// question; a raw role-assignment dump only answers the first.
/// </summary>
public sealed class MatrixGroupExpansionTests
{
    private static readonly Guid ListA = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");

    private static PermissionGrant Grant(
        string login, string display, string[] roles,
        bool isGroup = false, bool inherited = false,
        PermissionScopeKind scope = PermissionScopeKind.List) => new()
        {
            Scope = scope,
            ObjectTitle = scope == PermissionScopeKind.Site ? "Site" : "Archives",
            ListId = scope == PermissionScopeKind.Site ? null : ListA,
            PrincipalLogin = login,
            PrincipalDisplayName = display,
            IsGroup = isGroup,
            Roles = roles,
            IsInherited = inherited,
        };

    private static Dictionary<string, IReadOnlyList<GroupMember>> Members(
        string groupLogin, params (string Login, string Name)[] members) =>
        new()
        {
            [groupLogin] = members.Select(m => new GroupMember(m.Login, m.Name)).ToList(),
        };

    [Fact]
    public void A_group_member_gets_a_row_marked_with_the_group()
    {
        var view = MatrixBuilder.Build(
            [Grant("rh-group", "Équipe RH", ["Contribute"], isGroup: true)],
            Members("rh-group", ("alice@contoso.com", "Alice")));

        var alice = view.Rows.Single(r => r.Principal.Login == "alice@contoso.com");
        alice.Cells[0].Roles.Should().BeEquivalentTo(["Contribute"]);
        alice.Cells[0].ViaGroups.Should().BeEquivalentTo(["Équipe RH"]);
        alice.Cells[0].IsViaGroup.Should().BeTrue();
        alice.Cells[0].IsDirectGrant.Should().BeFalse("she was never granted access on the object itself");
    }

    [Fact]
    public void The_group_row_survives_expansion()
    {
        // Removing it would hide HOW the access is configured, which is what an
        // administrator has to change to revoke it.
        var view = MatrixBuilder.Build(
            [Grant("rh-group", "Équipe RH", ["Contribute"], isGroup: true)],
            Members("rh-group", ("alice@contoso.com", "Alice")));

        view.Rows.Should().HaveCount(2);
        view.Rows.Should().Contain(r => r.Principal.IsGroup && r.Principal.Login == "rh-group");
    }

    [Fact]
    public void A_direct_grant_wins_over_the_same_access_via_a_group()
    {
        // Alice is in the group AND named on the object. The cell must not
        // claim her access merely comes from the group: revoking the group
        // would not revoke her.
        var view = MatrixBuilder.Build(
        [
            Grant("rh-group", "Équipe RH", ["Read"], isGroup: true),
            Grant("alice@contoso.com", "Alice", ["Full Control"]),
        ],
            Members("rh-group", ("alice@contoso.com", "Alice")));

        var alice = view.Rows.Single(r => r.Principal.Login == "alice@contoso.com");
        alice.Cells[0].IsDirectGrant.Should().BeTrue();
        alice.Cells[0].ViaGroups.Should().BeEmpty();
        alice.Cells[0].Roles.Should().Contain("Full Control");
    }

    [Fact]
    public void Membership_in_two_groups_lists_both_sources()
    {
        var members = new Dictionary<string, IReadOnlyList<GroupMember>>
        {
            ["g1"] = [new GroupMember("alice@contoso.com", "Alice")],
            ["g2"] = [new GroupMember("alice@contoso.com", "Alice")],
        };

        var view = MatrixBuilder.Build(
        [
            Grant("g1", "Lecteurs", ["Read"], isGroup: true),
            Grant("g2", "Contributeurs", ["Contribute"], isGroup: true),
        ], members);

        var alice = view.Rows.Single(r => r.Principal.Login == "alice@contoso.com");
        alice.Cells[0].ViaGroups.Should().BeEquivalentTo(["Lecteurs", "Contributeurs"]);
        alice.Cells[0].Roles.Should().BeEquivalentTo(["Read", "Contribute"]);
        alice.MemberOf.Should().HaveCount(2);
    }

    [Fact]
    public void A_group_with_no_known_membership_is_left_alone()
    {
        // An Entra group nested in a SharePoint group is opaque from here. The
        // matrix must not claim to know members it could not read.
        var view = MatrixBuilder.Build(
            [Grant("entra-group", "Tous les employés", ["Read"], isGroup: true)],
            Members("some-other-group", ("bob@contoso.com", "Bob")));

        view.Rows.Should().ContainSingle();
        view.Rows[0].Principal.IsGroup.Should().BeTrue();
    }

    [Fact]
    public void Expansion_is_off_when_no_membership_is_supplied()
    {
        var view = MatrixBuilder.Build(
            [Grant("rh-group", "Équipe RH", ["Contribute"], isGroup: true)]);

        view.Rows.Should().ContainSingle();
    }

    [Fact]
    public void Inherited_access_through_a_group_stays_marked_as_group_access()
    {
        var view = MatrixBuilder.Build(
            [Grant("rh-group", "Équipe RH", ["Read"], isGroup: true, inherited: true)],
            Members("rh-group", ("alice@contoso.com", "Alice")));

        var alice = view.Rows.Single(r => r.Principal.Login == "alice@contoso.com");
        alice.Cells[0].IsViaGroup.Should().BeTrue();
        alice.Cells[0].IsInheritedAccess.Should().BeFalse("the group provenance is the more useful of the two");
    }

    [Fact]
    public void Csv_records_the_group_that_confers_the_access()
    {
        var csv = MatrixBuilder.ToCsv(MatrixBuilder.Build(
            [Grant("rh-group", "Équipe RH", ["Contribute"], isGroup: true)],
            Members("rh-group", ("alice@contoso.com", "Alice"))));

        csv.Should().Contain("Contribute (via Équipe RH)");
    }
}
