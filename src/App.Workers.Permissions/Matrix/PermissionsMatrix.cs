namespace LINKK.Workers.Permissions.Matrix;

public enum PermissionScopeKind
{
    Site,
    List,
    Item,
}

/// <summary>
/// One principal holding one or more permission levels on one securable object.
///
/// This is the raw reading, before any pivoting: SharePoint stores permissions
/// as role assignments per object, and that is what the scan returns. The
/// matrix shape is derived from these.
/// </summary>
public sealed record PermissionGrant
{
    public required PermissionScopeKind Scope { get; init; }

    /// <summary>Display name of the securable object (site title, list title,
    /// or "List / item #42").</summary>
    public required string ObjectTitle { get; init; }

    public string? ObjectUrl { get; init; }
    public Guid? ListId { get; init; }
    public int? ItemId { get; init; }

    /// <summary>Login or e-mail; the stable identity of the principal.</summary>
    public required string PrincipalLogin { get; init; }

    public required string PrincipalDisplayName { get; init; }

    public required bool IsGroup { get; init; }

    /// <summary>Permission levels bound on this object, e.g. ["Contribute"].</summary>
    public required IReadOnlyList<string> Roles { get; init; }

    /// <summary>
    /// True when the object does NOT break inheritance, i.e. the grant is the
    /// parent's. Inherited grants are what make a matrix readable — without
    /// them the picture has holes exactly where nothing special happens.
    /// </summary>
    public required bool IsInherited { get; init; }

    /// <summary>
    /// Display name of the SharePoint group that confers this access, when the
    /// grant was derived by expanding a group's membership. Null for a grant
    /// read directly off the object.
    ///
    /// This is what turns "Équipe RH can contribute" into "Alice can
    /// contribute, via Équipe RH" — the question a permissions review actually
    /// asks, and the one a raw role-assignment dump cannot answer.
    /// </summary>
    public string? ViaGroup { get; init; }

    public string RolesText => string.Join(", ", Roles);
}

/// <summary>What the scan was allowed to look at.</summary>
public sealed record PermissionsMatrixOptions
{
    /// <summary>Include per-list role assignments. On by default — a site-only
    /// matrix answers almost nothing.</summary>
    public bool IncludeLists { get; init; } = true;

    /// <summary>
    /// Walk items with unique permissions. OFF by default and capped: a library
    /// where every document was shared individually turns this into tens of
    /// thousands of reads, and the resulting matrix is unreadable anyway.
    /// </summary>
    public bool IncludeItemLevel { get; init; }

    /// <summary>Per-list ceiling for the item-level walk.</summary>
    public int MaxItemsPerList { get; init; } = 200;

    /// <summary>
    /// Resolve SharePoint group membership and add a row per member, marked
    /// with the group that grants the access. On by default: a matrix listing
    /// only groups tells you nothing about who is actually inside them.
    /// </summary>
    public bool ExpandGroups { get; init; } = true;

    /// <summary>
    /// Keep objects that merely inherit. Turning this off answers the question
    /// most governance reviews actually ask: "where has someone broken
    /// inheritance?".
    /// </summary>
    public bool IncludeInherited { get; init; } = true;
}

/// <summary>A member of a SharePoint group.</summary>
public sealed record GroupMember(string Login, string DisplayName);

public sealed record PermissionsMatrixResult
{
    public required IReadOnlyList<PermissionGrant> Grants { get; init; }

    /// <summary>Members of each SharePoint group, keyed by group login.
    /// Empty when group expansion was off or membership was unreadable.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<GroupMember>> GroupMembers { get; init; }
        = new Dictionary<string, IReadOnlyList<GroupMember>>();
    /// <summary>
    /// Keys of the objects that still inherit from their parent. The editor
    /// needs this: an edit on one of them requires breaking inheritance first,
    /// and SharePoint will not do that implicitly.
    /// </summary>
    public IReadOnlyList<string> InheritingObjectKeys { get; init; } = [];

    public required int ObjectsScanned { get; init; }
    public required int ObjectsWithUniquePermissions { get; init; }
    public required TimeSpan Duration { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = [];
}
