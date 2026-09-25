namespace LINKK.Workers.Permissions.Matrix;

public enum PermissionChangeKind
{
    /// <summary>Give a principal a permission level it did not have here.</summary>
    GrantRole,

    /// <summary>Replace a principal's levels on this object with one level.</summary>
    ChangeRole,

    /// <summary>Remove every role assignment a principal holds on this object.</summary>
    RemoveAccess,

    /// <summary>Stop inheriting from the parent.</summary>
    BreakInheritance,

    /// <summary>Go back to inheriting; every unique assignment here is dropped.</summary>
    RestoreInheritance,
}

/// <summary>
/// One pending edit. Nothing here has touched SharePoint: changes accumulate in
/// a basket, get planned and validated, and are only then applied — permissions
/// are not something to change one accidental click at a time.
/// </summary>
public sealed record PermissionChange
{
    public required PermissionChangeKind Kind { get; init; }
    public required PermissionScopeKind Scope { get; init; }

    /// <summary>Object identity, matching <c>MatrixObject.Key</c>.</summary>
    public required string ObjectKey { get; init; }
    public required string ObjectTitle { get; init; }

    public Guid? ListId { get; init; }
    public int? ItemId { get; init; }

    /// <summary>Null for inheritance changes, which are object-wide.</summary>
    public string? PrincipalLogin { get; init; }
    public string? PrincipalDisplayName { get; init; }

    /// <summary>Target level for Grant/Change.</summary>
    public string? RoleName { get; init; }

    /// <summary>What the principal holds today, for the confirmation summary.</summary>
    public IReadOnlyList<string> PreviousRoles { get; init; } = [];

    /// <summary>
    /// On BreakInheritance: keep the parent's assignments as a starting point.
    /// True is the safe default — breaking with an empty ACL instantly locks
    /// everyone out of the object except site admins.
    /// </summary>
    public bool CopyExistingOnBreak { get; init; } = true;

    /// <summary>
    /// True when the planner inserted this change itself rather than the user
    /// asking for it. Surfaced in the basket so nobody is surprised by an
    /// operation they did not request.
    /// </summary>
    public bool IsImplied { get; init; }

    /// <summary>One line describing the effect, in the user's terms.</summary>
    public string Description => Kind switch
    {
        PermissionChangeKind.GrantRole =>
            $"Donner « {RoleName} » à {PrincipalDisplayName} sur {ObjectTitle}",
        PermissionChangeKind.ChangeRole =>
            $"Passer {PrincipalDisplayName} en « {RoleName} » sur {ObjectTitle}" +
            (PreviousRoles.Count > 0 ? $" (était : {string.Join(", ", PreviousRoles)})" : ""),
        PermissionChangeKind.RemoveAccess =>
            $"Retirer l'accès de {PrincipalDisplayName} sur {ObjectTitle}" +
            (PreviousRoles.Count > 0 ? $" (perd : {string.Join(", ", PreviousRoles)})" : ""),
        PermissionChangeKind.BreakInheritance =>
            $"Rompre l'héritage sur {ObjectTitle}" +
            (CopyExistingOnBreak ? " (en conservant les accès actuels)" : " (en repartant de zéro)"),
        _ => $"Rétablir l'héritage sur {ObjectTitle} — les accès spécifiques seront perdus",
    };

    /// <summary>
    /// Changes that remove access or reset an ACL. They are the ones worth a
    /// second look before applying, and the ones counted in the confirmation.
    /// </summary>
    public bool IsDestructive =>
        Kind is PermissionChangeKind.RemoveAccess
             or PermissionChangeKind.RestoreInheritance
        || (Kind == PermissionChangeKind.BreakInheritance && !CopyExistingOnBreak);
}

public sealed record PermissionChangeOutcome(
    PermissionChange Change,
    bool Succeeded,
    string? Error);

public sealed record PermissionApplyResult
{
    public required IReadOnlyList<PermissionChangeOutcome> Outcomes { get; init; }
    public required TimeSpan Duration { get; init; }

    public int Applied => Outcomes.Count(o => o.Succeeded);
    public int Failed => Outcomes.Count(o => !o.Succeeded);
}
