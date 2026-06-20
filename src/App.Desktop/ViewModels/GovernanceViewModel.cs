using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LINKK.Domain;
using LINKK.Workers.Governance.Crawl;
using LINKK.Workers.Governance.Inventory;
using LINKK.Workers.Governance.Scan;
using LINKK.Workers.Governance.Store;
using Microsoft.Extensions.Logging;

namespace LINKK.Desktop.ViewModels;

/// <summary>
/// Display row for a single SharePoint site in the inventory table.
/// Keeps all formatting in the (Avalonia-agnostic, testable) VM.
/// </summary>
public sealed record SiteRow(
    string Title,
    string Template,
    string StorageText,
    string CreatedText,
    string TeamsText);

/// <summary>
/// Display row for a single M365 group in the inventory table.
/// </summary>
public sealed record GroupRow(
    string Name,
    string GroupType,
    string Visibility,
    string MembersText,
    string OwnersText,
    string CreatedText);

/// <summary>
/// Gouvernance tenant-scan screen. Shows the last snapshot's site/group counts
/// and lets the operator trigger a fresh crawl (SitesAndGroups scope).
/// Requires a source connection — tenant scan uses the source tenant's identity.
/// </summary>
public sealed partial class GovernanceViewModel : ViewModelBase
{
    private readonly IAuditScanService _scan;
    private readonly IAuditStore _store;
    private readonly IInventoryReadService _inventory;
    private readonly ILogger<GovernanceViewModel> _logger;

    private TenantConnection? _source;

    // Raw lists kept for re-filtering without re-loading from disk.
    private IReadOnlyList<AuditSite> _allSites = [];
    private IReadOnlyList<AuditGroup> _allGroups = [];

    [ObservableProperty] private int _siteCount;
    [ObservableProperty] private int _groupCount;
    [ObservableProperty] private string _lastScanLine = "—";
    [ObservableProperty] private bool _isWorking;
    [ObservableProperty] private double _percentComplete;
    [ObservableProperty] private string _currentPhase = "";
    [ObservableProperty] private bool _hasSource;
    [ObservableProperty] private bool _hasResult;
    [ObservableProperty] private bool _hasInventory;

    // Summary card values (populated from InventorySummary after a load).
    [ObservableProperty] private int _siteCountValue;
    [ObservableProperty] private int _groupCountValue;
    [ObservableProperty] private string _storageText = "—";
    [ObservableProperty] private int _teamsCountValue;

    // Filter strings — partial methods re-apply filters on change.
    [ObservableProperty] private string _siteFilter = "";
    [ObservableProperty] private string _groupFilter = "";

    /// <summary>Filtered site rows displayed in the Sites table.</summary>
    public ObservableCollection<SiteRow> Sites { get; } = [];

    /// <summary>Filtered group rows displayed in the Groups table.</summary>
    public ObservableCollection<GroupRow> Groups { get; } = [];

    public GovernanceViewModel(
        IAuditScanService scan,
        IAuditStore store,
        IInventoryReadService inventory,
        ILogger<GovernanceViewModel> logger)
    {
        _scan = scan;
        _store = store;
        _inventory = inventory;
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
            HasInventory = false;
            SiteCount = 0;
            GroupCount = 0;
            SiteCountValue = 0;
            GroupCountValue = 0;
            StorageText = "—";
            TeamsCountValue = 0;
            LastScanLine = "—";
            _allSites = [];
            _allGroups = [];
            Sites.Clear();
            Groups.Clear();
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
                HasInventory = false;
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

            // Load the full inventory snapshot (sites + groups + summary).
            var report = await _inventory
                .GetLatestInventoryAsync(tenantId, CancellationToken.None)
                .ConfigureAwait(true);

            HasInventory = report.ScanId is not null;

            if (HasInventory)
            {
                var summary = report.Summary;
                SiteCountValue = summary.SiteCount;
                GroupCountValue = summary.GroupCount;
                StorageText = FormatBytes(summary.TotalStorageBytes);
                TeamsCountValue = summary.TeamsConnectedCount;

                _allSites = report.Sites;
                _allGroups = report.Groups;

                ApplySiteFilter(SiteFilter);
                ApplyGroupFilter(GroupFilter);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load latest governance snapshot");
            HasResult = false;
            HasInventory = false;
            LastScanLine = "—";
        }
    }

    // Called by CommunityToolkit.Mvvm source-generated setter when SiteFilter changes.
    partial void OnSiteFilterChanged(string value) => ApplySiteFilter(value);

    // Called by CommunityToolkit.Mvvm source-generated setter when GroupFilter changes.
    partial void OnGroupFilterChanged(string value) => ApplyGroupFilter(value);

    partial void OnIsWorkingChanged(bool value) => RunScanCommand.NotifyCanExecuteChanged();

    private void ApplySiteFilter(string filter)
    {
        var filtered = InventoryAggregates.FilterSites(_allSites, filter);
        Sites.Clear();
        foreach (var s in filtered)
        {
            Sites.Add(new SiteRow(
                Title: s.Title,
                Template: s.Template ?? "—",
                StorageText: s.StorageUsedBytes.HasValue
                    ? FormatBytes(s.StorageUsedBytes.Value)
                    : "—",
                CreatedText: s.CreatedAt.HasValue
                    ? s.CreatedAt.Value.ToString("dd/MM/yyyy")
                    : "—",
                TeamsText: s.IsTeamsConnected ? "Oui" : "Non"));
        }
    }

    private void ApplyGroupFilter(string filter)
    {
        var filtered = InventoryAggregates.FilterGroups(_allGroups, filter);
        Groups.Clear();
        foreach (var g in filtered)
        {
            Groups.Add(new GroupRow(
                Name: g.DisplayName,
                GroupType: g.GroupType,
                Visibility: g.Visibility ?? "—",
                MembersText: g.MemberCount.HasValue ? g.MemberCount.Value.ToString() : "—",
                OwnersText: g.OwnerCount.HasValue ? g.OwnerCount.Value.ToString() : "—",
                CreatedText: g.CreatedAt.HasValue
                    ? g.CreatedAt.Value.ToString("dd/MM/yyyy")
                    : "—"));
        }
    }

    /// <summary>Formats a byte count as a human-readable string (o/Ko/Mo/Go/To).</summary>
    private static string FormatBytes(long bytes)
    {
        string[] units = ["o", "Ko", "Mo", "Go", "To"];
        double size = bytes;
        int unit = 0;
        while (size >= 1024 && unit < units.Length - 1)
        {
            size /= 1024;
            unit++;
        }
        return $"{size:0.#} {units[unit]}";
    }
}
