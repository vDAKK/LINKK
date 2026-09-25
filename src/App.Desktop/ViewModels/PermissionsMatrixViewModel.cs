using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LINKK.Domain;
using LINKK.Workers.Permissions.Matrix;
using Microsoft.Extensions.Logging;

namespace LINKK.Desktop.ViewModels;

/// <summary>
/// Matrice des permissions — who has access to what, across the source site.
///
/// Read-only by design. It answers a governance question ("who can see this
/// library?", "where has someone broken inheritance?") that the migration flow
/// can only answer indirectly, and it never writes to SharePoint.
///
/// The heavy lifting is split: the scan lives in
/// <see cref="IPermissionsMatrixService"/>, the pivot in
/// <see cref="MatrixBuilder"/>. This class owns only what the screen needs.
/// </summary>
public sealed partial class PermissionsMatrixViewModel : ViewModelBase
{
    private readonly IPermissionsMatrixService _matrix;
    private readonly IPermissionsEditService _edit;
    private readonly ILogger<PermissionsMatrixViewModel> _logger;

    /// <summary>Objects that still inherit, from the last scan. The planner
    /// needs it to know when a break has to be inserted.</summary>
    private IReadOnlyList<string> _inheritingKeys = [];

    private TenantConnection? _source;
    private CancellationTokenSource? _cts;

    /// <summary>Full pivot, kept so the filter can re-derive without re-scanning.</summary>
    private PermissionsMatrixView? _full;

    public PermissionsMatrixViewModel(
        IPermissionsMatrixService matrix,
        IPermissionsEditService edit,
        ILogger<PermissionsMatrixViewModel> logger)
    {
        _matrix = matrix;
        _edit = edit;
        _logger = logger;
    }

    // ── Scan options ────────────────────────────────────────────────────────

    [ObservableProperty] private bool _includeLists = true;

    /// <summary>
    /// Off by default: a library where everything was shared individually turns
    /// this into thousands of reads and a matrix nobody can read.
    /// </summary>
    [ObservableProperty] private bool _includeItemLevel;

    /// <summary>
    /// On by default. Hiding inherited access makes the screen answer "where
    /// has inheritance been broken?" instead of "who has access?" — both are
    /// useful, so it is a toggle rather than a decision baked in.
    /// </summary>
    [ObservableProperty] private bool _includeInherited = true;

    /// <summary>
    /// Resolve SharePoint group membership into per-user rows. On by default:
    /// a matrix that only lists groups does not answer "can Alice see this?".
    /// </summary>
    [ObservableProperty] private bool _expandGroups = true;

    /// <summary>
    /// Show only principals holding at least one access granted on the object
    /// itself. This is the governance question: where has inheritance been
    /// broken, and for whom.
    /// </summary>
    [ObservableProperty] private bool _onlyDirectAccess;

    // ── State ───────────────────────────────────────────────────────────────

    [ObservableProperty] private bool _hasSource;
    [ObservableProperty] private bool _isScanning;
    [ObservableProperty] private bool _hasResult;
    [ObservableProperty] private double _percentComplete;
    [ObservableProperty] private string _currentObject = "";
    [ObservableProperty] private string _summaryLine = "";
    [ObservableProperty] private string _sourceLabel = "—";

    /// <summary>Free-text filter on principal display name or login.</summary>
    [ObservableProperty] private string _filterText = "";

    public ObservableCollection<MatrixObject> Objects { get; } = [];
    public ObservableCollection<MatrixRowVm> Rows { get; } = [];
    public ObservableCollection<string> Warnings { get; } = [];

    public bool HasWarnings => Warnings.Count > 0;

    /// <summary>Set by the view so the VM stays Avalonia-agnostic.</summary>
    public Func<string, string, Task>? SaveFileCallback { get; set; }

    partial void OnFilterTextChanged(string value) => ApplyFilter();
    partial void OnOnlyDirectAccessChanged(bool value) => ApplyFilter();

    public void UpdateConnections(TenantConnection? source)
    {
        _source = source;
        HasSource = source is not null;
        SourceLabel = source is null ? "—" : source.SiteUrl.ToString();
        ScanCommand.NotifyCanExecuteChanged();
    }

    private bool CanScan() => HasSource && !IsScanning;

    [RelayCommand(CanExecute = nameof(CanScan))]
    public async Task ScanAsync()
    {
        if (_source is null)
        {
            return;
        }

        _cts = new CancellationTokenSource();
        IsScanning = true;
        HasResult = false;
        PercentComplete = 0;
        Warnings.Clear();
        Objects.Clear();
        Rows.Clear();

        var progress = new Progress<MatrixScanProgress>(p =>
        {
            CurrentObject = p.CurrentObject;
            PercentComplete = p.PercentComplete * 100.0;
        });

        try
        {
            var result = await _matrix.ScanAsync(
                _source,
                new PermissionsMatrixOptions
                {
                    IncludeLists = IncludeLists,
                    IncludeItemLevel = IncludeItemLevel,
                    IncludeInherited = IncludeInherited,
                    ExpandGroups = ExpandGroups,
                },
                progress,
                _cts.Token).ConfigureAwait(true);

            _inheritingKeys = result.InheritingObjectKeys;
            _full = MatrixBuilder.Build(result.Grants, result.GroupMembers, _inheritingKeys);
            ApplyFilter();

            // Offer the levels this site actually uses, custom ones included,
            // instead of a hard-coded list that would be wrong on half of them.
            AvailableRoles.Clear();
            foreach (var role in result.Grants
                         .SelectMany(g => g.Roles)
                         .Where(r => !string.Equals(r, "Limited Access", StringComparison.OrdinalIgnoreCase))
                         .Distinct(StringComparer.OrdinalIgnoreCase)
                         .OrderBy(r => r, StringComparer.OrdinalIgnoreCase))
            {
                AvailableRoles.Add(role);
            }
            Replan();

            foreach (var w in result.Warnings)
            {
                Warnings.Add(w);
            }

            SummaryLine =
                $"{_full.Rows.Count} principal(aux) · {_full.Objects.Count} objet(s) · " +
                $"{result.ObjectsWithUniquePermissions} avec permissions uniques · {result.Duration:mm\\:ss}";
            HasResult = true;
        }
        catch (OperationCanceledException)
        {
            SummaryLine = "Analyse annulée.";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Permissions matrix scan failed");
            SummaryLine = $"Échec de l'analyse : {ex.Message}";
            Warnings.Add(ex.Message);
        }
        finally
        {
            IsScanning = false;
            CurrentObject = "";
            _cts?.Dispose();
            _cts = null;
            OnPropertyChanged(nameof(HasWarnings));
            ScanCommand.NotifyCanExecuteChanged();
        }
    }

    [RelayCommand]
    private void Cancel() => _cts?.Cancel();

    /// <summary>
    /// Re-derives the visible rows from the full pivot. The columns never
    /// change: filtering principals must not silently drop an object, or the
    /// reader would think nobody has access to it.
    /// </summary>
    private void ApplyFilter()
    {
        if (_full is null)
        {
            return;
        }

        Objects.Clear();
        foreach (var o in _full.Objects)
        {
            Objects.Add(o);
        }

        IEnumerable<MatrixRow> rows = _full.Rows;

        if (OnlyDirectAccess)
        {
            rows = rows.Where(r => r.Cells.Any(c => c.IsDirectGrant));
        }

        var query = (FilterText ?? "").Trim();
        if (query.Length > 0)
        {
            rows = rows.Where(r =>
                r.Principal.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
                || r.Principal.Login.Contains(query, StringComparison.OrdinalIgnoreCase)
                || r.MemberOf.Any(g => g.Contains(query, StringComparison.OrdinalIgnoreCase)));
        }

        Rows.Clear();
        foreach (var r in rows)
        {
            // Wrapped so each cell carries a route back to these commands; a
            // ContextMenu cannot reach them through the visual tree.
            Rows.Add(new MatrixRowVm(r, this));
        }

        VisibleRowsLine = Rows.Count == _full.Rows.Count
            ? $"{Rows.Count} principal(aux)"
            : $"{Rows.Count} / {_full.Rows.Count} principal(aux)";
    }

    [ObservableProperty] private string _visibleRowsLine = "";

    private bool CanExport() => HasResult && _full is not null;

    [RelayCommand(CanExecute = nameof(CanExport))]
    private async Task ExportCsvAsync()
    {
        if (_full is null || SaveFileCallback is null)
        {
            return;
        }

        try
        {
            // The FULL matrix is exported, not the filtered view: an audit file
            // that silently omits the rows someone had typed away is worse than
            // no file.
            var csv = MatrixBuilder.ToCsv(_full);
            var name = $"permissions-{DateTime.Now:yyyyMMdd-HHmm}.csv";
            await SaveFileCallback(name, csv).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Permissions matrix export failed");
            Warnings.Add($"Export impossible : {ex.Message}");
            OnPropertyChanged(nameof(HasWarnings));
        }
    }

    partial void OnHasResultChanged(bool value) => ExportCsvCommand.NotifyCanExecuteChanged();
    partial void OnIsScanningChanged(bool value)
    {
        ScanCommand.NotifyCanExecuteChanged();
        ApplyChangesCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsApplyingChanged(bool value) => ApplyChangesCommand.NotifyCanExecuteChanged();
    partial void OnEditTargetChanged(MatrixCell? value) => OnPropertyChanged(nameof(IsEditing));

    /// <summary>Drives the inline role picker.</summary>
    public bool IsEditing => EditTarget is not null;
}
