using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LINKK.Domain;
using LINKK.Workers.Discovery;
using LINKK.Workers.Discovery.Assessment;
using Microsoft.Extensions.Logging;

namespace LINKK.Desktop.ViewModels;

public partial class AssessmentViewModel : ViewModelBase
{
    private readonly IAssessmentService _service;
    private readonly ILogger<AssessmentViewModel> _logger;

    private TenantConnection? _source;
    private IReadOnlyList<DiscoveredItem> _scopedLists = [];

    [ObservableProperty] private string _scopeSummary = "(aucune liste sélectionnée — sélectionne dans Migration d'abord)";
    [ObservableProperty] private string _statsLine = "";
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private bool _isWorking;
    [ObservableProperty] private double _percentComplete;
    [ObservableProperty] private string _currentList = "";

    public ObservableCollection<AssessmentFinding> Findings { get; } = [];

    public AssessmentViewModel(IAssessmentService service, ILogger<AssessmentViewModel> logger)
    {
        _service = service;
        _logger = logger;
    }

    public void UpdateConnections(TenantConnection? source, TenantConnection? target)
    {
        _source = source;
    }

    public void SetScope(IReadOnlyList<DiscoveredItem> scopedLists)
    {
        _scopedLists = scopedLists;
        ScopeSummary = scopedLists.Count switch
        {
            0 => "(aucune liste sélectionnée — sélectionne dans Migration d'abord)",
            1 => $"1 liste à analyser : {scopedLists[0].Title}",
            _ => $"{scopedLists.Count} listes à analyser : " + string.Join(", ", scopedLists.Take(5).Select(l => l.Title)) + (scopedLists.Count > 5 ? ", …" : ""),
        };
        ScanCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanScan))]
    public async Task ScanAsync()
    {
        if (_source is null || _scopedLists.Count == 0)
        {
            return;
        }

        IsWorking = true;
        PercentComplete = 0;
        Status = "Analyse en cours …";
        Findings.Clear();
        StatsLine = "";

        var ids = _scopedLists.Select(l => l.ListId!.Value).ToList();
        var progress = new Progress<AssessmentProgress>(p =>
        {
            CurrentList = p.CurrentList;
            PercentComplete = p.TotalLists > 0 ? (p.CurrentIndex / (double)p.TotalLists) * 100.0 : 0;
        });

        try
        {
            var report = await _service.ScanAsync(_source, ids, progress, CancellationToken.None).ConfigureAwait(true);

            foreach (var f in report.Findings.OrderBy(x => (int)x.Severity).ThenBy(x => x.Category).ThenBy(x => x.ListTitle))
            {
                Findings.Add(f);
            }

            int errors = report.CountBySeverity(AssessmentSeverity.Error);
            int warnings = report.CountBySeverity(AssessmentSeverity.Warning);
            int infos = report.CountBySeverity(AssessmentSeverity.Info);
            StatsLine = $"{report.ListsScanned} listes, {report.ItemsScanned} items scannés en {report.Duration:g} — Erreurs: {errors}, Avertissements: {warnings}, Infos: {infos}";
            Status = errors > 0
                ? "Erreurs détectées : revoir le périmètre avant migration."
                : warnings > 0
                    ? "Avertissements présents : la migration fonctionnera mais certaines données seront dégradées."
                    : "Aucun problème bloquant détecté.";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Assessment scan failed");
            Status = $"Échec de l'analyse : {ex.Message}";
        }
        finally
        {
            IsWorking = false;
            PercentComplete = 100;
        }
    }

    private bool CanScan() => !IsWorking && _source is not null && _scopedLists.Count > 0;

    partial void OnIsWorkingChanged(bool value) => ScanCommand.NotifyCanExecuteChanged();
}
