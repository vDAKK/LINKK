using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LINKK.Domain;
using LINKK.Workers.Discovery.Assessment;
using Microsoft.Extensions.Logging;

namespace LINKK.Desktop.ViewModels;

/// <summary>
/// Whole-site migrability dashboard. Discovers + assesses the connected source
/// site and shows a score, volumétrie, and findings. Advisory only.
/// </summary>
public sealed partial class AuditViewModel : ViewModelBase
{
    private readonly IMigrabilityAuditService _audit;
    private readonly ILogger<AuditViewModel> _logger;

    private TenantConnection? _source;

    [ObservableProperty] private int _score;
    [ObservableProperty] private string _scoreBand = "—";

    /// <summary>True when the score band is "Bon" (score ≥ 80).</summary>
    public bool ScoreIsGood => ScoreBand == "Bon";

    /// <summary>True when the score band is "À surveiller" (50–79).</summary>
    public bool ScoreIsWarn => ScoreBand == "À surveiller";

    /// <summary>True when the score band is "À traiter" (&lt; 50).</summary>
    public bool ScoreIsDanger => ScoreBand == "À traiter";
    [ObservableProperty] private string _volumetrieLine = "";
    [ObservableProperty] private string _attentionLine = "";
    [ObservableProperty] private bool _isWorking;
    [ObservableProperty] private double _percentComplete;
    [ObservableProperty] private string _currentList = "";
    [ObservableProperty] private bool _hasSource;
    [ObservableProperty] private bool _hasResult;
    [ObservableProperty] private bool _hasBlocking;

    public ObservableCollection<AssessmentFinding> Findings { get; } = [];

    public AuditViewModel(IMigrabilityAuditService audit, ILogger<AuditViewModel> logger)
    {
        _audit = audit;
        _logger = logger;
    }

    public void UpdateConnections(TenantConnection? source, TenantConnection? target)
    {
        _source = source;
        HasSource = source is not null;
        RunAuditCommand.NotifyCanExecuteChanged();
    }

    private bool CanRunAudit() => !IsWorking && _source is not null;

    [RelayCommand(CanExecute = nameof(CanRunAudit))]
    private async Task RunAuditAsync()
    {
        if (_source is null)
        {
            return;
        }

        IsWorking = true;
        PercentComplete = 0;
        HasResult = false;
        HasBlocking = false;
        Findings.Clear();

        var progress = new Progress<AssessmentProgress>(p =>
        {
            CurrentList = p.CurrentList;
            PercentComplete = p.TotalLists > 0 ? (p.CurrentIndex / (double)p.TotalLists) * 100.0 : 0;
        });

        try
        {
            var report = await _audit.AuditSiteAsync(_source, progress, CancellationToken.None).ConfigureAwait(true);

            Score = report.Score;
            ScoreBand = report.Score >= 80 ? "Bon" : report.Score >= 50 ? "À surveiller" : "À traiter";
            var size = FormatBytes(report.TotalBytes, report.SizeSampled);
            VolumetrieLine = $"{report.ItemsScanned} items · {report.ListsTotal} listes · {size}";
            AttentionLine = $"{report.Warnings + report.Blocking} point(s) — dont {report.Blocking} bloquant(s)";
            HasBlocking = report.Blocking > 0;

            foreach (var f in report.Findings
                         .OrderBy(x => (int)x.Severity)
                         .ThenBy(x => x.Category)
                         .ThenBy(x => x.ListTitle))
            {
                Findings.Add(f);
            }
            HasResult = true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Migrability audit failed");
            ToastBus.Show($"Échec de l'audit : {ex.Message}", ToastType.Error);
        }
        finally
        {
            IsWorking = false;
            PercentComplete = 100;
        }
    }

    partial void OnScoreBandChanged(string value)
    {
        OnPropertyChanged(nameof(ScoreIsGood));
        OnPropertyChanged(nameof(ScoreIsWarn));
        OnPropertyChanged(nameof(ScoreIsDanger));
    }

    partial void OnIsWorkingChanged(bool value) => RunAuditCommand.NotifyCanExecuteChanged();

    private static string FormatBytes(long bytes, bool sampled)
    {
        string[] units = ["o", "Ko", "Mo", "Go", "To"];
        double size = bytes;
        int unit = 0;
        while (size >= 1024 && unit < units.Length - 1)
        {
            size /= 1024;
            unit++;
        }
        var prefix = sampled ? "~" : "";
        return $"{prefix}{size:0.#} {units[unit]}";
    }
}
