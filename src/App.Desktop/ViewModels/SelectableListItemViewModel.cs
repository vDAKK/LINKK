using System.Diagnostics;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LINKK.Workers.Discovery;
using LINKK.Workers.MigrationApi.ListCopy;
using LINKK.Workers.PowerPlatform;

namespace LINKK.Desktop.ViewModels;

/// <summary>
/// (Id, Title) pair used to populate the per-list "target list" dropdown
/// when a row is in ItemsOnly mode. Sourced from the target site once at
/// load time and shared by every row.
/// </summary>
public sealed record TargetListChoice(Guid Id, string Title)
{
    public override string ToString() => Title;
}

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

    /// <summary>
    /// Per-list migration mode. ShareGate-style split:
    ///   • StructureAndContent (default) — provision target list + copy
    ///     all schema/views/items.
    ///   • ItemsOnly — copy items only into <see cref="SelectedTargetList"/>;
    ///     skip schema / CT / view phases. The target list must already
    ///     exist on the target site.
    /// </summary>
    [ObservableProperty] private ListCopyMode _mode = ListCopyMode.StructureAndContent;

    /// <summary>
    /// User-selected target list when <see cref="Mode"/> is ItemsOnly.
    /// Auto-matches by source title at load time; user can override
    /// with the dropdown in the UI.
    /// </summary>
    [ObservableProperty] private TargetListChoice? _selectedTargetList;

    /// <summary>
    /// Optional OData $filter expression applied to the source items
    /// load. Used by the simple "items only" mode. Example:
    /// <c>Status eq 'Active'</c>. When the advanced picker is used,
    /// <see cref="SelectedItemIds"/> takes precedence over this.
    /// </summary>
    [ObservableProperty] private string? _itemFilter;

    /// <summary>
    /// Explicit list of source item IDs to copy, populated by the
    /// advanced item picker. When non-null/non-empty, restricts the
    /// copy to exactly these rows.
    /// </summary>
    [ObservableProperty] private IReadOnlyList<int>? _selectedItemIds;

    /// <summary>
    /// Set by the parent VM after the Power Apps custom-form scan runs.
    /// Non-null means "this list has a customized Power Apps form on the
    /// source"; the binding carries everything needed to export + republish
    /// (the app GUID, the owning env id, the display name shown in the
    /// badge). Null means either no scan was run or no form was found.
    /// </summary>
    [ObservableProperty] private CustomFormBinding? _customForm;

    /// <summary>
    /// Per-list action for the detected custom form. Defaults to
    /// <see cref="CustomFormAction.None"/> — meaning the form is left
    /// alone (the target list will use SharePoint's default form unless
    /// the user explicitly chooses Migrate or Strip). When
    /// <see cref="CustomForm"/> is null this property has no effect.
    /// </summary>
    [ObservableProperty] private CustomFormAction _formAction = CustomFormAction.None;

    /// <summary>True when a customized Power Apps form was detected on
    /// this list. Bound to the visibility of the form-action dropdown
    /// and the "formulaire Power Apps" badge in the migration grid.</summary>
    public bool HasCustomForm => CustomForm is not null;

    /// <summary>Display name of the detected form-app, e.g. "MyList — Form".
    /// Used by the badge tooltip and the form-action dropdown header.</summary>
    public string? FormDisplayName => CustomForm?.DisplayName;

    partial void OnCustomFormChanged(CustomFormBinding? value)
    {
        OnPropertyChanged(nameof(HasCustomForm));
        OnPropertyChanged(nameof(FormDisplayName));
        // Snap action to "None" when the binding clears (e.g. a re-scan
        // came back empty). Otherwise the leftover action would be stale.
        if (value is null && FormAction != CustomFormAction.None)
        {
            FormAction = CustomFormAction.None;
        }
    }

    /// <summary>
    /// Two-way booleans exposed for the three FormAction radio buttons in
    /// the FormsMapping wizard step. We can't bind a radio to a single
    /// enum field via <c>EnumToBoolConverter</c> because its
    /// <c>ConvertBack</c> returns <c>DoNothing</c> — same pattern as the
    /// <see cref="IsItemsOnly"/> two-state toggle higher up.
    /// </summary>
    public bool IsFormActionNone
    {
        get => FormAction == CustomFormAction.None;
        set { if (value) FormAction = CustomFormAction.None; }
    }

    public bool IsFormActionMigrate
    {
        get => FormAction == CustomFormAction.Migrate;
        set { if (value) FormAction = CustomFormAction.Migrate; }
    }

    public bool IsFormActionStrip
    {
        get => FormAction == CustomFormAction.Strip;
        set { if (value) FormAction = CustomFormAction.Strip; }
    }

    partial void OnFormActionChanged(CustomFormAction value)
    {
        OnPropertyChanged(nameof(IsFormActionNone));
        OnPropertyChanged(nameof(IsFormActionMigrate));
        OnPropertyChanged(nameof(IsFormActionStrip));
    }

    /// <summary>
    /// Shared collection of target lists, set by the parent view-model
    /// after <see cref="LoadTargetTitlesAsync"/> runs. The XAML row
    /// binds the ItemsOnly destination ComboBox to this property.
    /// </summary>
    public System.Collections.ObjectModel.ObservableCollection<TargetListChoice>? AvailableTargetLists { get; set; }

    /// <summary>
    /// True when this row is in ItemsOnly mode. Two-way bound to the
    /// per-row "Items uniquement" checkbox in the UI; setting it
    /// switches <see cref="Mode"/> accordingly.
    /// </summary>
    public bool IsItemsOnly
    {
        get => Mode == ListCopyMode.ItemsOnly;
        set
        {
            var newMode = value ? ListCopyMode.ItemsOnly : ListCopyMode.StructureAndContent;
            if (newMode != Mode) Mode = newMode;
        }
    }

    partial void OnModeChanged(ListCopyMode value)
    {
        OnPropertyChanged(nameof(IsItemsOnly));
    }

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
