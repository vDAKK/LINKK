using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LINKK.Domain;
using LINKK.Workers.Governance.Crawl;
using LINKK.Workers.Governance.Scan;
using LINKK.Workers.Governance.Store;
using Microsoft.Extensions.Logging;

namespace LINKK.Desktop.ViewModels;

/// <summary>
/// Gouvernance tenant-scan screen. Shows the last snapshot's site/group counts
/// and lets the operator trigger a fresh crawl (SitesAndGroups scope).
/// Requires a source connection — tenant scan uses the source tenant's identity.
/// </summary>
public sealed partial class GovernanceViewModel : ViewModelBase
{
    private readonly IAuditScanService _scan;
    private readonly IAuditStore _store;
    private readonly ILogger<GovernanceViewModel> _logger;

    private TenantConnection? _source;

    [ObservableProperty] private int _siteCount;
    [ObservableProperty] private int _groupCount;
    [ObservableProperty] private string _lastScanLine = "—";
    [ObservableProperty] private bool _isWorking;
    [ObservableProperty] private double _percentComplete;
    [ObservableProperty] private string _currentPhase = "";
    [ObservableProperty] private bool _hasSource;
    [ObservableProperty] private bool _hasResult;

    public GovernanceViewModel(
        IAuditScanService scan,
        IAuditStore store,
        ILogger<GovernanceViewModel> logger)
    {
        _scan = scan;
        _store = store;
        _logger = logger;
    }

    public void UpdateConnections(TenantConnection? source, TenantConnection? target)
    {
        _source = source;
        HasSource = source is not null;
        RunScanCommand.NotifyCanExecuteChanged();

        // Reload the last snapshot for the new source tenant.
        if (source is not null)
        {
            _ = LoadLatestSnapshotAsync(source.TenantId);
        }
        else
        {
            HasResult = false;
            SiteCount = 0;
            GroupCount = 0;
            LastScanLine = "—";
        }
    }

    private bool CanScan() => !IsWorking && _source is not null;

    [RelayCommand(CanExecute = nameof(CanScan))]
    private async Task RunScanAsync()
    {
        if (_source is null)
        {
            return;
        }

        IsWorking = true;
        PercentComplete = 0;
        CurrentPhase = "Démarrage …";
        HasResult = false;

        var progress = new Progress<CrawlProgress>(p =>
        {
            CurrentPhase = string.IsNullOrEmpty(p.Current)
                ? p.Phase
                : $"{p.Phase} — {p.Current}";
            PercentComplete = p.Total is > 0
                ? (p.Done / (double)p.Total) * 100.0
                : 0; // indeterminate: keep at 0 until known
        });

        try
        {
            var scanId = await _scan
                .RunScanAsync(_source, AuditScanScope.SitesAndGroups, progress, CancellationToken.None)
                .ConfigureAwait(true);

            _logger.LogInformation("Tenant scan completed, id={ScanId}", scanId);

            await LoadLatestSnapshotAsync(_source.TenantId).ConfigureAwait(true);
        }
        catch (InvalidOperationException ex)
        {
            // Expected when broker is not deployed or admin consent is missing.
            _logger.LogWarning(ex, "Tenant scan pre-condition not met");
            ToastBus.Show(ex.Message, ToastType.Error);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Tenant scan failed");
            ToastBus.Show($"Échec du scan : {ex.Message}", ToastType.Error);
        }
        finally
        {
            IsWorking = false;
            PercentComplete = 100;
            CurrentPhase = "";
        }
    }

    private async Task LoadLatestSnapshotAsync(Guid tenantId)
    {
        try
        {
            var record = await _store
                .GetLatestScanAsync(tenantId, CancellationToken.None)
                .ConfigureAwait(true);

            if (record is null)
            {
                HasResult = false;
                SiteCount = 0;
                GroupCount = 0;
                LastScanLine = "Aucun scan disponible pour ce tenant.";
                return;
            }

            SiteCount = record.SiteCount;
            GroupCount = record.GroupCount;

            var when = record.CompletedAt ?? record.StartedAt;
            var status = record.Status == "Completed" ? "Terminé" : record.Status;
            LastScanLine = $"{when:dd/MM/yyyy HH:mm} · {status}";
            HasResult = true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load latest governance snapshot");
            HasResult = false;
            LastScanLine = "—";
        }
    }

    partial void OnIsWorkingChanged(bool value) => RunScanCommand.NotifyCanExecuteChanged();
}
