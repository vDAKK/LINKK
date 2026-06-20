using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LINKK.Application.Audit;
using LINKK.Domain;

namespace LINKK.Desktop.ViewModels;

/// <summary>
/// ViewModel for the "Journal d'audit" page (Pilotage group).
/// Surfaces the immutable audit event chain with header KPIs, type / outcome /
/// text filters, day-grouped rows, a per-event detail panel (hash chain,
/// paths, counts, exception) and CSV / JSON / signed-JSON export.
/// </summary>
public sealed partial class AuditTrailViewModel : ViewModelBase
{
    private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");

    private readonly IAuditTrail _audit;
    private readonly List<AuditEventRow> _allEvents = [];

    /// <summary>
    /// Callback wired by the view to invoke Avalonia's StorageProvider
    /// (SaveFilePickerAsync) without importing Avalonia from the VM.
    /// Receives (suggestedName, content) and handles the OS dialog + write.
    /// </summary>
    public Func<string, byte[], Task>? SaveFileCallback { get; set; }

    public AuditTrailViewModel(IAuditTrail audit) => _audit = audit;

    /// <summary>Day-grouped, filtered rows bound by the timeline list.</summary>
    public ObservableCollection<AuditDayGroup> Groups { get; } = [];

    /// <summary>Distinct event types present in the trail, plus an "all" sentinel.</summary>
    public ObservableCollection<string> TypeFilters { get; } = [];

    public ObservableCollection<string> OutcomeFilters { get; } =
        [AllSentinel, "Success", "Failure", "Skipped", "Info"];

    private const string AllSentinel = "— Tous —";

    [ObservableProperty] private string _chainStatus = "—";
    [ObservableProperty] private bool _chainIntact;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private string _filterText = "";
    [ObservableProperty] private string _selectedTypeFilter = AllSentinel;
    [ObservableProperty] private string _selectedOutcomeFilter = AllSentinel;

    [ObservableProperty] private int _totalEvents;
    [ObservableProperty] private int _successCount;
    [ObservableProperty] private int _failureCount;
    [ObservableProperty] private int _skippedCount;
    [ObservableProperty] private string _lastActivity = "—";
    [ObservableProperty] private int _matchCount;

    [ObservableProperty] private AuditEventRow? _selectedEvent;

    /// <summary>True when the store holds zero events (vs. zero matches for a filter).</summary>
    public bool IsTrailEmpty => _allEvents.Count == 0;

    /// <summary>True when filters exclude every row but the trail is non-empty.</summary>
    public bool HasNoMatches => _allEvents.Count > 0 && MatchCount == 0;

    public bool HasSelection => SelectedEvent is not null;

    partial void OnFilterTextChanged(string value) => ApplyFilter();
    partial void OnSelectedTypeFilterChanged(string value) => ApplyFilter();
    partial void OnSelectedOutcomeFilterChanged(string value) => ApplyFilter();
    partial void OnSelectedEventChanged(AuditEventRow? value) => OnPropertyChanged(nameof(HasSelection));
    partial void OnMatchCountChanged(int value) => OnPropertyChanged(nameof(HasNoMatches));

    public async Task LoadAsync()
    {
        IsLoading = true;
        try
        {
            var rows = await _audit.QueryAsync(new AuditQuery { Take = 2000 }, default).ConfigureAwait(true);
            _allEvents.Clear();
            foreach (var e in rows)
                _allEvents.Add(new AuditEventRow(e));

            RebuildTypeFilters();
            ComputeStats();
            ApplyFilter();
            OnPropertyChanged(nameof(IsTrailEmpty));
            await VerifyAsync().ConfigureAwait(true);
        }
        catch (Exception)
        {
            ToastBus.Show("Échec du chargement du journal d'audit.", ToastType.Error);
        }
        finally
        {
            IsLoading = false;
        }
    }

    private void RebuildTypeFilters()
    {
        var current = SelectedTypeFilter;
        TypeFilters.Clear();
        TypeFilters.Add(AllSentinel);
        foreach (var t in _allEvents.Select(e => e.Type).Distinct().OrderBy(t => t))
            TypeFilters.Add(t);
        SelectedTypeFilter = TypeFilters.Contains(current) ? current : AllSentinel;
    }

    private void ComputeStats()
    {
        TotalEvents = _allEvents.Count;
        SuccessCount = _allEvents.Count(e => e.IsSuccess);
        FailureCount = _allEvents.Count(e => e.IsFailure);
        SkippedCount = _allEvents.Count(e => e.IsSkipped);
        LastActivity = _allEvents.Count == 0
            ? "—"
            : _allEvents.Max(e => e.Timestamp).ToLocalTime().ToString("dd/MM/yyyy HH:mm", Fr);
    }

    private void ApplyFilter()
    {
        var query = (FilterText ?? "").Trim();
        var typeF = SelectedTypeFilter;
        var outcomeF = SelectedOutcomeFilter;

        bool Match(AuditEventRow r)
        {
            if (typeF != AllSentinel && r.Type != typeF) return false;
            if (outcomeF != AllSentinel && r.Outcome != outcomeF) return false;
            if (query.Length == 0) return true;
            return r.Type.Contains(query, StringComparison.OrdinalIgnoreCase)
                || r.Outcome.Contains(query, StringComparison.OrdinalIgnoreCase)
                || r.Message.Contains(query, StringComparison.OrdinalIgnoreCase)
                || (r.SourcePath?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
                || (r.TargetPath?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false);
        }

        var matched = _allEvents.Where(Match)
            .OrderByDescending(e => e.Seq)
            .ToList();
        MatchCount = matched.Count;

        Groups.Clear();
        foreach (var g in matched
                     .GroupBy(e => e.Timestamp.ToLocalTime().Date)
                     .OrderByDescending(g => g.Key))
        {
            Groups.Add(new AuditDayGroup(DayLabel(g.Key), g.ToList()));
        }

        // Keep the selection valid; drop the detail panel if it filtered out.
        if (SelectedEvent is { } sel && !matched.Contains(sel))
            SelectEvent(null);
    }

    private static string DayLabel(DateTime localDate)
    {
        var today = DateTimeOffset.Now.LocalDateTime.Date;
        if (localDate == today) return "Aujourd'hui";
        if (localDate == today.AddDays(-1)) return "Hier";
        return localDate.ToString("dddd d MMMM yyyy", Fr);
    }

    [RelayCommand]
    private void SelectEvent(AuditEventRow? row)
    {
        if (SelectedEvent is { } prev) prev.IsSelected = false;
        SelectedEvent = row;
        if (row is not null) row.IsSelected = true;
    }

    [RelayCommand]
    private void ClearFilters()
    {
        FilterText = "";
        SelectedTypeFilter = AllSentinel;
        SelectedOutcomeFilter = AllSentinel;
    }

    [RelayCommand]
    private async Task VerifyAsync()
    {
        try
        {
            var v = await _audit.VerifyAsync(default).ConfigureAwait(true);
            ChainIntact = v.Intact;
            ChainStatus = v.Intact
                ? $"Chaîne intègre · {v.Count} événements"
                : $"Altération détectée au #{v.FirstBrokenSeq}";
        }
        catch (Exception)
        {
            ToastBus.Show("Échec de la vérification d'intégrité.", ToastType.Error);
        }
    }

    [RelayCommand]
    private Task ExportCsvAsync() => ExportAsync(ExportFormat.Csv, signed: false);

    [RelayCommand]
    private Task ExportJsonAsync() => ExportAsync(ExportFormat.Json, signed: false);

    [RelayCommand]
    private Task ExportSignedAsync() => ExportAsync(ExportFormat.Json, signed: true);

    private async Task ExportAsync(ExportFormat fmt, bool signed)
    {
        try
        {
            var export = await _audit.ExportAsync(new AuditQuery { Take = int.MaxValue }, fmt, signed, default)
                .ConfigureAwait(true);

            if (signed && !export.Signed)
                ToastBus.Show("Broker injoignable — export non signé.", ToastType.Warning);

            if (SaveFileCallback is { } save)
                await save(export.SuggestedFileName, export.Content).ConfigureAwait(true);
            else
                ToastBus.Show("Impossible d'ouvrir la boîte de dialogue de sauvegarde.", ToastType.Error);
        }
        catch (Exception)
        {
            ToastBus.Show("Échec de l'export du journal d'audit.", ToastType.Error);
        }
    }
}

/// <summary>A day's worth of audit rows, newest day first.</summary>
public sealed record AuditDayGroup(string DateLabel, IReadOnlyList<AuditEventRow> Rows)
{
    public int Count => Rows.Count;
}

/// <summary>
/// Display projection of a single <see cref="AuditEvent"/>. Observable so the
/// timeline can highlight the selected row without rebuilding the collection.
/// </summary>
public sealed partial class AuditEventRow : ObservableObject
{
    private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");

    public AuditEventRow(AuditEvent e)
    {
        Seq = e.Seq;
        Timestamp = e.Timestamp;
        Type = e.Type.ToString();
        Outcome = e.Outcome.ToString();
        Message = e.Message;
        Kind = e.Kind?.ToString();
        SourcePath = e.SourcePath;
        TargetPath = e.TargetPath;
        Exception = e.Exception;
        CountsJson = e.CountsJson;
        Actor = e.Actor;
        JobId = e.JobId;
        PrevHash = e.PrevHash;
        Hash = e.Hash;
    }

    public long Seq { get; }
    public DateTimeOffset Timestamp { get; }
    public string Type { get; }
    public string Outcome { get; }
    public string Message { get; }
    public string? Kind { get; }
    public string? SourcePath { get; }
    public string? TargetPath { get; }
    public string? Exception { get; }
    public string? CountsJson { get; }
    public string Actor { get; }
    public Guid? JobId { get; }
    public string PrevHash { get; }
    public string Hash { get; }

    [ObservableProperty] private bool _isSelected;

    public string TimeShort => Timestamp.ToLocalTime().ToString("HH:mm:ss", Fr);
    public string TypeLabel => Type switch
    {
        "JobStarted" => "Job démarré",
        "JobCompleted" => "Job terminé",
        "JobFailed" => "Job échoué",
        "JobPaused" => "Job en pause",
        "JobCancelled" => "Job annulé",
        "ArtifactMigrated" => "Élément migré",
        "ArtifactSkipped" => "Élément ignoré",
        "ArtifactFailed" => "Élément échoué",
        "PhaseSummary" => "Résumé de phase",
        _ => Type,
    };

    public bool IsSuccess => Outcome == "Success";
    public bool IsFailure => Outcome is "Failure";
    public bool IsSkipped => Outcome == "Skipped";
    public bool IsInfo => Outcome == "Info";

    public bool HasException => !string.IsNullOrWhiteSpace(Exception);
    public bool HasSource => !string.IsNullOrWhiteSpace(SourcePath);
    public bool HasTarget => !string.IsNullOrWhiteSpace(TargetPath);
    public bool HasCounts => !string.IsNullOrWhiteSpace(CountsJson);
    public bool HasJob => JobId is not null;

    public string JobShort => JobId?.ToString("N")[..8] ?? "—";
    public string HashShort => Hash.Length > 16 ? Hash[..16] + "…" : Hash;
    public string TimestampFull => Timestamp.ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss", Fr);
}
