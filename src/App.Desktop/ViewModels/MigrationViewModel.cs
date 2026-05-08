using System.Collections.ObjectModel;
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
    private readonly IPermissionsCopyService _permissions;
    private readonly IJobStore _jobStore;
    private readonly ILogger<MigrationViewModel> _logger;

    private TenantConnection? _source;
    private TenantConnection? _target;
    private CancellationTokenSource? _cts;
    private Job? _activeJob;

    [ObservableProperty] private bool _isLoadingLists;
    [ObservableProperty] private bool _isMigrating;
    [ObservableProperty] private DiscoveredItem? _selectedList;
    [ObservableProperty] private string? _overrideTargetTitle;
    [ObservableProperty] private bool _preserveVersions = true;
    [ObservableProperty] private bool _copyListPermissions = true;
    [ObservableProperty] private bool _copySitePermissions;
    [ObservableProperty] private int _maxItems = 1000;
    [ObservableProperty] private string _conflictPolicy = "Skip";
    [ObservableProperty] private double _percentComplete;
    [ObservableProperty] private string _phase = "Ready";
    [ObservableProperty] private string _currentItem = "";
    [ObservableProperty] private string _resultText = "";
    [ObservableProperty] private string _sourceTag = "(no source)";
    [ObservableProperty] private string _targetTag = "(no target)";

    public ObservableCollection<DiscoveredItem> SourceLists { get; } = [];
    public ObservableCollection<string> LogLines { get; } = [];
    public IReadOnlyList<string> ConflictPolicies { get; } = ["Skip", "Overwrite", "Rename"];

    public event EventHandler<JobScopeChangedEventArgs>? JobScopeChanged;

    public MigrationViewModel(
        IDiscoveryService discovery,
        IListCopyService listCopy,
        IPermissionsCopyService permissions,
        IJobStore jobStore,
        ILogger<MigrationViewModel> logger)
    {
        _discovery = discovery;
        _listCopy = listCopy;
        _permissions = permissions;
        _jobStore = jobStore;
        _logger = logger;
    }

    public void UpdateConnections(TenantConnection? source, TenantConnection? target)
    {
        _source = source;
        _target = target;
        SourceTag = source is null ? "(no source)" : source.SiteUrl.ToString();
        TargetTag = target is null ? "(no target)" : target.SiteUrl.ToString();
        RunMigrationCommand.NotifyCanExecuteChanged();
        LoadSourceListsCommand.NotifyCanExecuteChanged();
    }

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
            SourceLists.Clear();
            foreach (var i in items)
            {
                SourceLists.Add(i);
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

    [RelayCommand(CanExecute = nameof(CanRun))]
    public async Task RunMigrationAsync()
    {
        if (_source is null || _target is null || SelectedList?.ListId is null || _activeJob is null)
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
            PreserveVersions = PreserveVersions,
            OnConflict = policy,
            MaxItems = MaxItems,
            OverrideTargetTitle = string.IsNullOrWhiteSpace(OverrideTargetTitle) ? null : OverrideTargetTitle,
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
        AppendLog($"Job {jobToRun.Id} running.");

        var progress = new Progress<ListCopyProgress>(p =>
        {
            Phase = p.Phase ?? "";
            CurrentItem = p.CurrentItem ?? "";
            PercentComplete = p.PercentComplete * 100.0;
        });

        try
        {
            AppendLog($"Starting migration of '{SelectedList.Title}' …");

            var result = await _listCopy.CopyListAsync(
                jobToRun, SelectedList.ListId.Value,
                options, progress, _cts.Token).ConfigureAwait(true);

            AppendLog($"Items copied: {result.ItemsCopied}, failed: {result.ItemsFailed}, skipped: {result.ItemsSkipped}, duration: {result.Duration:g}");
            foreach (var err in result.Errors.Take(10))
            {
                AppendLog($"  ! {err}");
            }
            if (result.Errors.Count > 10)
            {
                AppendLog($"  … {result.Errors.Count - 10} more errors omitted.");
            }

            if (CopySitePermissions)
            {
                AppendLog("Copying site permissions …");
                var sp = await _permissions.CopySitePermissionsAsync(_source, _target, _cts.Token).ConfigureAwait(true);
                AppendLog($"Site role assignments: copied={sp.RoleAssignmentsCopied}, unresolved={sp.PrincipalsUnresolved}, skipped={sp.RoleAssignmentsSkipped}");
            }

            if (CopyListPermissions && SelectedList.HasUniqueRoleAssignments)
            {
                AppendLog("Copying list permissions …");
                var targetItems = await _discovery.EnumerateListsAsync(_target, _cts.Token).ConfigureAwait(true);
                var targetListTitle = options.OverrideTargetTitle ?? SelectedList.Title;
                var targetList = targetItems.FirstOrDefault(t => string.Equals(t.Title, targetListTitle, StringComparison.OrdinalIgnoreCase));
                if (targetList?.ListId is Guid targetId)
                {
                    var lp = await _permissions.CopyListPermissionsAsync(_source, SelectedList.ListId.Value, _target, targetId, _cts.Token).ConfigureAwait(true);
                    AppendLog($"List role assignments: copied={lp.RoleAssignmentsCopied}, unresolved={lp.PrincipalsUnresolved}");
                }
                else
                {
                    AppendLog("Could not locate target list to apply list permissions.");
                }
            }

            ResultText = result.TargetListUrl is null
                ? "Migration finished."
                : $"Migration finished. Target: {result.TargetListUrl}";
            Phase = "Done";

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

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void Cancel()
    {
        _cts?.Cancel();
    }

    private bool CanLoadSource() =>
        _source is not null && !IsLoadingLists;

    private bool CanRun() =>
        !IsMigrating && _source is not null && _target is not null && SelectedList?.ListId is not null && _activeJob is not null;

    private bool CanCancel() => IsMigrating;

    private void AppendLog(string line)
    {
        var ts = DateTime.Now.ToString("HH:mm:ss");
        LogLines.Add($"[{ts}] {line}");
    }

    partial void OnSelectedListChanged(DiscoveredItem? value)
    {
        if (value is not null && string.IsNullOrEmpty(OverrideTargetTitle))
        {
            OverrideTargetTitle = value.Title;
        }

        // Eagerly create (or refresh) the active Job so MappingsView can scan it before user clicks Run.
        if (_source is not null && _target is not null && value?.ListId is not null)
        {
            _activeJob = new Job
            {
                Id = _activeJob?.Id ?? Guid.NewGuid(),
                Name = $"Migrate {value.Title}",
                Source = _source,
                Target = _target,
                Options = new JobOptions(),
                State = JobState.Created,
            };
            _ = _jobStore.SaveJobAsync(_activeJob, CancellationToken.None);
            JobScopeChanged?.Invoke(this, new JobScopeChangedEventArgs(_activeJob, value));
        }

        RunMigrationCommand.NotifyCanExecuteChanged();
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

public sealed record JobScopeChangedEventArgs(Job Job, DiscoveredItem? ScopedList);
