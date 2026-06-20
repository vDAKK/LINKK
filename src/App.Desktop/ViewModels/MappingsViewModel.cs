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

    /// <summary>
    /// Wired by the view code-behind to invoke Avalonia's SaveFilePickerAsync.
    /// Receives (suggestedName, content) and handles the OS dialog + write.
    /// </summary>
    public Func<string, byte[], Task>? SaveFileCallback { get; set; }

    /// <summary>
    /// Wired by the view code-behind to invoke Avalonia's OpenFilePickerAsync.
    /// Returns the file content as a string, or null if the user cancelled.
    /// </summary>
    public Func<Task<string?>>? OpenFileCallback { get; set; }

    private TenantConnection? _source;
    private TenantConnection? _target;
    private Job? _activeJob;

    [ObservableProperty] private string _status = "Sélectionnez au moins une liste source dans Migration puis lancez le pré-scan des principals.";
    [ObservableProperty] private bool _isWorking;
    [ObservableProperty] private string _scopeSummary = "(aucune liste sélectionnée)";
    [ObservableProperty] private string _filterText = "";

    private IReadOnlyList<DiscoveredItem> _scopedLists = [];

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
    /// Called by MigrationViewModel when the user picks one or more source lists —
    /// primes this VM with the active job and the lists to scan.
    /// </summary>
    public void SetScope(Job activeJob, IReadOnlyList<DiscoveredItem> scopedLists)
    {
        _activeJob = activeJob;
        _scopedLists = scopedLists;
        ScopeSummary = scopedLists.Count switch
        {
            0 => "(aucune liste sélectionnée)",
            1 => $"Job {_activeJob.Id:N} — liste '{scopedLists[0].Title}'",
            _ => $"Job {_activeJob.Id:N} — {scopedLists.Count} listes : " + string.Join(", ", scopedLists.Take(5).Select(l => l.Title)) + (scopedLists.Count > 5 ? ", …" : ""),
        };
        Status = scopedLists.Count == 0
            ? "Sélectionnez au moins une liste source dans Migration."
            : "Lancez le pré-scan, puis l'auto-résolution.";
        ScanCommand.NotifyCanExecuteChanged();
        _ = ReloadAsync();
    }

    [RelayCommand(CanExecute = nameof(CanScan))]
    public async Task ScanAsync()
    {
        if (_activeJob is null || _scopedLists.Count == 0)
        {
            return;
        }

        IsWorking = true;
        try
        {
            int total = 0;
            foreach (var l in _scopedLists)
            {
                if (l.ListId is not Guid listId)
                {
                    continue;
                }
                Status = $"Pré-scan : {l.Title} …";
                total += await _mappings.ScanListPrincipalsAsync(_activeJob, listId, CancellationToken.None).ConfigureAwait(true);
            }
            Status = $"Pré-scan terminé : {total} nouveau(x) principal(s) détecté(s) sur {_scopedLists.Count} liste(s).";
            await ReloadAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Scan failed");
            Status = $"Échec du pré-scan : {ex.Message}";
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
            Status = $"Auto-résolution terminée : {resolved} principal(s) résolu(s).";
            await ReloadAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Auto-resolve failed");
            Status = $"Échec de l'auto-résolution : {ex.Message}";
        }
        finally
        {
            IsWorking = false;
        }
    }

    [RelayCommand]
    public async Task ExportCsvAsync()
    {
        if (_activeJob is null) return;

        IsWorking = true;
        try
        {
            var csv = await _mappings.ExportCsvAsync(_activeJob.Id, CancellationToken.None).ConfigureAwait(true);
            var bytes = System.Text.Encoding.UTF8.GetBytes(csv);
            if (SaveFileCallback is { } save)
                await save($"mappings-{_activeJob.Id:N}.csv", bytes).ConfigureAwait(true);
            else
                ToastBus.Show("Impossible d'ouvrir la boîte de dialogue de sauvegarde.", ToastType.Error);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Export CSV failed");
            ToastBus.Show($"Échec de l'export CSV : {ex.Message}", ToastType.Error);
        }
        finally
        {
            IsWorking = false;
        }
    }

    [RelayCommand]
    public async Task ImportCsvAsync()
    {
        if (_activeJob is null) return;

        IsWorking = true;
        try
        {
            if (OpenFileCallback is not { } open)
            {
                ToastBus.Show("Impossible d'ouvrir la boîte de dialogue d'ouverture.", ToastType.Error);
                return;
            }

            var csvText = await open().ConfigureAwait(true);
            if (csvText is null) return; // user cancelled

            var result = await _mappings.ImportCsvAsync(_activeJob.Id, csvText, CancellationToken.None).ConfigureAwait(true);
            Status = $"Import CSV terminé : {result.Imported} importé(s), {result.Skipped} ignoré(s).";
            if (result.Errors.Count > 0)
                ToastBus.Show($"{result.Errors.Count} erreur(s) lors de l'import.", ToastType.Warning);
            else
                ToastBus.Show($"Import CSV : {result.Imported} importé(s).", ToastType.Success);
            await ReloadAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Import CSV failed");
            ToastBus.Show($"Échec de l'import CSV : {ex.Message}", ToastType.Error);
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
            Status = $"Échec du rechargement : {ex.Message}";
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

    private bool CanScan() => !IsWorking && _activeJob is not null && _scopedLists.Count > 0;
    private bool CanAutoResolve() => !IsWorking && _activeJob is not null && Items.Count > 0;

    partial void OnIsWorkingChanged(bool value)
    {
        ScanCommand.NotifyCanExecuteChanged();
        AutoResolveCommand.NotifyCanExecuteChanged();
        ExportCsvCommand.NotifyCanExecuteChanged();
        ImportCsvCommand.NotifyCanExecuteChanged();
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
