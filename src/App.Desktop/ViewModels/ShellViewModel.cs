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
    private readonly HomeViewModel _home;
    private readonly ConnectionViewModel _connection;
    private readonly MigrationViewModel _migration;
    private readonly JobHistoryViewModel _history;
    private readonly PowerPlatformViewModel _powerPlatform;
    private readonly CustomFormMigrationViewModel _customForms;
    private readonly AuditViewModel _audit;
    private readonly AuditTrailViewModel _auditTrail;
    private readonly IndustrialisationViewModel _industrialisation;
    private readonly GovernanceViewModel _governance;
    private readonly PermissionsMatrixViewModel _permissionsMatrix;
    private readonly SettingsViewModel _settings;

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
    private NavTab _activeTab = NavTab.Home;

    /// <summary>Collapsed state of the grouped left sidebar. Toggled by the
    /// header collapse button; the sidebar animates between full + rail width.</summary>
    [ObservableProperty] private bool _isSidebarCollapsed;

    /// <summary>Breadcrumb shown above the page title in the topbar (e.g.
    /// "Migration", "Pilotage").</summary>
    [ObservableProperty] private string _activeCrumb = "LINKK Migration Studio";

    /// <summary>Large page title shown in the topbar for the active screen.</summary>
    [ObservableProperty] private string _activeTitle = "Accueil";

    /// <summary>Whether the source→target connbar shows in the topbar. Hidden
    /// on the Connexions + Paramètres screens where it would be redundant.</summary>
    [ObservableProperty] private bool _showConnBar = true;

    /// <summary>Compact site names (last path segment) for the connbar +
    /// sidebar footer summary, e.g. "PFJ-DEMO".</summary>
    [ObservableProperty] private string _sourceShort = "—";
    [ObservableProperty] private string _targetShort = "—";

    [RelayCommand] private void ToggleSidebar() => IsSidebarCollapsed = !IsSidebarCollapsed;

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
        HomeViewModel home,
        ConnectionViewModel connection,
        MigrationViewModel migration,
        JobHistoryViewModel history,
        PowerPlatformViewModel powerPlatform,
        CustomFormMigrationViewModel customForms,
        AuditViewModel audit,
        AuditTrailViewModel auditTrail,
        IndustrialisationViewModel industrialisation,
        GovernanceViewModel governance,
        PermissionsMatrixViewModel permissionsMatrix,
        SettingsViewModel settings)
    {
        _home = home;
        _connection = connection;
        _migration = migration;
        _history = history;
        _powerPlatform = powerPlatform;
        _customForms = customForms;
        _audit = audit;
        _auditTrail = auditTrail;
        _industrialisation = industrialisation;
        _governance = governance;
        _permissionsMatrix = permissionsMatrix;
        _settings = settings;

        // Dashboard quick actions route through the shell.
        _home.NavigateRequested += (_, tab) => Dispatcher.UIThread.Post(() => Navigate(tab));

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
            await _home.RefreshRecentAsync().ConfigureAwait(false);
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

    public void Initialize()
    {
        // Restore the saved accent before the first screen paints, so the app
        // doesn't flash indigo and then repaint in the user's colour.
        _settings.ApplyPersistedAccent();
        GoHome();
    }

    /// <summary>Central router used by the dashboard quick actions + cross-tab
    /// flows. Keeps the per-tab Go* commands as the single source of truth.</summary>
    public void Navigate(NavTab tab)
    {
        switch (tab)
        {
            case NavTab.Home: GoHome(); break;
            case NavTab.Connection: GoConnection(); break;
            case NavTab.Migration: if (CanGoMigration()) GoMigration(); else GoConnection(); break;
            case NavTab.CustomForms: GoCustomForms(); break;
            case NavTab.PowerPlatform: GoPowerPlatform(); break;
            case NavTab.History: GoHistory(); break;
            case NavTab.Industrialisation: GoIndustrialisation(); break;
            case NavTab.Audit: GoAudit(); break;
            case NavTab.AuditTrail: GoAuditTrail(); break;
            case NavTab.Governance: GoGovernance(); break;
            case NavTab.PermissionsMatrix: GoPermissionsMatrix(); break;
            case NavTab.Settings: GoSettings(); break;
        }
    }

    private void SetContext(NavTab tab, string crumb, string title)
    {
        ActiveTab = tab;
        ActiveCrumb = crumb;
        ActiveTitle = title;
        ShowConnBar = tab is not (NavTab.Connection or NavTab.Settings);
    }

    private void OnConnectionsChanged(object? sender, EventArgs e)
    {
        _migration.UpdateConnections(_connection.Source, _connection.Target);
        GoMigrationCommand.NotifyCanExecuteChanged();
        RecomputeConnectionStatus();
        // Keep governance VM in sync so its last-scan displays the right tenant.
        _governance.UpdateConnections(_connection.Source, _connection.Target);
        _permissionsMatrix.UpdateConnections(_connection.Source);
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

        SourceShort = src is null ? "—" : FormatShortLabel(src.SiteUrl);
        TargetShort = tgt is null ? "—" : FormatShortLabel(tgt.SiteUrl);
        _home.UpdateConnections(SourceShort, TargetShort, BothConnected);
        _home.UpdateTenant(src);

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

    /// <summary>Compact site name = last path segment (e.g. "/sites/PFJ-DEMO"
    /// → "PFJ-DEMO"), falling back to the host when there's no site path.</summary>
    private static string FormatShortLabel(Uri url)
    {
        var segs = url.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segs.Length == 0 ? url.Host : segs[^1];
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
    private void GoHome()
    {
        SetContext(NavTab.Home, "LINKK Migration Studio", "Accueil");
        CurrentPage = _home;
        // Fire-and-forget: the dashboard renders immediately and the recent-runs
        // card fills in. Awaiting here would stall navigation on a DB read.
        _ = _home.RefreshRecentAsync();
    }

    [RelayCommand]
    private void GoConnection()
    {
        SetContext(NavTab.Connection, "Préparation", "Connexions");
        CurrentPage = _connection;
    }

    [RelayCommand(CanExecute = nameof(CanGoMigration))]
    private void GoMigration()
    {
        SetContext(NavTab.Migration, "Migration", "Sites & Listes");
        CurrentPage = _migration;
        // Auto-load lists when entering Migration so the user doesn't have to click "Charger".
        _ = _migration.AutoLoadIfNeededAsync();
    }

    [RelayCommand]
    private void GoHistory()
    {
        SetContext(NavTab.History, "Pilotage", "Historique");
        CurrentPage = _history;
        _ = _history.RefreshAsync();
    }

    [RelayCommand]
    private void GoPowerPlatform()
    {
        SetContext(NavTab.PowerPlatform, "Migration · POC", "Power Platform");
        CurrentPage = _powerPlatform;
    }

    [RelayCommand]
    private void GoAudit()
    {
        _audit.UpdateConnections(_connection.Source, _connection.Target);
        SetContext(NavTab.Audit, "Pilotage", "Audit");
        CurrentPage = _audit;
    }

    [RelayCommand]
    private void GoAuditTrail()
    {
        SetContext(NavTab.AuditTrail, "Pilotage", "Journal d'audit");
        CurrentPage = _auditTrail;
        _ = _auditTrail.LoadAsync();
    }

    [RelayCommand]
    private void GoIndustrialisation()
    {
        SetContext(NavTab.Industrialisation, "Pilotage", "Industrialisation");
        CurrentPage = _industrialisation;
    }

    [RelayCommand]
    private void GoGovernance()
    {
        _governance.UpdateConnections(_connection.Source, _connection.Target);
        SetContext(NavTab.Governance, "Gouvernance", "Tenant");
        CurrentPage = _governance;
    }

    [RelayCommand]
    private void GoPermissionsMatrix()
    {
        SetContext(NavTab.PermissionsMatrix, "Gouvernance", "Matrice des permissions");
        CurrentPage = _permissionsMatrix;
        // The matrix reads the SOURCE site, so it follows the same connection
        // the migration flow uses - no second connection to set up.
        _permissionsMatrix.UpdateConnections(_connection.Source);
    }

    [RelayCommand]
    private void GoSettings()
    {
        SetContext(NavTab.Settings, "Configuration", "Paramètres");
        CurrentPage = _settings;
    }

    /// <summary>Switch to the standalone Power Apps custom-form migration
    /// tab. Doesn't require source/target connections — the view exposes
    /// its own env/site/list pickers backed by the Power Platform API +
    /// Microsoft Graph.</summary>
    [RelayCommand]
    private void GoCustomForms()
    {
        SetContext(NavTab.CustomForms, "Migration", "Formulaires Power Apps");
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
    Home,
    Connection,
    Migration,
    History,
    PowerPlatform,
    /// <summary>Standalone Power Apps custom-form migration view. Separate
    /// from the full SP migration so the user can move a form between two
    /// lists without setting up source/target connections + going through
    /// the wizard for the whole site.</summary>
    CustomForms,
    /// <summary>Audit de migrabilité — live, backed by IMigrabilityAuditService.</summary>
    Audit,
    /// <summary>Journal d'audit — live audit-trail view backed by IAuditTrail.</summary>
    AuditTrail,
    /// <summary>Industrialisation (batch migration) — "Bientôt" placeholder.</summary>
    Industrialisation,
    /// <summary>Paramètres screen (density, accent, migration toggles).</summary>
    Settings,
    /// <summary>Gouvernance — tenant scan screen (sites + groups snapshot).</summary>
    Governance,

    /// <summary>Matrice des permissions — read-only who-has-access-to-what
    /// across the source site.</summary>
    PermissionsMatrix,
}
