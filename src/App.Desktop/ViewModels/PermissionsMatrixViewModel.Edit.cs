using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LINKK.Workers.Permissions.Matrix;
using Microsoft.Extensions.Logging;

namespace LINKK.Desktop.ViewModels;

/// <summary>
/// The editing half of the permissions matrix.
///
/// Nothing here writes to SharePoint. Every action drops a
/// <see cref="PermissionChange"/> into a basket; the basket is planned,
/// reviewed and only then applied, behind an explicit confirmation. Permissions
/// are not something to change one accidental click at a time, and an ACL edit
/// that happened before the user could read what it said would be exactly the
/// wrong behaviour.
/// </summary>
public sealed partial class PermissionsMatrixViewModel
{
    /// <summary>Pending edits, in the order the user made them.</summary>
    public ObservableCollection<PermissionChange> PendingChanges { get; } = [];

    /// <summary>The planner's output — what will actually run, including any
    /// operation it had to insert itself.</summary>
    public ObservableCollection<PermissionChange> PlannedChanges { get; } = [];

    /// <summary>Warnings the planner raised about the basket.</summary>
    public ObservableCollection<string> PlanNotes { get; } = [];

    public ObservableCollection<PermissionChangeOutcome> LastOutcomes { get; } = [];

    /// <summary>Permission levels offered when granting. Sourced from the scan
    /// so a site with custom levels offers them too.</summary>
    public ObservableCollection<string> AvailableRoles { get; } = [];

    [ObservableProperty] private bool _isApplying;
    [ObservableProperty] private string _applySummary = "";
    [ObservableProperty] private bool _isConfirmingApply;

    /// <summary>Cell being edited by the inline role picker, or null.</summary>
    [ObservableProperty] private MatrixCell? _editTarget;

    [ObservableProperty] private string? _editRole;

    public bool HasPendingChanges => PendingChanges.Count > 0;
    public bool HasOutcomes => LastOutcomes.Count > 0;
    public bool HasPlanNotes => PlanNotes.Count > 0;

    public int DestructiveCount => PlannedChanges.Count(c => c.IsDestructive);
    public bool HasDestructiveChanges => DestructiveCount > 0;

    public string PendingLine => PendingChanges.Count switch
    {
        0 => "Aucune modification en attente",
        1 => "1 modification en attente",
        _ => $"{PendingChanges.Count} modifications en attente",
    };

    /// <summary>
    /// Spelled out on the confirmation button so the count of irreversible
    /// operations is visible at the moment of clicking, not buried in a list.
    /// </summary>
    public string ConfirmLine => DestructiveCount == 0
        ? $"Appliquer {PlannedChanges.Count} modification(s) sur SharePoint ?"
        : $"Appliquer {PlannedChanges.Count} modification(s), dont {DestructiveCount} " +
          "qui retirent des accès ? Cette action est immédiate et non annulable.";

    // ── Building the basket ─────────────────────────────────────────────────

    [RelayCommand]
    private void StartEdit(MatrixCell? cell)
    {
        if (cell is null) return;
        EditTarget = cell;
        EditRole = cell.Roles.FirstOrDefault() ?? AvailableRoles.FirstOrDefault();
    }

    [RelayCommand]
    private void CancelEdit()
    {
        EditTarget = null;
        EditRole = null;
    }

    /// <summary>Confirms the inline role picker into a pending change.</summary>
    [RelayCommand]
    private void CommitEdit()
    {
        if (EditTarget is not { } cell || string.IsNullOrEmpty(EditRole))
        {
            return;
        }

        // Change vs Grant matters: Change replaces the existing levels, Grant
        // adds one. Picking the wrong one silently widens access.
        Add(new PermissionChange
        {
            Kind = cell.HasAccess ? PermissionChangeKind.ChangeRole : PermissionChangeKind.GrantRole,
            Scope = cell.Scope,
            ObjectKey = cell.ObjectKey,
            ObjectTitle = cell.ObjectTitle,
            ListId = cell.ListId,
            ItemId = cell.ItemId,
            PrincipalLogin = cell.PrincipalLogin,
            PrincipalDisplayName = cell.PrincipalDisplayName,
            RoleName = EditRole,
            PreviousRoles = cell.Roles,
        });

        CancelEdit();
    }

    [RelayCommand]
    private void RemoveAccess(MatrixCell? cell)
    {
        if (cell is null || !cell.HasAccess) return;

        Add(new PermissionChange
        {
            Kind = PermissionChangeKind.RemoveAccess,
            Scope = cell.Scope,
            ObjectKey = cell.ObjectKey,
            ObjectTitle = cell.ObjectTitle,
            ListId = cell.ListId,
            ItemId = cell.ItemId,
            PrincipalLogin = cell.PrincipalLogin,
            PrincipalDisplayName = cell.PrincipalDisplayName,
            PreviousRoles = cell.Roles,
        });
    }

    [RelayCommand]
    private void BreakInheritance(MatrixCell? cell)
    {
        if (cell is null) return;

        Add(new PermissionChange
        {
            Kind = PermissionChangeKind.BreakInheritance,
            Scope = cell.Scope,
            ObjectKey = cell.ObjectKey,
            ObjectTitle = cell.ObjectTitle,
            ListId = cell.ListId,
            ItemId = cell.ItemId,
            CopyExistingOnBreak = true,
        });
    }

    [RelayCommand]
    private void RestoreInheritance(MatrixCell? cell)
    {
        if (cell is null) return;

        Add(new PermissionChange
        {
            Kind = PermissionChangeKind.RestoreInheritance,
            Scope = cell.Scope,
            ObjectKey = cell.ObjectKey,
            ObjectTitle = cell.ObjectTitle,
            ListId = cell.ListId,
            ItemId = cell.ItemId,
        });
    }

    /// <summary>Removes a principal's access everywhere it currently has any.</summary>
    [RelayCommand]
    private void RemovePrincipalEverywhere(MatrixRowVm? row)
    {
        if (row is null) return;

        // Only the direct grants: an inherited or group-derived access is not
        // revocable here, and pretending otherwise would queue writes that
        // cannot do what the menu promised.
        foreach (var cell in row.Row.Cells.Where(c => c.IsDirectGrant))
        {
            RemoveAccess(cell);
        }
    }

    /// <summary>
    /// True when this cell already has an edit staged. Lets the grid show what
    /// is pending without anything having been applied.
    /// </summary>
    public bool IsCellPending(MatrixCell cell) =>
        PendingChanges.Any(c =>
            string.Equals(c.ObjectKey, cell.ObjectKey, StringComparison.OrdinalIgnoreCase)
            && string.Equals(c.PrincipalLogin, cell.PrincipalLogin, StringComparison.OrdinalIgnoreCase));

    [RelayCommand]
    private void DiscardChange(PermissionChange? change)
    {
        if (change is null) return;
        PendingChanges.Remove(change);
        Replan();
    }

    [RelayCommand]
    private void DiscardAll()
    {
        PendingChanges.Clear();
        Replan();
    }

    private void Add(PermissionChange change)
    {
        PendingChanges.Add(change);
        Replan();
    }

    /// <summary>
    /// Re-runs the planner over the whole basket. Cheap, pure, and done on
    /// every edit so what the user reviews is always what would actually run.
    /// </summary>
    private void Replan()
    {
        var inheriting = _full?.Objects
            .Where(o => _inheritingKeys.Contains(o.Key))
            .Select(o => o.Key)
            .ToList() ?? [];

        var plan = PermissionChangePlanner.Plan(PendingChanges.ToList(), inheriting);

        PlannedChanges.Clear();
        foreach (var c in plan.Ordered) PlannedChanges.Add(c);

        PlanNotes.Clear();
        foreach (var n in plan.Notes) PlanNotes.Add(n);

        // Refresh the staged outline in place rather than rebuilding the rows,
        // which would throw away the user's scroll position.
        foreach (var cell in Rows.SelectMany(r => r.Cells))
        {
            cell.RefreshPending();
        }

        OnPropertyChanged(nameof(HasPendingChanges));
        OnPropertyChanged(nameof(HasPlanNotes));
        OnPropertyChanged(nameof(PendingLine));
        OnPropertyChanged(nameof(DestructiveCount));
        OnPropertyChanged(nameof(HasDestructiveChanges));
        OnPropertyChanged(nameof(ConfirmLine));
        ApplyChangesCommand.NotifyCanExecuteChanged();
    }

    // ── Applying ────────────────────────────────────────────────────────────

    /// <summary>
    /// First click arms, second applies — the same two-step used before a
    /// migration run, for the same reason: this writes to production and
    /// cannot be undone from here.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanApply))]
    private async Task ApplyChangesAsync()
    {
        if (!IsConfirmingApply)
        {
            IsConfirmingApply = true;
            return;
        }

        IsConfirmingApply = false;

        if (_source is null || PlannedChanges.Count == 0)
        {
            return;
        }

        IsApplying = true;
        LastOutcomes.Clear();
        _cts = new CancellationTokenSource();

        var progress = new Progress<MatrixScanProgress>(p =>
        {
            CurrentObject = p.CurrentObject;
            PercentComplete = p.PercentComplete * 100.0;
        });

        try
        {
            var result = await _edit
                .ApplyAsync(_source, PlannedChanges.ToList(), progress, _cts.Token)
                .ConfigureAwait(true);

            foreach (var o in result.Outcomes)
            {
                LastOutcomes.Add(o);
            }

            ApplySummary = result.Failed == 0
                ? $"{result.Applied} modification(s) appliquée(s) en {result.Duration:mm\\:ss}."
                : $"{result.Applied} appliquée(s), {result.Failed} en échec — voir le détail ci-dessous.";

            // Only the changes that landed leave the basket; a failed one stays
            // so the user can retry it rather than lose it silently.
            foreach (var applied in result.Outcomes.Where(o => o.Succeeded).Select(o => o.Change))
            {
                PendingChanges.Remove(applied);
            }
            Replan();

            // The matrix on screen is now stale by construction.
            await ScanAsync().ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            ApplySummary = "Application annulée — les modifications déjà écrites sont conservées.";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Applying permission changes failed");
            ApplySummary = $"Échec : {ex.Message}";
        }
        finally
        {
            IsApplying = false;
            CurrentObject = "";
            _cts?.Dispose();
            _cts = null;
            OnPropertyChanged(nameof(HasOutcomes));
        }
    }

    private bool CanApply() => PlannedChanges.Count > 0 && !IsApplying && !IsScanning;

    [RelayCommand]
    private void CancelApplyConfirmation() => IsConfirmingApply = false;
}
