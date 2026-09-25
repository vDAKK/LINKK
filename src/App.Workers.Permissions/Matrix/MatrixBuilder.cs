using System.Text;

namespace LINKK.Workers.Permissions.Matrix;

/// <summary>A principal, as one row of the matrix.</summary>
public sealed record MatrixPrincipal(string Login, string DisplayName, bool IsGroup);

/// <summary>A securable object, as one column of the matrix.</summary>
public sealed record MatrixObject(
    string Key,
    string Title,
    PermissionScopeKind Scope,
    Guid? ListId = null,
    int? ItemId = null);

/// <summary>
/// One intersection. Empty roles means the principal has no access to that
/// object at all — the distinction between "no access" and "inherited read"
/// is the whole point of showing inheritance.
/// </summary>
public sealed record MatrixCell(
    IReadOnlyList<string> Roles,
    bool IsInherited,
    IReadOnlyList<string> ViaGroups)
{
    public static readonly MatrixCell None = new([], false, []);

    // ── Coordinates ─────────────────────────────────────────────────────────
    // Carried on the cell so the UI can offer actions on it directly. Without
    // them every context menu would have to work out which row and column it
    // was fired from, which XAML does badly and wrongly.

    public string ObjectKey { get; init; } = "";
    public string ObjectTitle { get; init; } = "";
    public PermissionScopeKind Scope { get; init; }
    public Guid? ListId { get; init; }
    public int? ItemId { get; init; }
    public string PrincipalLogin { get; init; } = "";
    public string PrincipalDisplayName { get; init; } = "";

    /// <summary>
    /// True when the object still inherits from its parent. Drives which
    /// inheritance action the menu offers, and tells the planner whether a
    /// break has to be inserted before an edit here.
    /// </summary>
    public bool ObjectInherits { get; init; }

    /// <summary>Label for the menu header, e.g. "Alice — Archives".</summary>
    public string CoordinateLabel => $"{PrincipalDisplayName} — {ObjectTitle}";

    public bool HasAccess => Roles.Count > 0;

    /// <summary>
    /// Four states, because a permissions review needs to tell them apart:
    /// granted on this object, granted through a group, inherited from the
    /// parent, or no access. Collapsing any two of them loses the answer.
    /// </summary>
    public bool IsDirectGrant => HasAccess && !IsInherited && ViaGroups.Count == 0;

    public bool IsViaGroup => HasAccess && ViaGroups.Count > 0;

    public bool IsInheritedAccess => HasAccess && IsInherited && ViaGroups.Count == 0;

    public string Text => Roles.Count == 0 ? "" : string.Join(", ", Roles);

    /// <summary>Full explanation for the tooltip, including how it was obtained.</summary>
    public string Explanation
    {
        get
        {
            if (!HasAccess) return "Aucun acces";
            var how = ViaGroups.Count > 0
                ? $" — via {string.Join(", ", ViaGroups)}"
                : IsInherited ? " — herite du parent" : " — accorde sur cet objet";
            return Text + how;
        }
    }

    /// <summary>Compact form for a narrow column.</summary>
    public string ShortText => Roles.Count switch
    {
        0 => "",
        1 => Shorten(Roles[0]),
        _ => $"{Shorten(Roles[0])} +{Roles.Count - 1}",
    };

    private static string Shorten(string role) => role switch
    {
        "Full Control" => "Controle total",
        "Contribute" => "Contribution",
        "Read" => "Lecture",
        "Edit" => "Modification",
        "Design" => "Creation",
        "View Only" => "Lecture seule",
        "Limited Access" => "Acces limite",
        _ => role,
    };
}

public sealed record MatrixRow(MatrixPrincipal Principal, IReadOnlyList<MatrixCell> Cells)
{
    /// <summary>Objects this principal actually has access to.</summary>
    public int AccessCount => Cells.Count(c => c.HasAccess);

    /// <summary>Access granted by an explicit break of inheritance — the rows a
    /// governance review looks at first.</summary>
    public int UniqueAccessCount => Cells.Count(c => c.HasAccess && !c.IsInherited);

    /// <summary>Access that comes only through group membership.</summary>
    public int ViaGroupCount => Cells.Count(c => c.IsViaGroup);

    /// <summary>Groups this principal inherits access from, across all objects.</summary>
    public IReadOnlyList<string> MemberOf => Cells
        .SelectMany(c => c.ViaGroups)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .OrderBy(g => g, StringComparer.OrdinalIgnoreCase)
        .ToList();

    public string SubtitleText => MemberOf.Count > 0
        ? "via " + string.Join(", ", MemberOf)
        : (Principal.IsGroup ? "groupe SharePoint" : "acces direct");
}

public sealed record PermissionsMatrixView(
    IReadOnlyList<MatrixObject> Objects,
    IReadOnlyList<MatrixRow> Rows);

/// <summary>
/// Pivots the flat grant list into principals × objects.
///
/// Pure and deterministic on purpose: this is the part worth testing, and it
/// must not need a tenant to exercise. The scan produces grants; everything the
/// UI shows is derived here.
/// </summary>
public static class MatrixBuilder
{
    /// <summary>
    /// Pivots grants into the matrix, optionally expanding SharePoint groups
    /// into their members.
    /// </summary>
    /// <param name="groupMembers">
    /// Members keyed by group login. When supplied, every grant held by a group
    /// also produces an EFFECTIVE grant for each member, tagged with the group.
    /// The group row is kept: removing it would hide how the access is
    /// configured, which is what an administrator has to change.
    /// </param>
    public static PermissionsMatrixView Build(
        IReadOnlyList<PermissionGrant> grants,
        IReadOnlyDictionary<string, IReadOnlyList<GroupMember>>? groupMembers = null,
        IReadOnlyCollection<string>? inheritingObjectKeys = null)
    {
        grants = Expand(grants, groupMembers);
        var inheritingObjects = inheritingObjectKeys ?? [];
        // Object identity: the site is a single column; lists key on their GUID
        // so two lists sharing a title stay distinct; items key on list+id.
        var objects = grants
            .Select(g => (Key: ObjectKey(g), g.ObjectTitle, g.Scope, g.ListId, g.ItemId))
            .DistinctBy(x => x.Key)
            .OrderBy(x => x.Scope)                       // site, then lists, then items
            .ThenBy(x => x.ObjectTitle, StringComparer.OrdinalIgnoreCase)
            .Select(x => new MatrixObject(x.Key, x.ObjectTitle, x.Scope, x.ListId, x.ItemId))
            .ToList();

        var objectIndex = objects
            .Select((o, i) => (o.Key, i))
            .ToDictionary(x => x.Key, x => x.i);

        // Principals key on login, not display name: two different accounts can
        // share a display name, and merging them would invent access.
        var principals = grants
            .Select(g => new MatrixPrincipal(g.PrincipalLogin, g.PrincipalDisplayName, g.IsGroup))
            .DistinctBy(p => p.Login)
            .OrderBy(p => p.IsGroup ? 0 : 1)             // groups first: they explain the users
            .ThenBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var rows = new List<MatrixRow>(principals.Count);
        foreach (var principal in principals)
        {
            var cells = new MatrixCell[objects.Count];
            for (var c = 0; c < objects.Count; c++)
            {
                cells[c] = Locate(MatrixCell.None, objects[c], principal, inheritingObjects);
            }

            foreach (var grant in grants.Where(g => g.PrincipalLogin == principal.Login))
            {
                var i = objectIndex[ObjectKey(grant)];

                // A principal can hold several assignments on one object (rare
                // but legal). Merge rather than overwrite, and let a unique
                // grant win over an inherited one for the cell's flag.
                var existing = cells[i];
                var merged = existing.Roles.Concat(grant.Roles)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(r => r, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                // A direct grant beats an inherited one, and a direct grant
                // beats a group-derived one: if any part of this access was
                // configured on this object for this principal, the cell must
                // not claim it merely comes from somewhere else.
                // Provenance rule: a DIRECT grant wins, permanently. If the
                // principal is named on the object, revoking the group would
                // not revoke them — so the cell must not blame the group.
                // "Already direct" is readable off the existing cell: it has
                // access and no group recorded.
                var alreadyDirect = existing.HasAccess && existing.ViaGroups.Count == 0;

                List<string> via;
                if (grant.ViaGroup is null || alreadyDirect)
                {
                    via = [];
                }
                else
                {
                    via = existing.ViaGroups.ToList();
                    if (!via.Contains(grant.ViaGroup, StringComparer.OrdinalIgnoreCase))
                    {
                        via.Add(grant.ViaGroup);
                    }
                }

                cells[i] = existing with
                {
                    Roles = merged,
                    IsInherited = existing.HasAccess ? existing.IsInherited && grant.IsInherited : grant.IsInherited,
                    ViaGroups = via,
                };
            }

            rows.Add(new MatrixRow(principal, cells));
        }

        return new PermissionsMatrixView(objects, rows);
    }

    /// <summary>
    /// Adds an effective grant per group member. Membership is resolved one
    /// level deep: SharePoint groups cannot nest, and an AD/Entra group inside
    /// a SharePoint group is opaque from here — those stay as a single row, so
    /// the matrix never claims to know members it could not read.
    /// </summary>
    private static IReadOnlyList<PermissionGrant> Expand(
        IReadOnlyList<PermissionGrant> grants,
        IReadOnlyDictionary<string, IReadOnlyList<GroupMember>>? groupMembers)
    {
        if (groupMembers is null || groupMembers.Count == 0)
        {
            return grants;
        }

        var expanded = new List<PermissionGrant>(grants);

        foreach (var grant in grants.Where(g => g.IsGroup))
        {
            if (!groupMembers.TryGetValue(grant.PrincipalLogin, out var members))
            {
                continue;
            }

            foreach (var member in members)
            {
                expanded.Add(grant with
                {
                    PrincipalLogin = member.Login,
                    PrincipalDisplayName = member.DisplayName,
                    IsGroup = false,
                    ViaGroup = grant.PrincipalDisplayName,
                });
            }
        }

        return expanded;
    }

    /// <summary>Stamps a cell with where it sits in the matrix.</summary>
    private static MatrixCell Locate(
        MatrixCell cell,
        MatrixObject obj,
        MatrixPrincipal principal,
        IReadOnlyCollection<string> inheritingObjects) => cell with
        {
            ObjectKey = obj.Key,
            ObjectTitle = obj.Title,
            Scope = obj.Scope,
            ListId = obj.ListId,
            ItemId = obj.ItemId,
            PrincipalLogin = principal.Login,
            PrincipalDisplayName = principal.DisplayName,
            ObjectInherits = inheritingObjects.Contains(obj.Key),
        };

    private static string ObjectKey(PermissionGrant g) => g.Scope switch
    {
        PermissionScopeKind.Site => "site",
        PermissionScopeKind.List => $"list:{g.ListId:D}",
        _ => $"item:{g.ListId:D}:{g.ItemId}",
    };

    /// <summary>
    /// CSV of the pivoted matrix — one row per principal, one column per
    /// object. Exported rather than screenshotted is how these end up in an
    /// audit file.
    /// </summary>
    public static string ToCsv(PermissionsMatrixView view)
    {
        var sb = new StringBuilder();

        sb.Append("Principal;Type");
        foreach (var o in view.Objects)
        {
            sb.Append(';').Append(Escape(o.Title));
        }
        sb.AppendLine();

        foreach (var row in view.Rows)
        {
            sb.Append(Escape(row.Principal.DisplayName))
              .Append(';')
              .Append(row.Principal.IsGroup ? "Groupe" : "Utilisateur");

            foreach (var cell in row.Cells)
            {
                // The inherited marker travels into the export: a reviewer
                // needs to tell a deliberate grant from an inherited one.
                // Provenance travels into the export: a reviewer has to tell a
                // deliberate grant from an inherited or group-derived one.
                var suffix = !cell.HasAccess ? ""
                    : cell.ViaGroups.Count > 0 ? $" (via {string.Join(", ", cell.ViaGroups)})"
                    : cell.IsInherited ? " (hérité)"
                    : "";
                var text = cell.HasAccess ? cell.Text + suffix : "";
                sb.Append(';').Append(Escape(text));
            }
            sb.AppendLine();
        }

        return sb.ToString();
    }

    private static string Escape(string value) =>
        value.Contains(';') || value.Contains('"') || value.Contains('\n')
            ? '"' + value.Replace("\"", "\"\"") + '"'
            : value;
}
