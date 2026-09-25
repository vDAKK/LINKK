using System.ComponentModel;
using LINKK.Workers.Permissions.Matrix;

namespace LINKK.Desktop.ViewModels;

/// <summary>
/// A matrix cell paired with the screen that owns it.
///
/// The back-reference exists for one reason: a <c>ContextMenu</c> lives in a
/// popup, detached from the visual tree of the control that opened it, so
/// <c>$parent[ItemsControl]</c> resolves to nothing from inside one. Menu items
/// bound that way silently do nothing — which is exactly what happened. Giving
/// the cell an <see cref="Owner"/> lets the menu reach the commands through its
/// own DataContext, which a ContextMenu does inherit.
/// </summary>
public sealed class MatrixCellVm : INotifyPropertyChanged
{
    public MatrixCellVm(MatrixCell cell, PermissionsMatrixViewModel owner)
    {
        Cell = cell;
        Owner = owner;
    }

    public MatrixCell Cell { get; }
    public PermissionsMatrixViewModel Owner { get; }

    // Pass-throughs so the cell template binds to one object.
    public string ShortText => Cell.ShortText;
    public string Explanation => Cell.Explanation;
    public string CoordinateLabel => Cell.CoordinateLabel;
    public bool HasAccess => Cell.HasAccess;
    public bool IsDirectGrant => Cell.IsDirectGrant;
    public bool IsViaGroup => Cell.IsViaGroup;
    public bool IsInheritedAccess => Cell.IsInheritedAccess;
    public bool ObjectInherits => Cell.ObjectInherits;

    /// <summary>True when this exact cell has an edit waiting in the basket, so
    /// the grid shows what is staged without applying anything.</summary>
    public bool IsPending => Owner.IsCellPending(Cell);

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>
    /// Re-evaluates the staged flag. Called when the basket changes, instead of
    /// rebuilding the rows: a rebuild would reset the scroll position of a
    /// matrix the user is in the middle of reading.
    /// </summary>
    public void RefreshPending() =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsPending)));
}

/// <summary>A matrix row, with the same back-reference for its own menu.</summary>
public sealed class MatrixRowVm
{
    public MatrixRowVm(MatrixRow row, PermissionsMatrixViewModel owner)
    {
        Row = row;
        Owner = owner;
        Cells = row.Cells.Select(c => new MatrixCellVm(c, owner)).ToList();
    }

    public MatrixRow Row { get; }
    public PermissionsMatrixViewModel Owner { get; }
    public IReadOnlyList<MatrixCellVm> Cells { get; }

    public MatrixPrincipal Principal => Row.Principal;
    public string SubtitleText => Row.SubtitleText;
    public int AccessCount => Row.AccessCount;
    public int UniqueAccessCount => Row.UniqueAccessCount;
}
