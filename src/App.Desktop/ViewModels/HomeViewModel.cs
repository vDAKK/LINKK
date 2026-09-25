using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LINKK.Application.Jobs;
using LINKK.Domain;
using Microsoft.Extensions.Logging;

namespace LINKK.Desktop.ViewModels;

/// <summary>
/// Accueil / dashboard landing screen. Surfaces the source→target context,
/// the real recent runs, and quick-start cards. The quick cards and
/// "manage connections / start migration" actions raise
/// <see cref="NavigateRequested"/> so the shell can route — the dashboard
/// itself never owns navigation state.
///
/// Everything shown here comes from the job store. The screen used to ship
/// hard-coded sample runs, which read as real history to anyone opening the
/// app; an empty dashboard that says it is empty is worth more than a full
/// one that is invented.
/// </summary>
public partial class HomeViewModel : ViewModelBase
{
    /// <summary>How many runs the dashboard card shows before deferring to
    /// the full history screen.</summary>
    private const int RecentCount = 4;

    private readonly IJobStore _jobStore;
    private readonly ILogger<HomeViewModel> _logger;

    /// <summary>Raised when the user activates a quick action; the shell maps
    /// the requested <see cref="NavTab"/> onto its router.</summary>
    public event EventHandler<NavTab>? NavigateRequested;

    /// <summary>Tenant host of the connected source, or a dash when nothing is
    /// connected. Never a baked-in tenant name.</summary>
    [ObservableProperty] private string _tenant = "—";

    [ObservableProperty] private string _sourceShort = "—";
    [ObservableProperty] private string _targetShort = "—";
    [ObservableProperty] private bool _ready;

    [ObservableProperty] private bool _isLoadingRecent;

    // ── Headline stat tiles ─────────────────────────────────────────────────
    // All four come from the job store. They used to be four literals written
    // straight into the XAML (291 / 1,4 M / 98,2 % / 34), which looked like
    // telemetry and was not.

    [ObservableProperty] private string _totalMigrations = "—";
    [ObservableProperty] private string _totalMigrationsHint = "";
    [ObservableProperty] private string _itemsMigrated = "—";
    [ObservableProperty] private string _successRate = "—";
    [ObservableProperty] private string _successRateHint = "30 derniers jours";
    [ObservableProperty] private string _listsMigrated = "—";

    public HomeViewModel(IJobStore jobStore, ILogger<HomeViewModel> logger)
    {
        _jobStore = jobStore;
        _logger = logger;
    }

    /// <summary>Greeting subtitle that adapts to whether both tenants are wired.</summary>
    public string ReadyMessage => Ready
        ? "Vos connexions source et cible sont établies. Vous pouvez lancer une migration ou auditer le périmètre."
        : "Configurez vos connexions source et cible pour démarrer.";

    public string ReadyLabel => Ready ? "Connexions établies" : "À configurer";

    public ObservableCollection<RecentActivity> RecentActivities { get; } = [];

    /// <summary>Drives the empty state on the "Activité récente" card.</summary>
    public bool HasRecentActivity => RecentActivities.Count > 0;

    partial void OnReadyChanged(bool value)
    {
        OnPropertyChanged(nameof(ReadyMessage));
        OnPropertyChanged(nameof(ReadyLabel));
    }

    [RelayCommand] private void GoConnections() => NavigateRequested?.Invoke(this, NavTab.Connection);
    [RelayCommand] private void GoMigration() => NavigateRequested?.Invoke(this, NavTab.Migration);
    [RelayCommand] private void GoForms() => NavigateRequested?.Invoke(this, NavTab.CustomForms);
    [RelayCommand] private void GoPowerPlatform() => NavigateRequested?.Invoke(this, NavTab.PowerPlatform);
    [RelayCommand] private void GoHistory() => NavigateRequested?.Invoke(this, NavTab.History);

    /// <summary>Push the current connection context onto the dashboard so the
    /// hero + footer reflect what the Connexions tab established.</summary>
    public void UpdateConnections(string sourceShort, string targetShort, bool ready)
    {
        SourceShort = string.IsNullOrEmpty(sourceShort) ? "—" : sourceShort;
        TargetShort = string.IsNullOrEmpty(targetShort) ? "—" : targetShort;
        Ready = ready;
    }

    /// <summary>Sets the workspace line from the connected source tenant.</summary>
    public void UpdateTenant(TenantConnection? source) =>
        Tenant = source?.SiteUrl.Host ?? "—";

    /// <summary>
    /// Reloads the recent-runs card from the job store. Called when the shell
    /// lands on Accueil and after each migration finishes, so the card never
    /// shows a stale picture of what the user just did.
    /// </summary>
    [RelayCommand]
    public async Task RefreshRecentAsync()
    {
        IsLoadingRecent = true;
        try
        {
            var jobs = await _jobStore.GetAllJobsAsync(CancellationToken.None).ConfigureAwait(true);

            var recent = jobs
                .OrderByDescending(j => j.StartedAt ?? j.CreatedAt)
                .Take(RecentCount)
                .ToList();

            var totals = await _jobStore.GetAggregatesAsync(CancellationToken.None).ConfigureAwait(true);
            ApplyAggregates(totals);

            RecentActivities.Clear();
            foreach (var job in recent)
            {
                // Counts come from the mapping table rather than a run report:
                // they survive a job that failed mid-flight, which is exactly
                // when the user most wants to see how far it got.
                var items = await _jobStore
                    .CountMappingsAsync(job.Id, MappingType.ItemId, CancellationToken.None).ConfigureAwait(true);
                var lists = await _jobStore
                    .CountMappingsAsync(job.Id, MappingType.ListId, CancellationToken.None).ConfigureAwait(true);

                RecentActivities.Add(ToActivity(job, lists, items));
            }
        }
        catch (Exception ex)
        {
            // A dashboard card must never take the app down; an empty card with
            // the failure logged is the right degradation.
            _logger.LogWarning(ex, "Could not load recent activity for the dashboard.");
            RecentActivities.Clear();
        }
        finally
        {
            IsLoadingRecent = false;
            OnPropertyChanged(nameof(HasRecentActivity));
        }
    }

    private void ApplyAggregates(JobAggregates a)
    {
        TotalMigrations = a.TotalJobs.ToString("N0", Culture);
        TotalMigrationsHint = a.JobsThisMonth > 0
            ? $"+{a.JobsThisMonth} ce mois-ci"
            : "aucune ce mois-ci";

        ItemsMigrated = FormatCompact(a.ItemsMigrated);
        ListsMigrated = a.ListsMigrated.ToString("N0", Culture);

        // A window with nothing finished has no success rate. Showing 0 % (or
        // 100 %) there would be inventing a number again, just a plausible one.
        if (a.SuccessRateLast30Days is { } rate)
        {
            SuccessRate = rate.ToString("P1", Culture);
            SuccessRateHint = $"sur {a.FinishedLast30Days} run(s), 30 derniers jours";
        }
        else
        {
            SuccessRate = "—";
            SuccessRateHint = "aucun run terminé sur 30 jours";
        }
    }

    private static readonly System.Globalization.CultureInfo Culture =
        System.Globalization.CultureInfo.GetCultureInfo("fr-FR");

    /// <summary>Compact form for the items tile: 1 4 M reads better than 1 428 933.</summary>
    private static string FormatCompact(int value) => value switch
    {
        >= 1_000_000 => (value / 1_000_000d).ToString("0.#", Culture) + " M",
        >= 10_000 => (value / 1_000d).ToString("0.#", Culture) + " k",
        _ => value.ToString("N0", Culture),
    };

    private static RecentActivity ToActivity(Job job, int lists, int items)
    {
        var (tone, label) = job.State switch
        {
            JobState.Completed when job.FailureReason is null => ("ok", "Réussi"),
            JobState.Completed => ("warn", "Partiel"),
            JobState.Failed => ("danger", "Échec"),
            JobState.Cancelled => ("warn", "Annulé"),
            JobState.Paused => ("warn", "En pause"),
            JobState.Running => ("warn", "En cours"),
            _ => ("idle", "Créé"),
        };

        var when = (job.StartedAt ?? job.CreatedAt).ToLocalTime();

        return new RecentActivity(
            Id: job.Id.ToString("N")[..6].ToUpperInvariant(),
            Kind: job.Name,
            Route: $"{ShortSite(job.Source)} → {ShortSite(job.Target)}",
            Volume: $"{items} item(s) · {lists} liste(s)",
            Date: when.ToString("d MMM yyyy · HH:mm"),
            Tone: tone,
            StatusLabel: label);
    }

    /// <summary>Last non-empty segment of the site URL, which is what users
    /// recognise ("PFJ-DEMO"), falling back to the host.</summary>
    private static string ShortSite(TenantConnection conn)
    {
        var segments = conn.SiteUrl.Segments
            .Select(s => s.Trim('/'))
            .Where(s => s.Length > 0 && !string.Equals(s, "sites", StringComparison.OrdinalIgnoreCase))
            .ToList();
        return segments.Count > 0 ? segments[^1] : conn.SiteUrl.Host;
    }
}

/// <summary>One row in the "Activité récente" card on the dashboard.</summary>
public sealed record RecentActivity(
    string Id, string Kind, string Route, string Volume, string Date, string Tone, string StatusLabel)
{
    public bool IsOk => Tone == "ok";
    public bool IsWarn => Tone == "warn";
    public bool IsDanger => Tone == "danger";
}
