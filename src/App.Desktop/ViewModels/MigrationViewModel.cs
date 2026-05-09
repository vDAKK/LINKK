using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LINKK.Application.Jobs;
using LINKK.Domain;
using LINKK.Workers.Discovery;
using LINKK.Workers.MigrationApi.ListCopy;
using LINKK.Workers.Permissions;
using Microsoft.Extensions.Logging;

namespace LINKK.Desktop.ViewModels;

public partial class MigrationViewModel : ViewModelBase
{
    private readonly IDiscoveryService _discovery;
    private readonly IListCopyService _listCopy;
    private readonly IMultiListCopyService _multiListCopy;
    private readonly IPermissionsCopyService _permissions;
    private readonly IJobStore _jobStore;
    private readonly AssessmentViewModel _assessment;
    private readonly MappingsViewModel _mappingsVm;
    private readonly ILogger<MigrationViewModel> _logger;

    private TenantConnection? _source;
    private TenantConnection? _target;
    private CancellationTokenSource? _cts;
    private Job? _activeJob;
    private bool _hasAutoLoadedForCurrentSource;

    public AssessmentViewModel Assessment => _assessment;
    public MappingsViewModel Mappings => _mappingsVm;

    [ObservableProperty] private bool _isLoadingLists;
    [ObservableProperty] private bool _isMigrating;
    [ObservableProperty] private bool _copyItems = true;
    [ObservableProperty] private bool _preserveVersions = true;
    [ObservableProperty] private bool _copyListPermissions = true;
    [ObservableProperty] private bool _copyItemPermissions;
    [ObservableProperty] private bool _copySitePermissions;
    [ObservableProperty] private int _maxItems = 1000;
    [ObservableProperty] private string _conflictPolicy = "Skip";
    [ObservableProperty] private double _percentComplete;
    [ObservableProperty] private string _phase = "Ready";
    [ObservableProperty] private string _currentItem = "";
    [ObservableProperty] private string _resultText = "";
    [ObservableProperty] private string _sourceTag = "(no source)";
    [ObservableProperty] private string _targetTag = "(no target)";
    [ObservableProperty] private string _resolvedOrderText = "(aucune liste sélectionnée)";

    public ObservableCollection<SelectableListItemViewModel> SourceLists { get; } = [];
    public ObservableCollection<string> LogLines { get; } = [];
    public IReadOnlyList<string> ConflictPolicies { get; } = ["Skip", "Overwrite", "Rename"];

    public MigrationViewModel(
        IDiscoveryService discovery,
        IListCopyService listCopy,
        IMultiListCopyService multiListCopy,
        IPermissionsCopyService permissions,
        IJobStore jobStore,
        AssessmentViewModel assessment,
        MappingsViewModel mappings,
        ILogger<MigrationViewModel> logger)
    {
        _discovery = discovery;
        _listCopy = listCopy;
        _multiListCopy = multiListCopy;
        _permissions = permissions;
        _jobStore = jobStore;
        _assessment = assessment;
        _mappingsVm = mappings;
        _logger = logger;
    }

    public void UpdateConnections(TenantConnection? source, TenantConnection? target)
    {
        var sourceChanged = !ReferenceEquals(_source, source);
        _source = source;
        _target = target;
        SourceTag = source is null ? "(no source)" : source.SiteUrl.ToString();
        TargetTag = target is null ? "(no target)" : target.SiteUrl.ToString();
        // Push to embedded panels so the user can analyze/remap inline.
        _assessment.UpdateConnections(source, target);
        _mappingsVm.UpdateConnections(source, target);
        if (sourceChanged)
        {
            // Drop stale list selection when source changes; otherwise checkboxes from
            // a previous source can survive into a new connection and trigger ghost jobs.
            foreach (var prev in SourceLists)
            {
                prev.PropertyChanged -= OnSelectableChanged;
            }
            SourceLists.Clear();
            _hasAutoLoadedForCurrentSource = false;
        }
        RunMigrationCommand.NotifyCanExecuteChanged();
        LoadSourceListsCommand.NotifyCanExecuteChanged();
    }

    /// <summary>
    /// Called by the shell when the user enters the Migration tab. Loads source lists
    /// once per (source) connection so the user lands on a populated screen rather than
    /// having to hunt for a "Charger" button — the ShareGate-style behavior.
    /// </summary>
    public async Task AutoLoadIfNeededAsync()
    {
        if (_hasAutoLoadedForCurrentSource || _source is null || IsLoadingLists)
        {
            return;
        }
        _hasAutoLoadedForCurrentSource = true;
        await LoadSourceListsAsync().ConfigureAwait(true);
    }

    public IReadOnlyList<SelectableListItemViewModel> SelectedItems =>
        SourceLists.Where(l => l.IsSelected).ToList();

    [RelayCommand(CanExecute = nameof(CanLoadSource))]
    public async Task LoadSourceListsAsync()
    {
        if (_source is null)
        {
            return;
        }
        IsLoadingLists = true;
        try
        {
            var items = await _discovery.EnumerateListsAsync(_source, CancellationToken.None).ConfigureAwait(true);
            foreach (var prev in SourceLists)
            {
                prev.PropertyChanged -= OnSelectableChanged;
            }
            SourceLists.Clear();
            foreach (var i in items)
            {
                var vm = new SelectableListItemViewModel(i);
                vm.PropertyChanged += OnSelectableChanged;
                SourceLists.Add(vm);
            }
            AppendLog($"Loaded {SourceLists.Count} lists from source.");
        }
        catch (Exception ex)
        {
            AppendLog($"Failed to load source lists: {ex.Message}");
        }
        finally
        {
            IsLoadingLists = false;
        }
    }

    private void OnSelectableChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SelectableListItemViewModel.IsSelected))
        {
            _ = OnSelectionChangedAsync();
        }
    }

    private async Task OnSelectionChangedAsync()
    {
        var selected = SelectedItems;
        var firstSelected = selected.FirstOrDefault()?.Item;

        if (_source is not null && _target is not null && firstSelected is not null)
        {
            _activeJob = new Job
            {
                Id = _activeJob?.Id ?? Guid.NewGuid(),
                Name = selected.Count == 1
                    ? $"Migrate {firstSelected.Title}"
                    : $"Migrate {selected.Count} lists",
                Source = _source,
                Target = _target,
                Options = new JobOptions(),
                State = JobState.Created,
            };
            await _jobStore.SaveJobAsync(_activeJob, CancellationToken.None).ConfigureAwait(true);
            // Push the new scope to the embedded panels so "Analyser" and "Mappings"
            // operate on whatever the user currently has checked.
            var scope = selected.Select(s => s.Item).ToList();
            _assessment.SetScope(scope);
            _mappingsVm.SetScope(_activeJob, scope);
        }
        else
        {
            _assessment.SetScope([]);
        }

        await ComputeResolvedOrderAsync(selected).ConfigureAwait(true);
        RunMigrationCommand.NotifyCanExecuteChanged();
    }

    private async Task ComputeResolvedOrderAsync(IReadOnlyList<SelectableListItemViewModel> selected)
    {
        if (selected.Count == 0 || _activeJob is null)
        {
            ResolvedOrderText = "(aucune liste sélectionnée)";
            return;
        }
        if (selected.Count == 1)
        {
            ResolvedOrderText = $"1 liste : {selected[0].Title}";
            return;
        }
        try
        {
            var ids = selected.Select(s => s.Item.ListId!.Value).ToList();
            var ordered = await _multiListCopy.PreviewOrderAsync(_activeJob, ids, CancellationToken.None).ConfigureAwait(true);
            ResolvedOrderText = $"{ordered.Count} listes (ordre topologique) : "
                + string.Join(" → ", ordered.Select(o => o.Title));
        }
        catch (Exception ex)
        {
            ResolvedOrderText = $"Cycle ou erreur : {ex.Message}";
        }
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    public async Task RunMigrationAsync()
    {
        var selected = SelectedItems;
        if (_source is null || _target is null || selected.Count == 0 || _activeJob is null)
        {
            return;
        }

        _cts = new CancellationTokenSource();
        IsMigrating = true;
        ResultText = "";
        Phase = "Starting…";
        PercentComplete = 0;
        LogLines.Clear();

        var policy = ConflictPolicy switch
        {
            "Overwrite" => Domain.ConflictPolicy.Overwrite,
            "Rename" => Domain.ConflictPolicy.Rename,
            _ => Domain.ConflictPolicy.Skip,
        };

        var options = new ListCopyOptions
        {
            CopyItems = CopyItems,
            PreserveVersions = PreserveVersions,
            OnConflict = policy,
            MaxItems = MaxItems,
        };

        var jobToRun = _activeJob with
        {
            Options = new JobOptions
            {
                PreserveVersions = options.PreserveVersions,
                OnConflict = options.OnConflict,
            },
            State = JobState.Running,
            StartedAt = DateTimeOffset.UtcNow,
        };
        await _jobStore.SaveJobAsync(jobToRun, _cts.Token).ConfigureAwait(true);
        AppendLog($"Job {jobToRun.Id} running with {selected.Count} list(s).");

        try
        {
            if (selected.Count == 1)
            {
                await RunSingleAsync(jobToRun, selected[0], options).ConfigureAwait(true);
            }
            else
            {
                await RunMultiAsync(jobToRun, selected, options).ConfigureAwait(true);
            }

            await _jobStore.SaveJobAsync(jobToRun with
            {
                State = JobState.Completed,
                CompletedAt = DateTimeOffset.UtcNow,
            }, CancellationToken.None).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            ResultText = "Migration cancelled.";
            Phase = "Cancelled";
            await _jobStore.SaveJobAsync(jobToRun with
            {
                State = JobState.Cancelled,
                CompletedAt = DateTimeOffset.UtcNow,
            }, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Migration failed");
            ResultText = $"Migration failed: {ex.Message}";
            Phase = "Failed";
            AppendLog($"FATAL: {ex.Message}");
            await _jobStore.SaveJobAsync(jobToRun with
            {
                State = JobState.Failed,
                CompletedAt = DateTimeOffset.UtcNow,
                FailureReason = ex.Message,
            }, CancellationToken.None).ConfigureAwait(true);
        }
        finally
        {
            IsMigrating = false;
            _cts?.Dispose();
            _cts = null;
        }
    }

    private async Task RunSingleAsync(Job job, SelectableListItemViewModel selectable, ListCopyOptions options)
    {
        var progress = new Progress<ListCopyProgress>(p =>
        {
            Phase = p.Phase ?? "";
            CurrentItem = p.CurrentItem ?? "";
            PercentComplete = p.PercentComplete * 100.0;
        });

        AppendLog($"Migrating '{selectable.Title}' …");
        var result = await _listCopy.CopyListAsync(
            job, selectable.Item.ListId!.Value, options, progress, _cts!.Token).ConfigureAwait(true);
        AppendLog($"Items copied: {result.ItemsCopied}, failed: {result.ItemsFailed}, skipped: {result.ItemsSkipped}, duration: {result.Duration:g}");
        if (result.ColumnFormattersCopied > 0 || result.ViewsCopied > 0)
        {
            AppendLog($"Schema extras: {result.ColumnFormattersCopied} column formatter(s), {result.ViewsCopied} view(s) replayed.");
        }
        if (!string.IsNullOrEmpty(result.PowerAppsNote))
        {
            AppendLog($"⚠ Power Apps : {result.PowerAppsNote}");
        }
        foreach (var err in result.Errors.Take(10))
        {
            AppendLog($"  ! {err}");
        }
        if (result.Errors.Count > 10)
        {
            AppendLog($"  … {result.Errors.Count - 10} more errors omitted.");
        }

        await ApplyOptionalPermissionsAsync(job, [selectable], options, _cts.Token).ConfigureAwait(true);

        ResultText = result.TargetListUrl is null
            ? "Migration finished."
            : $"Migration finished. Target: {result.TargetListUrl}";
        Phase = "Done";
    }

    private async Task RunMultiAsync(Job job, IReadOnlyList<SelectableListItemViewModel> selected, ListCopyOptions options)
    {
        var progress = new Progress<MultiListCopyProgress>(p =>
        {
            Phase = $"[{p.CurrentListIndex + 1}/{p.TotalLists}] {p.CurrentListTitle} — {p.CurrentListProgress?.Phase}";
            CurrentItem = p.CurrentListProgress?.CurrentItem ?? "";
            PercentComplete = p.CurrentListProgress?.PercentComplete * 100.0 ?? 0;
        });

        var ids = selected.Select(s => s.Item.ListId!.Value).ToList();
        AppendLog($"Migrating {ids.Count} lists in dependency order …");

        var result = await _multiListCopy.CopySelectionAsync(job, ids, options, progress, _cts!.Token).ConfigureAwait(true);

        AppendLog($"Order: {string.Join(" → ", result.ResolvedOrder.Select(g => result.ListResults.FirstOrDefault(r => r.SourceListId == g)?.Title ?? g.ToString("N")))}");
        foreach (var lr in result.ListResults)
        {
            AppendLog($"  • {lr.Title}: copied={lr.Result.ItemsCopied} failed={lr.Result.ItemsFailed} duration={lr.Result.Duration:g}");
            foreach (var err in lr.Result.Errors.Take(3))
            {
                AppendLog($"      ! {err}");
            }
        }
        foreach (var err in result.Errors)
        {
            AppendLog($"  X {err}");
        }

        await ApplyOptionalPermissionsAsync(job, selected, options, _cts.Token).ConfigureAwait(true);

        ResultText = $"Migration multi-listes terminée ({result.ListResults.Count}/{ids.Count} OK, durée {result.TotalDuration:g}).";
        Phase = "Done";
    }

    private async Task ApplyOptionalPermissionsAsync(
        Job job,
        IReadOnlyList<SelectableListItemViewModel> selected,
        ListCopyOptions options,
        CancellationToken cancellationToken)
    {
        if (CopySitePermissions)
        {
            AppendLog("Copying site permissions …");
            var sp = await _permissions.CopySitePermissionsAsync(job.Source, job.Target, cancellationToken).ConfigureAwait(true);
            AppendLog($"Site role assignments: copied={sp.RoleAssignmentsCopied}, unresolved={sp.PrincipalsUnresolved}, skipped={sp.RoleAssignmentsSkipped}");
        }

        if (CopyListPermissions || CopyItemPermissions)
        {
            var targetItems = await _discovery.EnumerateListsAsync(job.Target, cancellationToken).ConfigureAwait(true);
            foreach (var s in selected)
            {
                if (s.Item.ListId is not Guid srcId)
                {
                    continue;
                }
                var targetList = targetItems.FirstOrDefault(t => string.Equals(t.Title, s.Title, StringComparison.OrdinalIgnoreCase));
                if (targetList?.ListId is not Guid targetId)
                {
                    continue;
                }

                if (CopyListPermissions)
                {
                    // Don't gate on s.HasUniqueRoleAssignments here: PnP.Core 1.13 sometimes
                    // fails to hydrate that flag during discovery, so the gate would silently
                    // skip lists that actually do have unique permissions. CopyListPermissionsAsync
                    // re-checks the property server-side per-list and short-circuits when there's
                    // nothing to copy.
                    var lp = await _permissions.CopyListPermissionsAsync(job.Source, srcId, job.Target, targetId, cancellationToken).ConfigureAwait(true);
                    AppendLog($"List '{s.Title}' role assignments: copied={lp.RoleAssignmentsCopied}, unresolved={lp.PrincipalsUnresolved}");
                }

                if (CopyItemPermissions)
                {
                    AppendLog($"Scanning '{s.Title}' for per-item unique permissions …");
                    var ip = await _permissions.CopyItemLevelPermissionsAsync(job, srcId, targetId, null, cancellationToken).ConfigureAwait(true);
                    AppendLog($"List '{s.Title}' per-item: copied={ip.RoleAssignmentsCopied}, skipped={ip.RoleAssignmentsSkipped}, unresolved={ip.PrincipalsUnresolved}, errors={ip.Errors.Count}");
                }
            }
        }
    }

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void Cancel()
    {
        _cts?.Cancel();
    }

    private bool CanLoadSource() =>
        _source is not null && !IsLoadingLists;

    private bool CanRun() =>
        !IsMigrating
        && _source is not null && _target is not null
        && SourceLists.Any(s => s.IsSelected)
        && _activeJob is not null;

    private bool CanCancel() => IsMigrating;

    private void AppendLog(string line)
    {
        var ts = DateTime.Now.ToString("HH:mm:ss");
        LogLines.Add($"[{ts}] {line}");
    }

    partial void OnIsMigratingChanged(bool value)
    {
        RunMigrationCommand.NotifyCanExecuteChanged();
        CancelCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsLoadingListsChanged(bool value)
    {
        LoadSourceListsCommand.NotifyCanExecuteChanged();
    }
}
