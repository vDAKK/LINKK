using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace LINKK.Desktop.ViewModels;

/// <summary>
/// Shell with three nav tabs (ShareGate-inspired): Connexions → Migration → Historique.
/// Discovery, Assessment and Mappings are no longer top-level nav targets — they live as
/// inline panels inside Migration so the user never leaves the migration screen to browse,
/// analyze or remap. The view-models for those panels are still injected so MigrationView
/// can compose them.
/// </summary>
public partial class ShellViewModel : ViewModelBase
{
    private readonly ConnectionViewModel _connection;
    private readonly MigrationViewModel _migration;
    private readonly JobHistoryViewModel _history;
    private readonly PowerPlatformViewModel _powerPlatform;
    private readonly CustomFormMigrationViewModel _customForms;

    /// <summary>
    /// When a navigation flow started outside the Migration tab (e.g. the
    /// Power Platform "Cloner le site SP" button) wants the user dropped
    /// back to its origin after the migration completes, it sets this
    /// field. The MigrationCompleted handler consumes + clears it.
    /// </summary>
    private NavTab? _returnAfterMigration;

    [ObservableProperty]
    private ViewModelBase? _currentPage;

    [ObservableProperty]
    private NavTab _activeTab = NavTab.Connection;

    /// <summary>
    /// Both source and target connected — bound by the topbar to drive the
    /// brand-coloured tenant chip and the green dot on the Connexions tab.
    /// </summary>
    [ObservableProperty] private bool _bothConnected;

    /// <summary>Either source or target connected. Drives topbar chip visibility.</summary>
    [ObservableProperty] private bool _hasAnyConnection;

    /// <summary>
    /// Compact "src-host → tgt-host" label shown in the topbar tenant chip when
    /// at least one tenant is connected. Falls back to "—" placeholders so it
    /// reads naturally even when only one side is hooked up.
    /// </summary>
    [ObservableProperty] private string _connectionTag = "";

    /// <summary>Display label for the source site shown in the topbar
    /// (host + site path, e.g. "qiminfo365.sharepoint.com/sites/Sandbox").</summary>
    [ObservableProperty] private string _sourceLabel = "";

    /// <summary>Display label for the target site shown in the topbar.</summary>
    [ObservableProperty] private string _targetLabel = "";

    /// <summary>Full URL of the source site — opened in the system browser
    /// when the user clicks the source label in the topbar.</summary>
    [ObservableProperty] private string _sourceUrl = "";

    /// <summary>Full URL of the target site.</summary>
    [ObservableProperty] private string _targetUrl = "";

    [ObservableProperty] private bool _hasSource;
    [ObservableProperty] private bool _hasTarget;

    /// <summary>Toggles the About panel overlay in the shell. The panel is
    /// rendered as a Popup anchored to the topbar — no separate window. </summary>
    [ObservableProperty] private bool _isAboutOpen;

    /// <summary>Toggles the keyboard-shortcut help overlay. Bound to the
    /// "?" key gesture on the main window.</summary>
    [ObservableProperty] private bool _isShortcutsHelpOpen;

    /// <summary>Live list of visible toast messages, rendered bottom-right
    /// of the window. Each entry auto-dismisses 3.5 s after creation
    /// (5 s for errors so the user has time to read).</summary>
    public ObservableCollection<ToastViewModel> Toasts { get; } = [];

    public string AppVersion =>
        System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "—";

    [RelayCommand] private void OpenAbout() => IsAboutOpen = true;
    [RelayCommand] private void CloseAbout() => IsAboutOpen = false;
    [RelayCommand] private void OpenShortcutsHelp() => IsShortcutsHelpOpen = true;
    [RelayCommand] private void CloseShortcutsHelp() => IsShortcutsHelpOpen = false;

    /// <summary>Esc hotkey: close whichever modal/overlay is currently open.</summary>
    [RelayCommand]
    private void DismissOverlays()
    {
        IsAboutOpen = false;
        IsShortcutsHelpOpen = false;
    }

    /// <summary>
    /// Subscribe once to the global <see cref="ToastBus"/> and re-emit each
    /// message as a <see cref="ToastViewModel"/> in <see cref="Toasts"/>,
    /// auto-dismissing it after a type-dependent timeout. Marshals to the
    /// UI thread because callers can fire toasts from background work.
    /// </summary>
    private void SubscribeToToastBus()
    {
        ToastBus.Shown += (msg, type) =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                var toast = new ToastViewModel(msg, type);
                Toasts.Add(toast);
                var lifetime = type == ToastType.Error
                    ? TimeSpan.FromSeconds(5)
                    : TimeSpan.FromSeconds(3.5);
                DispatcherTimer.RunOnce(() =>
                {
                    Toasts.Remove(toast);
                }, lifetime);
            });
        };
    }

    public ShellViewModel(
        ConnectionViewModel connection,
        MigrationViewModel migration,
        JobHistoryViewModel history,
        PowerPlatformViewModel powerPlatform,
        CustomFormMigrationViewModel customForms)
    {
        _connection = connection;
        _migration = migration;
        _history = history;
        _powerPlatform = powerPlatform;
        _customForms = customForms;

        _connection.ConnectionsChanged += OnConnectionsChanged;
        _connection.ContinueToMigrationRequested += (_, _) => GoMigrationCommand.Execute(null);
        _history.ReplayRequested += OnReplayRequested;
        // Auto-refresh history after a run finishes so a user who switches
        // to the History tab right after Lancer sees the new entry without
        // having to click Rafraîchir. Also handle the "return to origin"
        // case: if a flow set _returnAfterMigration (e.g. Power Platform
        // clone-site), drop the user back there once the run is done.
        _migration.MigrationCompleted += async (_, _) =>
        {
            await _history.RefreshAsync().ConfigureAwait(false);
            if (_returnAfterMigration is { } target)
            {
                _returnAfterMigration = null;
                Dispatcher.UIThread.Post(() =>
                {
                    switch (target)
                    {
                        case NavTab.PowerPlatform: GoPowerPlatformCommand.Execute(null); break;
                        case NavTab.Connection: GoConnectionCommand.Execute(null); break;
                        case NavTab.History: GoHistoryCommand.Execute(null); break;
                        case NavTab.Migration: /* already there */ break;
                    }
                });
            }
        };
        // Power Platform → Connection cross-tab handoff for the SP-clone
        // flow. We pre-fill the source URL the user already authenticated
        // against on the PP side (read from the Site env var's source
        // value), remember to return to PP after migration, and switch
        // tabs immediately so the user doesn't have to find Connexions
        // themselves.
        _powerPlatform.SpCloneRequested += (_, sourceUrl) => StartSpCloneFromPowerPlatform(sourceUrl);
        SubscribeToToastBus();
    }

    /// <summary>
    /// Drive the cross-tab navigation from Power Platform → SP migration.
    /// Pre-populates the Connection tab's source URL with the URL detected
    /// on the PP side and remembers to navigate back to Power Platform
    /// once the migration completes.
    /// </summary>
    private void StartSpCloneFromPowerPlatform(string sourceUrl)
    {
        if (string.IsNullOrWhiteSpace(sourceUrl)) return;
        _returnAfterMigration = NavTab.PowerPlatform;
        _connection.SourceSiteUrl = sourceUrl.Trim();
        ToastBus.Show(
            "URL source SP pré-remplie. Connecte source + cible (ou crée le site cible), puis lance la migration — tu reviens automatiquement sur Power Platform ensuite.",
            ToastType.Info);
        GoConnectionCommand.Execute(null);
    }

    private void OnReplayRequested(object? sender, JobReplayRequestedEventArgs e)
    {
        // Switch to the Migration tab and ask the migration VM to apply the
        // recorded options + pre-select the lists from the previous run.
        // Connections aren't restored automatically: if the current Connexions
        // tab points at different sites than the original job, the replay
        // will use the CURRENT connections — the migration VM logs a warning
        // when the source/target tenant doesn't match the job.
        if (CanGoMigration())
        {
            GoMigrationCommand.Execute(null);
        }
        _migration.ApplyReplayAsync(e.Job, e.SourceListIds);
    }

    public void Initialize() => GoConnection();

    private void OnConnectionsChanged(object? sender, EventArgs e)
    {
        _migration.UpdateConnections(_connection.Source, _connection.Target);
        GoMigrationCommand.NotifyCanExecuteChanged();
        RecomputeConnectionStatus();
    }

    private void RecomputeConnectionStatus()
    {
        var src = _connection.Source;
        var tgt = _connection.Target;
        BothConnected = src is not null && tgt is not null;
        HasAnyConnection = src is not null || tgt is not null;
        HasSource = src is not null;
        HasTarget = tgt is not null;

        // Show host + site path, dropping the leading slash so it reads
        // "host/sites/Foo" cleanly. The full original URL is kept in
        // SourceUrl/TargetUrl for the click-through.
        SourceLabel = src is null ? "—" : FormatSiteLabel(src.SiteUrl);
        TargetLabel = tgt is null ? "—" : FormatSiteLabel(tgt.SiteUrl);
        SourceUrl = src?.SiteUrl.ToString() ?? "";
        TargetUrl = tgt?.SiteUrl.ToString() ?? "";

        ConnectionTag = (src, tgt) switch
        {
            (null, null) => "",
            ({ } s, null) => $"{s.SiteUrl.Host} → —",
            (null, { } t) => $"— → {t.SiteUrl.Host}",
            ({ } s, { } t) => $"{s.SiteUrl.Host} → {t.SiteUrl.Host}",
        };
    }

    private static string FormatSiteLabel(Uri url)
    {
        var path = url.AbsolutePath.TrimStart('/');
        return string.IsNullOrEmpty(path) ? url.Host : $"{url.Host}/{path}";
    }

    /// <summary>Open the source site URL in the system browser. Bound to the
    /// clickable source label in the topbar.</summary>
    [RelayCommand]
    private void OpenSourceInBrowser() => OpenInBrowser(SourceUrl);

    /// <summary>Open the target site URL in the system browser.</summary>
    [RelayCommand]
    private void OpenTargetInBrowser() => OpenInBrowser(TargetUrl);

    private static void OpenInBrowser(string url)
    {
        if (string.IsNullOrEmpty(url))
        {
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch
        {
            // Best-effort. If the OS can't launch a browser (sandbox, CI env),
            // the user can still read the URL from the label they just clicked.
        }
    }

    [RelayCommand]
    private void GoConnection()
    {
        ActiveTab = NavTab.Connection;
        CurrentPage = _connection;
    }

    [RelayCommand(CanExecute = nameof(CanGoMigration))]
    private void GoMigration()
    {
        ActiveTab = NavTab.Migration;
        CurrentPage = _migration;
        // Auto-load lists when entering Migration so the user doesn't have to click "Charger".
        _ = _migration.AutoLoadIfNeededAsync();
    }

    [RelayCommand]
    private void GoHistory()
    {
        ActiveTab = NavTab.History;
        CurrentPage = _history;
        _ = _history.RefreshAsync();
    }

    [RelayCommand]
    private void GoPowerPlatform()
    {
        ActiveTab = NavTab.PowerPlatform;
        CurrentPage = _powerPlatform;
    }

    /// <summary>Switch to the standalone Power Apps custom-form migration
    /// tab. Doesn't require source/target connections — the view exposes
    /// its own env/site/list pickers backed by the Power Platform API +
    /// Microsoft Graph.</summary>
    [RelayCommand]
    private void GoCustomForms()
    {
        ActiveTab = NavTab.CustomForms;
        CurrentPage = _customForms;
        // Lazy-load env list on first entry so the user lands on populated
        // dropdowns rather than waiting for them post-click.
        _ = _customForms.InitializeAsync();
    }

    private bool CanGoMigration() =>
        _connection.Source is not null && _connection.Target is not null;
}

public enum NavTab
{
    Connection,
    Migration,
    History,
    PowerPlatform,
    /// <summary>Standalone Power Apps custom-form migration view. Separate
    /// from the full SP migration so the user can move a form between two
    /// lists without setting up source/target connections + going through
    /// the wizard for the whole site.</summary>
    CustomForms,
}
