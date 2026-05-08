using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LINKK.Application.Jobs;
using LINKK.Domain;
using Microsoft.Extensions.Logging;

namespace LINKK.Desktop.ViewModels;

public partial class JobHistoryViewModel : ViewModelBase
{
    private readonly IJobStore _jobStore;
    private readonly ILogger<JobHistoryViewModel> _logger;

    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private string _status = "";

    public ObservableCollection<JobHistoryRowViewModel> Items { get; } = [];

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
            var rows = new List<JobHistoryRowViewModel>(jobs.Count);
            foreach (var j in jobs)
            {
                var itemsCopied = await _jobStore.CountMappingsAsync(j.Id, MappingType.ItemId, CancellationToken.None).ConfigureAwait(true);
                var listsCopied = await _jobStore.CountMappingsAsync(j.Id, MappingType.ListId, CancellationToken.None).ConfigureAwait(true);
                rows.Add(new JobHistoryRowViewModel(j, listsCopied, itemsCopied, this));
            }
            Items.Clear();
            foreach (var r in rows)
            {
                Items.Add(r);
            }
            Status = $"{Items.Count} job(s) en historique.";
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
            Items.Remove(row);
            Status = $"Job {row.JobId:N} supprimé.";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Delete job {JobId} failed", row.JobId);
            Status = $"Échec de la suppression : {ex.Message}";
        }
    }
}

public partial class JobHistoryRowViewModel : ObservableObject
{
    private readonly JobHistoryViewModel _parent;

    public Guid JobId { get; }
    public string Name { get; }
    public string State { get; }
    public string SourceDomain { get; }
    public string TargetDomain { get; }
    public string CreatedAt { get; }
    public string Duration { get; }
    public int ListsCopied { get; }
    public int ItemsCopied { get; }
    public string? FailureReason { get; }

    public JobHistoryRowViewModel(Job job, int listsCopied, int itemsCopied, JobHistoryViewModel parent)
    {
        _parent = parent;
        JobId = job.Id;
        Name = job.Name;
        State = job.State.ToString();
        SourceDomain = job.Source.TenantDomain;
        TargetDomain = job.Target.TenantDomain;
        CreatedAt = job.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        Duration = (job.StartedAt is { } s && job.CompletedAt is { } c)
            ? (c - s).ToString(@"hh\:mm\:ss")
            : "—";
        ListsCopied = listsCopied;
        ItemsCopied = itemsCopied;
        FailureReason = job.FailureReason;
    }

    [RelayCommand]
    public async Task DeleteAsync() => await _parent.DeleteAsync(this).ConfigureAwait(true);
}
