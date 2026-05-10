using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LINKK.Domain;
using LINKK.Workers.MigrationApi.ListCopy;
using Microsoft.Extensions.Logging;

namespace LINKK.Desktop.ViewModels;

/// <summary>
/// One row in the advanced item picker grid. Mutable selection state plus
/// read-only metadata pulled from <see cref="SourceItem"/>. Kept ObservableObject
/// so the checkbox binding round-trips into the parent VM's <c>SelectedCount</c>
/// without us needing a per-row event subscription.
/// </summary>
public partial class ItemPickerRowViewModel : ObservableObject
{
    [ObservableProperty] private bool _isSelected;

    public required int Id { get; init; }
    public required string Title { get; init; }
    public DateTime? Modified { get; init; }
    public string? EditorName { get; init; }

    /// <summary>Pretty date for the grid; empty when SP returned no Modified.</summary>
    public string ModifiedText => Modified is { } m ? m.ToLocalTime().ToString("yyyy-MM-dd HH:mm") : "";
}

/// <summary>
/// View-model behind the modal "Choisir items…" dialog. Loads source rows
/// page-by-page via <see cref="ISourceItemBrowser"/>, debounces a Title
/// search box, and exposes <see cref="AcceptedIds"/> on close so the
/// caller can copy them onto <see cref="SelectableListItemViewModel.SelectedItemIds"/>.
/// Cancel = <see cref="AcceptedIds"/> stays null (caller MUST distinguish
/// null from empty: empty means "user wants nothing", null means "cancelled,
/// keep prior state").
/// </summary>
public partial class ItemPickerViewModel : ObservableObject
{
    private readonly ISourceItemBrowser _browser;
    private readonly TenantConnection _source;
    private readonly Guid _sourceListId;
    private readonly ILogger? _logger;

    /// <summary>Default page size — large enough to feel snappy on small lists,
    /// small enough that a single hop on a 50k-item list doesn't look frozen.</summary>
    private const int PageSize = 200;

    /// <summary>Token returned by the previous BrowseAsync call. Null = no
    /// more pages, or no page loaded yet (use <see cref="_initialLoadDone"/>
    /// to disambiguate).</summary>
    private string? _continuationToken;
    private bool _initialLoadDone;

    /// <summary>Cancels in-flight load when the user retypes in the search box.</summary>
    private CancellationTokenSource? _loadCts;

    /// <summary>
    /// Authoritative set of currently-selected IDs. Survives <c>Items.Clear</c>
    /// (search reload) and pagination — without this, ticking 5 rows then
    /// typing in the search box loses all 5 ticks because the rows are gone.
    /// Pre-seeded from the caller's "already selected" set on Initialize and
    /// mutated by row IsSelected change events; <c>Accept</c> dumps it
    /// directly into <see cref="AcceptedIds"/>.
    /// </summary>
    private readonly HashSet<int> _selectedIds = [];

    public string ListTitle { get; }

    public ObservableCollection<ItemPickerRowViewModel> Items { get; } = [];

    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _hasMore;
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private string? _errorText;

    /// <summary>Live count of ticked rows. Bound to the dialog footer counter
    /// without needing per-row PropertyChanged plumbing on the VM side —
    /// <see cref="ItemPickerRowViewModel.OnIsSelectedChanged"/> calls
    /// <see cref="RefreshSelectedCount"/> via its parent reference.</summary>
    [ObservableProperty] private int _selectedCount;

    /// <summary>Result of the dialog. Null = user cancelled (caller should
    /// keep prior <c>SelectedItemIds</c>). Non-null = user clicked Valider;
    /// could be empty if they unticked everything.</summary>
    public IReadOnlyList<int>? AcceptedIds { get; private set; }

    /// <summary>Set by the View — invoked with <c>true</c> to confirm,
    /// <c>false</c> to cancel. The Window subscribes and calls Close().</summary>
    public Action<bool>? RequestClose { get; set; }

    public ItemPickerViewModel(
        ISourceItemBrowser browser,
        TenantConnection source,
        Guid sourceListId,
        string listTitle,
        ILogger? logger = null)
    {
        _browser = browser;
        _source = source;
        _sourceListId = sourceListId;
        _logger = logger;
        ListTitle = listTitle;
    }

    /// <summary>
    /// Pre-tick rows that the user already chose in a previous open of the
    /// dialog. The IDs are stored in <see cref="_selectedIds"/>; rows that
    /// land in subsequent pages get pre-ticked from the same set, and
    /// <see cref="Accept"/> returns the full set even if the user validates
    /// before scrolling to those rows. <see cref="SelectedCount"/> reflects
    /// the full set, not just visible rows.
    /// </summary>
    public void Initialize(IReadOnlyList<int>? alreadySelected)
    {
        _selectedIds.Clear();
        if (alreadySelected is { Count: > 0 })
        {
            foreach (var id in alreadySelected) _selectedIds.Add(id);
            SelectedCount = _selectedIds.Count;
        }
    }

    /// <summary>Kick off the first page load. Called by the Window once it's
    /// shown — doing it from the constructor would race the DataContext bind.</summary>
    [RelayCommand]
    public Task LoadFirstPageAsync() => ReloadAsync();

    /// <summary>Replace current rows with a fresh first page (used by the search
    /// box and explicit Reload). Cancels any in-flight load.</summary>
    private async Task ReloadAsync()
    {
        _loadCts?.Cancel();
        _loadCts = new CancellationTokenSource();
        var ct = _loadCts.Token;

        // Detach old rows so their PropertyChanged events don't keep firing
        // into our handler after we drop the references.
        foreach (var prev in Items) prev.PropertyChanged -= OnRowPropertyChanged;
        Items.Clear();
        // SelectedCount stays as-is — it tracks _selectedIds which spans
        // every page, not just the currently-visible rows. Reload after a
        // search must NOT zero the badge.
        _continuationToken = null;
        _initialLoadDone = false;
        ErrorText = null;
        StatusText = "Chargement…";
        IsLoading = true;
        try
        {
            var page = await _browser.BrowseAsync(
                _source,
                _sourceListId,
                string.IsNullOrWhiteSpace(SearchText) ? null : SearchText.Trim(),
                continuationToken: null,
                pageSize: PageSize,
                cancellationToken: ct).ConfigureAwait(true);
            AppendPage(page);
            _initialLoadDone = true;
            UpdateStatus();
        }
        catch (OperationCanceledException)
        {
            // Superseded by another reload — leave the new flow to update UI.
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Item picker initial load failed");
            ErrorText = "Échec du chargement : " + ex.Message;
            StatusText = "";
        }
        finally
        {
            if (!ct.IsCancellationRequested)
            {
                IsLoading = false;
            }
        }
    }

    [RelayCommand]
    private async Task LoadMoreAsync()
    {
        if (!HasMore || IsLoading) return;
        var ct = _loadCts?.Token ?? CancellationToken.None;
        IsLoading = true;
        try
        {
            var page = await _browser.BrowseAsync(
                _source,
                _sourceListId,
                searchText: null, // continuation token already encodes filter
                continuationToken: _continuationToken,
                pageSize: PageSize,
                cancellationToken: ct).ConfigureAwait(true);
            AppendPage(page);
            UpdateStatus();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Item picker load-more failed");
            ErrorText = "Échec du chargement : " + ex.Message;
        }
        finally
        {
            IsLoading = false;
        }
    }

    private void AppendPage(SourceItemPage page)
    {
        foreach (var src in page.Items)
        {
            var row = new ItemPickerRowViewModel
            {
                Id = src.Id,
                Title = string.IsNullOrEmpty(src.Title) ? $"(item #{src.Id})" : src.Title,
                Modified = src.Modified,
                EditorName = src.EditorName,
            };
            // Pre-tick if this ID is in the persistent selection set —
            // catches both "reopened with prior selection" and "ticked
            // earlier, then reloaded after a search".
            if (_selectedIds.Contains(src.Id))
            {
                row.IsSelected = true;
            }
            row.PropertyChanged += OnRowPropertyChanged;
            Items.Add(row);
        }
        _continuationToken = page.ContinuationToken;
        HasMore = !string.IsNullOrEmpty(page.ContinuationToken);
        // Don't recompute from Items — the badge tracks _selectedIds which
        // can include rows not in the current view (other search filter,
        // not yet paginated, …).
        SelectedCount = _selectedIds.Count;
    }

    private void OnRowPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ItemPickerRowViewModel.IsSelected)) return;
        if (sender is not ItemPickerRowViewModel row) return;
        if (row.IsSelected) _selectedIds.Add(row.Id);
        else _selectedIds.Remove(row.Id);
        SelectedCount = _selectedIds.Count;
    }

    private void UpdateStatus()
    {
        var loaded = Items.Count;
        StatusText = HasMore
            ? $"{loaded} chargés (plus à charger)"
            : $"{loaded} item{(loaded > 1 ? "s" : "")}";
    }

    /// <summary>
    /// Debounce search input. Avoids hammering the SP REST endpoint while
    /// the user is still typing. 350 ms is the same delay JobHistoryView
    /// uses for its filter box, so the perceived latency stays consistent.
    /// </summary>
    partial void OnSearchTextChanged(string value)
    {
        if (!_initialLoadDone) return;
        _ = DebouncedReloadAsync(value);
    }

    private async Task DebouncedReloadAsync(string snapshot)
    {
        try
        {
            await Task.Delay(350).ConfigureAwait(true);
            // If the user typed again, the new snapshot will differ — bail
            // and let the latest call drive the actual reload.
            if (!string.Equals(snapshot, SearchText, StringComparison.Ordinal)) return;
            await ReloadAsync().ConfigureAwait(true);
        }
        catch (OperationCanceledException) { }
    }

    [RelayCommand]
    private void SelectAllVisible()
    {
        // Only ticks currently-visible rows by design — the button label
        // says "(visible)" so the user doesn't expect a global ALL across
        // thousands of unloaded items.
        foreach (var r in Items) r.IsSelected = true;
    }

    [RelayCommand]
    private void DeselectAll()
    {
        // Global deselect — clears persistent set too, otherwise a row
        // outside the current view would survive the bulk uncheck and the
        // badge would stay > 0.
        _selectedIds.Clear();
        foreach (var r in Items) r.IsSelected = false;
        SelectedCount = 0;
    }

    [RelayCommand]
    private void Accept()
    {
        AcceptedIds = [.. _selectedIds];
        RequestClose?.Invoke(true);
    }

    [RelayCommand]
    private void Cancel()
    {
        AcceptedIds = null;
        RequestClose?.Invoke(false);
    }
}
