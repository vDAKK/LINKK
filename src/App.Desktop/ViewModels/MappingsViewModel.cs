using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LINKK.Domain;
using LINKK.Workers.Discovery;
using LINKK.Workers.Identity;
using Microsoft.Extensions.Logging;

namespace LINKK.Desktop.ViewModels;

public partial class MappingsViewModel : ViewModelBase
{
    private readonly IMappingService _mappings;
    private readonly ILogger<MappingsViewModel> _logger;

    private TenantConnection? _source;
    private TenantConnection? _target;
    private Job? _activeJob;

    [ObservableProperty] private string _status = "Sélectionne une liste source dans Migration puis Pré-scanner les principals.";
    [ObservableProperty] private bool _isWorking;
    [ObservableProperty] private DiscoveredItem? _scopedList;
    [ObservableProperty] private string _filterText = "";

    public ObservableCollection<MappingRowViewModel> Items { get; } = [];

    public MappingsViewModel(IMappingService mappings, ILogger<MappingsViewModel> logger)
    {
        _mappings = mappings;
        _logger = logger;
    }

    public void UpdateConnections(TenantConnection? source, TenantConnection? target)
    {
        _source = source;
        _target = target;
    }

    /// <summary>
    /// Called by MigrationViewModel when the user picks a source list — primes this VM
    /// with the list to scan and the "active" job (created if a migration hasn't started).
    /// </summary>
    public void SetScope(Job activeJob, DiscoveredItem? scopedList)
    {
        _activeJob = activeJob;
        ScopedList = scopedList;
        Status = scopedList is null
            ? "Sélectionne une liste source dans Migration."
            : $"Job {_activeJob.Id:N} — liste '{scopedList.Title}'. Clique sur 'Pré-scanner' puis 'Auto-résoudre'.";
        _ = ReloadAsync();
    }

    [RelayCommand(CanExecute = nameof(CanScan))]
    public async Task ScanAsync()
    {
        if (_activeJob is null || ScopedList?.ListId is null)
        {
            return;
        }

        IsWorking = true;
        try
        {
            var created = await _mappings.ScanListPrincipalsAsync(_activeJob, ScopedList.ListId.Value, CancellationToken.None).ConfigureAwait(true);
            Status = $"Pré-scan terminé : {created} nouveaux principals.";
            await ReloadAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Scan failed");
            Status = $"Pré-scan échoué : {ex.Message}";
        }
        finally
        {
            IsWorking = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanAutoResolve))]
    public async Task AutoResolveAsync()
    {
        if (_activeJob is null)
        {
            return;
        }

        IsWorking = true;
        try
        {
            var resolved = await _mappings.AutoResolveAsync(_activeJob, CancellationToken.None).ConfigureAwait(true);
            Status = $"Auto-résolu : {resolved} principals.";
            await ReloadAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Auto-resolve failed");
            Status = $"Auto-résolution échouée : {ex.Message}";
        }
        finally
        {
            IsWorking = false;
        }
    }

    [RelayCommand]
    public async Task ReloadAsync()
    {
        if (_activeJob is null)
        {
            Items.Clear();
            return;
        }

        try
        {
            var rows = await _mappings.GetMappingsAsync(_activeJob.Id, null, CancellationToken.None).ConfigureAwait(true);
            Items.Clear();
            foreach (var r in rows)
            {
                Items.Add(new MappingRowViewModel(r, this));
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Reload mappings failed");
            Status = $"Reload échoué : {ex.Message}";
        }
    }

    public async Task PersistRowAsync(MappingRowViewModel row)
    {
        try
        {
            var status = string.IsNullOrWhiteSpace(row.TargetKey)
                ? MappingStatus.Unresolved
                : MappingStatus.Manual;
            await _mappings.SetTargetAsync(row.Id, string.IsNullOrWhiteSpace(row.TargetKey) ? null : row.TargetKey, status, CancellationToken.None).ConfigureAwait(true);
            row.Status = status.ToString();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to persist mapping {Id}", row.Id);
            Status = $"Échec de sauvegarde du mapping : {ex.Message}";
        }
    }

    private bool CanScan() => !IsWorking && _activeJob is not null && ScopedList?.ListId is not null;
    private bool CanAutoResolve() => !IsWorking && _activeJob is not null && Items.Count > 0;

    partial void OnIsWorkingChanged(bool value)
    {
        ScanCommand.NotifyCanExecuteChanged();
        AutoResolveCommand.NotifyCanExecuteChanged();
    }

    partial void OnScopedListChanged(DiscoveredItem? value)
    {
        ScanCommand.NotifyCanExecuteChanged();
    }
}

public partial class MappingRowViewModel : ObservableObject
{
    private readonly MappingsViewModel _parent;

    public Guid Id { get; }
    public Guid JobId { get; }
    public string Type { get; }
    public string SourceKey { get; }

    [ObservableProperty] private string? _targetKey;
    [ObservableProperty] private string _status;
    [ObservableProperty] private string? _note;

    public MappingRowViewModel(Mapping m, MappingsViewModel parent)
    {
        _parent = parent;
        Id = m.Id;
        JobId = m.JobId;
        Type = m.Type.ToString();
        SourceKey = m.SourceKey;
        _targetKey = m.TargetKey;
        _status = m.Status.ToString();
        _note = m.Note;
    }

    [RelayCommand]
    public async Task SaveAsync()
    {
        await _parent.PersistRowAsync(this).ConfigureAwait(true);
    }
}
