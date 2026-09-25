namespace LINKK.Workers.Permissions.Matrix;

public sealed record PlannedChanges(
    IReadOnlyList<PermissionChange> Ordered,
    IReadOnlyList<string> Notes);

/// <summary>
/// Turns a basket of user edits into a safe, ordered sequence of SharePoint
/// operations.
///
/// Pure and deterministic, because this is where the damage would happen and it
/// must be provable without a tenant. Four things it guarantees:
///
///  1. <b>Inheritance first.</b> Granting on an object that still inherits is
///     impossible in SharePoint; the break is inserted, flagged as implied so
///     the user sees an operation they did not type.
///  2. <b>Ordering.</b> Breaks before grants, restores last — a restore wipes
///     the unique ACL, so running it after a grant would silently undo it.
///  3. <b>Collapsing.</b> Two edits on the same cell keep only the last, and a
///     RestoreInheritance makes every per-principal edit on that object moot.
///  4. <b>No empty lockout by accident.</b> A break that does not copy the
///     parent ACL is called out.
/// </summary>
public static class PermissionChangePlanner
{
    public static PlannedChanges Plan(
        IReadOnlyList<PermissionChange> basket,
        IReadOnlyCollection<string> objectsThatInherit)
    {
        var notes = new List<string>();
        if (basket.Count == 0)
        {
            return new PlannedChanges([], notes);
        }

        // ── 3a. A restore wipes the object's unique ACL, so any per-principal
        // edit on that same object would be written and then thrown away.
        var restored = basket
            .Where(c => c.Kind == PermissionChangeKind.RestoreInheritance)
            .Select(c => c.ObjectKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var kept = new List<PermissionChange>();
        foreach (var change in basket)
        {
            if (change.Kind != PermissionChangeKind.RestoreInheritance
                && restored.Contains(change.ObjectKey))
            {
                notes.Add(
                    $"« {change.Description} » est ignoré : l'héritage est rétabli sur " +
                    $"{change.ObjectTitle}, ce qui efface les accès spécifiques.");
                continue;
            }
            kept.Add(change);
        }

        // ── 3b. Last edit wins per (object, principal, kind-family). Clicking
        // Contribute then Read on one cell must produce one operation.
        var collapsed = new List<PermissionChange>();
        foreach (var change in Enumerable.Reverse(kept.ToList()))
        {
            var isDuplicate = collapsed.Any(c =>
                c.ObjectKey.Equals(change.ObjectKey, StringComparison.OrdinalIgnoreCase)
                && string.Equals(c.PrincipalLogin, change.PrincipalLogin, StringComparison.OrdinalIgnoreCase)
                && Family(c.Kind) == Family(change.Kind));

            if (isDuplicate)
            {
                continue;
            }
            collapsed.Add(change);
        }
        collapsed.Reverse();

        // ── 1. Implied breaks. Granting or removing on an inheriting object
        // needs a break first, and SharePoint will not do it for us.
        var needsBreak = collapsed
            .Where(c => c.PrincipalLogin is not null && objectsThatInherit.Contains(c.ObjectKey))
            .Select(c => (c.ObjectKey, c.ObjectTitle, c.Scope, c.ListId, c.ItemId))
            .Distinct()
            .ToList();

        var implied = new List<PermissionChange>();
        foreach (var (key, title, scope, listId, itemId) in needsBreak)
        {
            var alreadyBreaking = collapsed.Any(c =>
                c.Kind == PermissionChangeKind.BreakInheritance
                && c.ObjectKey.Equals(key, StringComparison.OrdinalIgnoreCase));

            if (alreadyBreaking)
            {
                continue;
            }

            implied.Add(new PermissionChange
            {
                Kind = PermissionChangeKind.BreakInheritance,
                Scope = scope,
                ObjectKey = key,
                ObjectTitle = title,
                ListId = listId,
                ItemId = itemId,
                CopyExistingOnBreak = true,
                IsImplied = true,
            });

            notes.Add(
                $"{title} hérite encore de son parent : l'héritage sera rompu " +
                "automatiquement (les accès actuels sont conservés) avant d'appliquer vos modifications.");
        }

        // ── 4. Flag a break that starts from an empty ACL.
        foreach (var c in collapsed.Where(c =>
                     c.Kind == PermissionChangeKind.BreakInheritance && !c.CopyExistingOnBreak))
        {
            notes.Add(
                $"{c.ObjectTitle} : l'héritage est rompu SANS conserver les accès actuels. " +
                "Seuls les administrateurs de collection garderont l'accès tant que rien n'est réattribué.");
        }

        // ── 2. Order: breaks, then per-principal edits, then restores.
        var ordered = implied
            .Concat(collapsed.Where(c => c.Kind == PermissionChangeKind.BreakInheritance))
            .Concat(collapsed.Where(c => c.PrincipalLogin is not null))
            .Concat(collapsed.Where(c => c.Kind == PermissionChangeKind.RestoreInheritance))
            .ToList();

        return new PlannedChanges(ordered, notes);
    }

    /// <summary>
    /// Grant / Change / Remove all rewrite one principal's access on one
    /// object, so they are interchangeable for the "last edit wins" rule.
    /// Inheritance changes are object-wide and form their own family.
    /// </summary>
    private static int Family(PermissionChangeKind kind) => kind switch
    {
        PermissionChangeKind.GrantRole
            or PermissionChangeKind.ChangeRole
            or PermissionChangeKind.RemoveAccess => 0,
        _ => 1,
    };
}
