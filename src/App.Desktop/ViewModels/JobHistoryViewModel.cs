using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LINKK.Application.Jobs;
using LINKK.Domain;
using Microsoft.Extensions.Logging;

namespace LINKK.Desktop.ViewModels;

/// <summary>Coarse outcome derived from JobState + presence of errors.
/// Drives the colour-coded pill in the history list.</summary>
public enum JobOutcome
{
    Success,
    PartialFailure,
    Failure,
    Cancelled,
    Running,
    Pending,
}

public partial class JobHistoryViewModel : ViewModelBase
{
    private readonly IJobStore _jobStore;
    private readonly ILogger<JobHistoryViewModel> _logger;

    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private string _status = "";

    /// <summary>Free-text filter that matches Job name + Source/Target domain.</summary>
    [ObservableProperty] private string _filterText = "";

    /// <summary>Outcome filter — null = all, otherwise show only rows of that outcome.
    /// Bound to four toggle pills (Tous / Réussi / Partiel / Échec).</summary>
    [ObservableProperty] private JobOutcome? _outcomeFilter;

    public bool IsAllSelected => OutcomeFilter is null;
    public bool IsSuccessSelected => OutcomeFilter == JobOutcome.Success;
    public bool IsPartialSelected => OutcomeFilter == JobOutcome.PartialFailure;
    public bool IsFailureSelected => OutcomeFilter == JobOutcome.Failure;

    /// <summary>All loaded jobs (master collection, never filtered).</summary>
    private readonly List<JobHistoryRowViewModel> _allItems = [];

    /// <summary>The collection bound to the UI — derived from <see cref="_allItems"/>
    /// via <see cref="FilterText"/> + <see cref="OutcomeFilter"/>.</summary>
    public ObservableCollection<JobHistoryRowViewModel> Items { get; } = [];

    partial void OnFilterTextChanged(string value) => ApplyFilter();
    partial void OnOutcomeFilterChanged(JobOutcome? value)
    {
        ApplyFilter();
        OnPropertyChanged(nameof(IsAllSelected));
        OnPropertyChanged(nameof(IsSuccessSelected));
        OnPropertyChanged(nameof(IsPartialSelected));
        OnPropertyChanged(nameof(IsFailureSelected));
    }

    private void ApplyFilter()
    {
        var query = (FilterText ?? "").Trim();
        IEnumerable<JobHistoryRowViewModel> source = _allItems;
        if (OutcomeFilter is { } o)
        {
            source = source.Where(r => r.Outcome == o);
        }
        if (query.Length > 0)
        {
            source = source.Where(r =>
                r.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || r.SourceDomain.Contains(query, StringComparison.OrdinalIgnoreCase)
                || r.TargetDomain.Contains(query, StringComparison.OrdinalIgnoreCase));
        }
        Items.Clear();
        foreach (var r in source)
        {
            Items.Add(r);
        }
    }

    [RelayCommand] private void ShowAll() => OutcomeFilter = null;
    [RelayCommand] private void ShowSuccess() => OutcomeFilter = JobOutcome.Success;
    [RelayCommand] private void ShowPartial() => OutcomeFilter = JobOutcome.PartialFailure;
    [RelayCommand] private void ShowFailure() => OutcomeFilter = JobOutcome.Failure;

    /// <summary>
    /// Raised when the user clicks "Rejouer" on a history row. ShellViewModel
    /// listens and switches to the Migration tab + asks the migration VM to
    /// pre-select the lists from the previous run and re-apply the recorded
    /// options. Carries the source list IDs so the migration VM doesn't have
    /// to re-query the JobStore.
    /// </summary>
    public event EventHandler<JobReplayRequestedEventArgs>? ReplayRequested;

    public JobHistoryViewModel(IJobStore jobStore, ILogger<JobHistoryViewModel> logger)
    {
        _jobStore = jobStore;
        _logger = logger;
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        IsLoading = true;
        try
        {
            var jobs = await _jobStore.GetAllJobsAsync(CancellationToken.None).ConfigureAwait(true);
            _allItems.Clear();
            foreach (var j in jobs)
            {
                var itemsCopied = await _jobStore.CountMappingsAsync(j.Id, MappingType.ItemId, CancellationToken.None).ConfigureAwait(true);
                var listsCopied = await _jobStore.CountMappingsAsync(j.Id, MappingType.ListId, CancellationToken.None).ConfigureAwait(true);
                _allItems.Add(new JobHistoryRowViewModel(j, listsCopied, itemsCopied, this));
            }
            ApplyFilter();
            Status = $"{Items.Count} / {_allItems.Count} job(s) affichés.";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load job history");
            Status = $"Échec du chargement : {ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    public async Task DeleteAsync(JobHistoryRowViewModel row)
    {
        try
        {
            await _jobStore.DeleteJobAsync(row.JobId, CancellationToken.None).ConfigureAwait(true);
            _allItems.Remove(row);
            Items.Remove(row);
            Status = $"Job {row.JobId:N} supprimé.";
            ToastBus.Show($"Job « {row.Name} » supprimé", ToastType.Success);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Delete job {JobId} failed", row.JobId);
            Status = $"Échec de la suppression : {ex.Message}";
            ToastBus.Show($"Échec de la suppression : {ex.Message}", ToastType.Error);
        }
    }

    /// <summary>
    /// Build the replay payload — list IDs that were migrated for this job,
    /// pulled from the persisted Mapping table — and surface the request to
    /// the shell. The mapping table preserves source ListIds even when the
    /// run failed mid-flight, so a partially-failed job replays the same set
    /// of lists the user originally selected.
    /// </summary>
    public async Task ReplayAsync(JobHistoryRowViewModel row)
    {
        try
        {
            var mappings = await _jobStore.GetMappingsAsync(row.JobId, MappingType.ListId, CancellationToken.None).ConfigureAwait(true);
            var listIds = new List<Guid>();
            foreach (var m in mappings)
            {
                if (Guid.TryParse(m.SourceKey, out var g))
                {
                    listIds.Add(g);
                }
            }
            ReplayRequested?.Invoke(this, new JobReplayRequestedEventArgs(row.Job, listIds));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Replay setup failed for job {JobId}", row.JobId);
            Status = $"Échec de la préparation du rejeu : {ex.Message}";
        }
    }
}

public sealed class JobReplayRequestedEventArgs : EventArgs
{
    public Job Job { get; }
    public IReadOnlyList<Guid> SourceListIds { get; }

    public JobReplayRequestedEventArgs(Job job, IReadOnlyList<Guid> sourceListIds)
    {
        Job = job;
        SourceListIds = sourceListIds;
    }
}

public partial class JobHistoryRowViewModel : ObservableObject
{
    private readonly JobHistoryViewModel _parent;

    public Job Job { get; }
    public Guid JobId => Job.Id;
    public string Name => Job.Name;
    public string SourceDomain => Job.Source.TenantDomain;
    public string TargetDomain => Job.Target.TenantDomain;
    public string CreatedAt { get; }
    public string CreatedAtRelative { get; }
    public string CreatedAtTooltip { get; }
    public string Duration { get; }
    public int ListsCopied { get; }
    public int ItemsCopied { get; }
    public string? FailureReason => Job.FailureReason;

    public JobOutcome Outcome { get; }
    public string OutcomeLabel { get; }

    /// <summary>Path to the most recent CSV report file for this job, or
    /// null when no report has been written. The MigrationViewModel emits
    /// one per run under LocalAppData/LINKK/reports/job-{shortId}-*.csv.</summary>
    public string? ReportPath { get; }

    public bool HasReport => !string.IsNullOrEmpty(ReportPath);
    public bool HasFailureReason => !string.IsNullOrEmpty(FailureReason);
    public bool IsOutcomeSuccess => Outcome == JobOutcome.Success;
    public bool IsOutcomePartial => Outcome == JobOutcome.PartialFailure;
    public bool IsOutcomeFailure => Outcome == JobOutcome.Failure;
    public bool IsOutcomeCancelled => Outcome == JobOutcome.Cancelled;
    public bool IsOutcomeRunning => Outcome == JobOutcome.Running;
    public bool IsOutcomePending => Outcome == JobOutcome.Pending;

    /// <summary>
    /// Two-step delete: clicking "Supprimer" sets this flag for ~4 s during
    /// which the button switches to "Confirmer ?" (red). A second click in
    /// that window actually deletes; otherwise the state auto-reverts so a
    /// fat-fingered click doesn't lose data.
    /// </summary>
    [ObservableProperty] private bool _isConfirmingDelete;

    public JobHistoryRowViewModel(Job job, int listsCopied, int itemsCopied, JobHistoryViewModel parent)
    {
        _parent = parent;
        Job = job;
        var local = job.CreatedAt.ToLocalTime();
        CreatedAt = local.ToString("yyyy-MM-dd HH:mm");
        CreatedAtRelative = FormatRelative(job.CreatedAt);
        CreatedAtTooltip = local.ToString("dddd dd MMMM yyyy à HH:mm",
            System.Globalization.CultureInfo.GetCultureInfo("fr-FR"));
        Duration = (job.StartedAt is { } s && job.CompletedAt is { } c)
            ? FormatDuration(c - s)
            : "—";
        ListsCopied = listsCopied;
        ItemsCopied = itemsCopied;

        Outcome = ComputeOutcome(job, listsCopied);
        OutcomeLabel = Outcome switch
        {
            JobOutcome.Success => "Réussi",
            JobOutcome.PartialFailure => "Partiel",
            JobOutcome.Failure => "Échec",
            JobOutcome.Cancelled => "Annulé",
            JobOutcome.Running => "En cours",
            _ => "En attente",
        };

        ReportPath = FindLatestReportPath(job.Id);
    }

    /// <summary>
    /// Heuristic — a Completed job with a non-empty FailureReason indicates
    /// PartialFailure (the run finished but logged at least one error); no
    /// reason + lists copied = clean Success; no reason + 0 lists = Failure
    /// (the multi-list pipeline returned with everything in errors).
    /// </summary>
    private static JobOutcome ComputeOutcome(Job job, int listsCopied) => job.State switch
    {
        JobState.Completed when !string.IsNullOrEmpty(job.FailureReason) => JobOutcome.PartialFailure,
        JobState.Completed when listsCopied == 0 => JobOutcome.Failure,
        JobState.Completed => JobOutcome.Success,
        JobState.Failed => JobOutcome.Failure,
        JobState.Cancelled => JobOutcome.Cancelled,
        JobState.Running or JobState.Discovering or JobState.Planning => JobOutcome.Running,
        _ => JobOutcome.Pending,
    };

    private static string FormatDuration(TimeSpan d) =>
        d.TotalHours >= 1 ? $"{(int)d.TotalHours}h{d.Minutes:D2}m"
        : d.TotalMinutes >= 1 ? $"{(int)d.TotalMinutes}m{d.Seconds:D2}s"
        : $"{d.Seconds}s";

    private static string FormatRelative(DateTimeOffset when)
    {
        var delta = DateTimeOffset.Now - when;
        if (delta < TimeSpan.Zero) return "à l'instant";
        if (delta < TimeSpan.FromMinutes(1)) return "à l'instant";
        if (delta < TimeSpan.FromHours(1)) return $"il y a {(int)delta.TotalMinutes} min";
        if (delta < TimeSpan.FromHours(24)) return $"il y a {(int)delta.TotalHours} h";
        if (delta < TimeSpan.FromDays(7)) return $"il y a {(int)delta.TotalDays} j";
        // Past a week, the absolute date is more useful than "il y a 14 j".
        return when.ToLocalTime().ToString("d MMM yyyy",
            System.Globalization.CultureInfo.GetCultureInfo("fr-FR"));
    }

    private static string? FindLatestReportPath(Guid jobId)
    {
        try
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var dir = Path.Combine(localAppData, "LINKK", "reports");
            if (!Directory.Exists(dir))
            {
                return null;
            }
            var shortId = jobId.ToString("N")[..8];
            // WriteJobReportAsync names files "job-{shortId}-{stamp}.csv" — pick
            // the most recent one if the user replayed and produced several.
            return Directory.EnumerateFiles(dir, $"job-{shortId}-*.csv")
                .OrderByDescending(p => File.GetLastWriteTimeUtc(p))
                .FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// First click arms the delete; second click (within the 4 s grace
    /// window) commits. The auto-revert timer prevents an accidental
    /// half-delete from staying armed forever.
    /// </summary>
    [RelayCommand]
    public async Task DeleteAsync()
    {
        if (!IsConfirmingDelete)
        {
            IsConfirmingDelete = true;
            DispatcherTimer.RunOnce(() => IsConfirmingDelete = false, TimeSpan.FromSeconds(4));
            return;
        }
        IsConfirmingDelete = false;
        await _parent.DeleteAsync(this).ConfigureAwait(true);
    }

    [RelayCommand]
    public async Task ReplayAsync() => await _parent.ReplayAsync(this).ConfigureAwait(true);

    /// <summary>Open the CSV report in the OS default app (Numbers / Excel /
    /// LibreOffice). No-op when the file is missing — the button is hidden
    /// in that case so this should rarely be exercised.</summary>
    [RelayCommand]
    public void OpenReport()
    {
        if (string.IsNullOrEmpty(ReportPath) || !File.Exists(ReportPath))
        {
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(ReportPath) { UseShellExecute = true });
        }
        catch
        {
            // Best-effort — silently ignore if the OS can't launch the file
            // (sandbox, missing handler).
        }
    }
}
