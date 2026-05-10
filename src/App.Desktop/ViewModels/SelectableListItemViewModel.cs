using System.Diagnostics;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LINKK.Workers.Discovery;

namespace LINKK.Desktop.ViewModels;

/// <summary>
/// Wraps a <see cref="DiscoveredItem"/> with mutable per-row state for the migration
/// browser: selection checkbox, an overridable target title (defaults to the source
/// title), and an overridable per-list <c>CopyItems</c> flag (defaults to true; the
/// global toggle still applies as the bulk default in the migration view-model).
/// </summary>
public partial class SelectableListItemViewModel : ObservableObject
{
    public DiscoveredItem Item { get; }

    [ObservableProperty] private bool _isSelected;

    /// <summary>
    /// Display + internal name the list will get on target. SharePoint derives the
    /// URL slug automatically from this value, so changing it changes both the
    /// display name and the URL segment.
    /// </summary>
    [ObservableProperty] private string _targetTitle;

    /// <summary>
    /// Per-list override: when false, this specific list is migrated schema-only
    /// even if the global "Copier le contenu" toggle is on. Defaults to true.
    /// </summary>
    [ObservableProperty] private bool _copyItems = true;

    /// <summary>
    /// True when a list with the same effective target title already exists on the
    /// target site. Set by the migration view-model after loading target lists.
    /// Used by the UI to surface a clash hint pill before the user clicks Run.
    /// </summary>
    [ObservableProperty] private bool _targetExists;

    /// <summary>
    /// True when the list was added to the selection automatically because another
    /// selected list has a Lookup field pointing to it. Auto-included lists must
    /// migrate items (not just schema) so the Lookup values on the dependent list
    /// resolve to real rows on target — schema-only would leave them blank.
    /// </summary>
    [ObservableProperty] private bool _isAutoIncluded;

    public string Title => Item.Title;
    public string Kind => Item.Kind.ToString();
    public int? ItemCount => Item.ItemCount;
    public string Url => Item.Url;
    public bool HasUniqueRoleAssignments => Item.HasUniqueRoleAssignments;

    public SelectableListItemViewModel(DiscoveredItem item, bool selected = false)
    {
        Item = item;
        _isSelected = selected;
        _targetTitle = item.Title;
    }

    /// <summary>
    /// Returns the user-chosen target title only if it differs from the source
    /// title — passing the same value as Override would force SP to "rename" to
    /// the same string and trigger a noop UpdateAsync round-trip.
    /// </summary>
    public string? EffectiveTargetTitleOverride =>
        string.Equals(TargetTitle?.Trim(), Item.Title, StringComparison.Ordinal)
            ? null
            : (string.IsNullOrWhiteSpace(TargetTitle) ? null : TargetTitle.Trim());

    /// <summary>Open the source list URL in the system browser. Bound to a
    /// right-click context-menu entry on each row.</summary>
    [RelayCommand]
    private void OpenInBrowser()
    {
        if (string.IsNullOrEmpty(Url))
        {
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(Url) { UseShellExecute = true });
        }
        catch
        {
            // Best-effort.
        }
    }

    [RelayCommand]
    private async Task CopyUrlAsync()
    {
        if (await SetClipboardTextAsync(Url))
        {
            ToastBus.Show("URL copiée dans le presse-papiers", ToastType.Success);
        }
    }

    [RelayCommand]
    private async Task CopyGuidAsync()
    {
        var g = Item.ListId?.ToString("N") ?? "";
        if (await SetClipboardTextAsync(g))
        {
            ToastBus.Show("GUID copié dans le presse-papiers", ToastType.Success);
        }
    }

    private static async Task<bool> SetClipboardTextAsync(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        try
        {
            // Avalonia 11 routes clipboard through the active TopLevel; on the
            // classic desktop lifetime the MainWindow's clipboard is the right
            // surface to push to. Fully-qualified to disambiguate from the
            // LINKK.Application namespace.
            if (global::Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
                && desktop.MainWindow?.Clipboard is IClipboard cb)
            {
                await cb.SetTextAsync(text).ConfigureAwait(false);
                return true;
            }
        }
        catch
        {
        }
        return false;
    }
}
