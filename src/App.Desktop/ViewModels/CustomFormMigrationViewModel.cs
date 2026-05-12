using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LINKK.Domain;
using LINKK.Workers.MigrationApi.ListCopy;
using LINKK.Workers.PowerPlatform;
using Microsoft.Extensions.Logging;

namespace LINKK.Desktop.ViewModels;

/// <summary>
/// Standalone "migrate one Power Apps custom form between two lists" tool.
/// Distinct from the integrated wizard:
///   - No source / target connections need to be set up via the
///     Connexions tab beforehand. The view exposes its own env / site /
///     list pickers backed by the Power Platform BAP API + Graph.
///   - One source list × one target list per run. Run again for another.
///
/// Backing services are the same as the integrated flow:
///   - <see cref="ICustomFormDetector"/> finds the source list's form
///   - <see cref="ICustomFormMigrator"/> performs the Migrate/Strip
///   - <see cref="IPowerPlatformDiscoveryService"/> enumerates envs +
///     SP site lists via Graph
/// </summary>
public partial class CustomFormMigrationViewModel : ViewModelBase
{
    private readonly IPowerPlatformDiscoveryService _ppDiscovery;
    private readonly ICustomFormDetector _formDetector;
    private readonly ICustomFormMigrator _formMigrator;
    private readonly ConnectionViewModel _connections;
    private readonly ILogger<CustomFormMigrationViewModel> _logger;

    public CustomFormMigrationViewModel(
        IPowerPlatformDiscoveryService ppDiscovery,
        ICustomFormDetector formDetector,
        ICustomFormMigrator formMigrator,
        ConnectionViewModel connections,
        ILogger<CustomFormMigrationViewModel> logger)
    {
        _ppDiscovery = ppDiscovery;
        _formDetector = formDetector;
        _formMigrator = formMigrator;
        _connections = connections;
        _logger = logger;

        // Refresh derived state whenever the Connections tab updates its
        // Source/Target. The standalone view exposes buttons that pull
        // those values into the local fields, so it needs to know when
        // they appear / disappear.
        _connections.ConnectionsChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasConnectedSource));
            OnPropertyChanged(nameof(HasConnectedTarget));
            OnPropertyChanged(nameof(ConnectedSourceUrl));
            OnPropertyChanged(nameof(ConnectedTargetUrl));
        };
    }

    /// <summary>Source connection set up on the Connexions tab, if any.
    /// Used to copy the working (TenantId, AppClientId) tuple over to
    /// the standalone view so SP REST uses the same admin-consented
    /// app registration the migration tool uses.</summary>
    public bool HasConnectedSource => _connections.Source is not null;
    public bool HasConnectedTarget => _connections.Target is not null;
    public string? ConnectedSourceUrl => _connections.Source?.SiteUrl.ToString();
    public string? ConnectedTargetUrl => _connections.Target?.SiteUrl.ToString();

    /// <summary>Copy the Source connection's URL + credentials over to
    /// the standalone source fields. Lets the user run the form pipeline
    /// against a site they've already authenticated to without re-typing
    /// the URL or going through MSAL a second time.</summary>
    [RelayCommand(CanExecute = nameof(HasConnectedSource))]
    private void UseConnectedSource()
    {
        if (_connections.Source is { } src)
        {
            SourceSiteUrl = src.SiteUrl.ToString();
            AppendLog($"Source reprise depuis Connexions : {src.SiteUrl}");
        }
    }

    [RelayCommand(CanExecute = nameof(HasConnectedTarget))]
    private void UseConnectedTarget()
    {
        if (_connections.Target is { } tgt)
        {
            TargetSiteUrl = tgt.SiteUrl.ToString();
            AppendLog($"Cible reprise depuis Connexions : {tgt.SiteUrl}");
        }
    }

    // ===== Environments (shared between source + target pickers) =====
    public ObservableCollection<PowerPlatformEnvironment> Environments { get; } = new();

    [ObservableProperty] private bool _isLoadingEnvironments;
    [ObservableProperty] private bool _hasLoadedEnvironments;

    // ===== Source =====
    // The source Power Platform environment is no longer surfaced as a
    // picker — we auto-detect it by scanning every env the user can see
    // and picking whichever one contains a FormApp bound to the selected
    // source list. Surfaced as DetectedSourceEnvironmentName so the user
    // sees what was resolved (or that nothing matched).
    [ObservableProperty] private string _sourceSiteUrl = "";
    [ObservableProperty] private string? _detectedSourceEnvironmentName;

    /// <summary>Lists on the source site (loaded from Graph). The user picks
    /// one as the form's parent list to migrate from.</summary>
    public ObservableCollection<SharePointListSummary> SourceLists { get; } = new();
    [ObservableProperty] private SharePointListSummary? _selectedSourceList;
    [ObservableProperty] private bool _isLoadingSourceLists;

    /// <summary>Form binding detected for <see cref="SelectedSourceList"/>.
    /// Populated automatically when the user picks a source list — we scan
    /// every env reachable to find the FormApp bound to that list GUID.</summary>
    [ObservableProperty] private CustomFormBinding? _detectedSourceForm;
    [ObservableProperty] private bool _isDetectingSourceForm;

    // ===== Target =====
    [ObservableProperty] private PowerPlatformEnvironment? _targetEnvironment;
    [ObservableProperty] private string _targetSiteUrl = "";
    public ObservableCollection<SharePointListSummary> TargetLists { get; } = new();
    [ObservableProperty] private SharePointListSummary? _selectedTargetList;
    [ObservableProperty] private bool _isLoadingTargetLists;

    // ===== Action choice =====
    [ObservableProperty] private CustomFormAction _action = CustomFormAction.Migrate;
    public bool IsActionMigrate
    {
        get => Action == CustomFormAction.Migrate;
        set { if (value) Action = CustomFormAction.Migrate; }
    }
    public bool IsActionStrip
    {
        get => Action == CustomFormAction.Strip;
        set { if (value) Action = CustomFormAction.Strip; }
    }
    partial void OnActionChanged(CustomFormAction value)
    {
        OnPropertyChanged(nameof(IsActionMigrate));
        OnPropertyChanged(nameof(IsActionStrip));
        RunCommand.NotifyCanExecuteChanged();
    }

    // ===== Run / progress =====
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private string _resultText = "";
    [ObservableProperty] private bool _hasResult;
    [ObservableProperty] private bool _lastRunSucceeded;
    public ObservableCollection<string> LogLines { get; } = new();

    /// <summary>Called by the shell when the user enters the tab. Idempotent
    /// (caches Environments). Auto-prefills source/target URLs and credentials
    /// from the Connexions tab when those are set — saves the user a click
    /// on "Reprendre" and avoids a second SP popup when the standalone
    /// view targets the same sites they've already authenticated to.</summary>
    public async Task InitializeAsync()
    {
        // Auto-prefill source/target FROM the Connexions tab — happens
        // every entry (not only the first), so changes the user made on
        // Connexions reflect immediately. We don't overwrite values the
        // user typed by hand on this tab; only fill blank slots.
        if (HasConnectedSource && string.IsNullOrWhiteSpace(SourceSiteUrl))
        {
            UseConnectedSource();
        }
        if (HasConnectedTarget && string.IsNullOrWhiteSpace(TargetSiteUrl))
        {
            UseConnectedTarget();
        }
        // Credentials inheritance is handled directly in BuildConnection
        // (which resolves live from _connections on every call) — no
        // separate priming step needed.

        if (HasLoadedEnvironments) return;
        IsLoadingEnvironments = true;
        try
        {
            var envs = await _ppDiscovery.ListEnvironmentsAsync(CancellationToken.None).ConfigureAwait(true);
            Environments.Clear();
            foreach (var e in envs.OrderByDescending(e => e.IsDefault).ThenBy(e => e.DisplayName))
            {
                Environments.Add(e);
            }
            // Target env defaults to the tenant's default env; the user
            // can change it. Source env is no longer picked manually —
            // auto-resolved on list selection.
            var def = Environments.FirstOrDefault(e => e.IsDefault) ?? Environments.FirstOrDefault();
            TargetEnvironment = def;
            HasLoadedEnvironments = true;
            StatusText = $"{Environments.Count} environnement(s) Power Platform chargé(s).";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to list Power Platform envs");
            StatusText = $"⚠ Échec du chargement des environnements : {ex.Message}";
        }
        finally
        {
            IsLoadingEnvironments = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanLoadSourceLists))]
    private async Task LoadSourceListsAsync()
    {
        var conn = BuildConnection(SourceSiteUrl);
        if (conn is null) return;
        await LoadListsAsync(conn, SourceLists, isSource: true).ConfigureAwait(true);
    }

    [RelayCommand(CanExecute = nameof(CanLoadTargetLists))]
    private async Task LoadTargetListsAsync()
    {
        var conn = BuildConnection(TargetSiteUrl);
        if (conn is null) return;
        await LoadListsAsync(conn, TargetLists, isSource: false).ConfigureAwait(true);
    }

    /// <summary>
    /// Build a TenantConnection from a URL, resolving credentials LIVE
    /// from <see cref="ConnectionViewModel"/> on every call:
    ///   1. If a connected Source/Target shares the URL's host, use ITS
    ///      live <see cref="TenantConnection.AppClientId"/> + TenantId.
    ///   2. Otherwise fall back to the persisted form-field strings —
    ///      these reflect the user's preferred app registration even
    ///      when no live TenantConnection is set this session.
    /// This kills the previous "hint state" bug where typing a brand
    /// new site URL silently reverted to <see cref="Guid.Empty"/>
    /// because the per-row hint mutation chain missed a path.
    /// </summary>
    private TenantConnection? BuildConnection(string urlText)
    {
        if (string.IsNullOrWhiteSpace(urlText)) return null;
        if (!Uri.TryCreate(urlText.Trim(), UriKind.Absolute, out var uri)) return null;

        Guid clientId = Guid.Empty;
        Guid tenantId = Guid.Empty;

        // 1) Live host match — exact host equality with Source / Target.
        var src = _connections.Source;
        var tgt = _connections.Target;
        if (src is not null && string.Equals(src.SiteUrl.Host, uri.Host, StringComparison.OrdinalIgnoreCase))
        {
            clientId = src.AppClientId;
            tenantId = src.TenantId;
        }
        else if (tgt is not null && string.Equals(tgt.SiteUrl.Host, uri.Host, StringComparison.OrdinalIgnoreCase))
        {
            clientId = tgt.AppClientId;
            tenantId = tgt.TenantId;
        }

        // 2) Fall back to persisted form strings (last-used app reg).
        //    Source side is preferred for source URLs, target for targets.
        if (clientId == Guid.Empty)
        {
            Guid.TryParse(_connections.SourceClientId, out clientId);
            if (clientId == Guid.Empty)
                Guid.TryParse(_connections.TargetClientId, out clientId);
        }
        if (tenantId == Guid.Empty)
        {
            Guid.TryParse(_connections.SourceTenantId, out tenantId);
            if (tenantId == Guid.Empty)
                Guid.TryParse(_connections.TargetTenantId, out tenantId);
        }

        return new TenantConnection
        {
            TenantId = tenantId,
            TenantDomain = uri.Host,
            SiteUrl = uri,
            AppClientId = clientId,
        };
    }

    /// <summary>
    /// Shared helper. Calls <see cref="IPowerPlatformDiscoveryService.ListSiteListsAsync"/>
    /// with a fully-formed TenantConnection so the SP REST auth path uses
    /// the right app registration in tenants where the default first-party
    /// app lacks SharePoint delegated permissions.
    /// </summary>
    private async Task LoadListsAsync(TenantConnection conn, ObservableCollection<SharePointListSummary> sink, bool isSource)
    {
        if (isSource) IsLoadingSourceLists = true; else IsLoadingTargetLists = true;
        try
        {
            var lists = await _ppDiscovery.ListSiteListsAsync(conn, CancellationToken.None).ConfigureAwait(true);
            sink.Clear();
            // Surface every list Graph returns, ordered by name. The
            // previous over-restrictive filter on WebTemplate kept only
            // <genericList|list> — Graph reports templates in various
            // shapes (genericList, GenericList, listsuite, microsoftforms,
            // etc.) and that filter silently emptied the dropdown for
            // many sites. We let the user pick anything; the detector
            // will simply find no form for non-list templates.
            foreach (var l in lists.OrderBy(l => l.DisplayName, StringComparer.OrdinalIgnoreCase))
            {
                sink.Add(l);
            }
            AppendLog(isSource
                ? $"{sink.Count} liste(s) chargée(s) sur le site source."
                : $"{sink.Count} liste(s) chargée(s) sur le site cible.");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to list site lists for {Url}", conn.SiteUrl);
            AppendLog($"⚠ Chargement des listes échoué : {ex.Message}");
        }
        finally
        {
            if (isSource) IsLoadingSourceLists = false; else IsLoadingTargetLists = false;
            RunCommand.NotifyCanExecuteChanged();
        }
    }

    private bool CanLoadSourceLists() => !string.IsNullOrWhiteSpace(SourceSiteUrl) && !IsLoadingSourceLists;
    private bool CanLoadTargetLists() => !string.IsNullOrWhiteSpace(TargetSiteUrl) && !IsLoadingTargetLists;

    /// <summary>
    /// On list selection, kick off auto-detection: scan every reachable
    /// Power Platform env for a FormApp bound to this list. Fire-and-
    /// forget — the UI binds to <see cref="IsDetectingSourceForm"/> for
    /// the spinner. We never block the picker thread.
    /// </summary>
    partial void OnSelectedSourceListChanged(SharePointListSummary? value)
    {
        DetectedSourceForm = null;
        DetectedSourceEnvironmentName = null;
        RunCommand.NotifyCanExecuteChanged();
        if (value is not null && !string.IsNullOrWhiteSpace(SourceSiteUrl))
        {
            _ = AutoDetectSourceFormAsync(value);
        }
    }

    partial void OnSelectedTargetListChanged(SharePointListSummary? value)
    {
        RunCommand.NotifyCanExecuteChanged();
    }

    /// <summary>
    /// Re-evaluate command CanExecute when the URL textbox changes —
    /// the Charger button enables/disables based on URL emptiness.
    /// Credentials no longer need a hint mutation: BuildConnection
    /// resolves them live from ConnectionViewModel on every call.
    /// </summary>
    partial void OnSourceSiteUrlChanged(string value)
    {
        LoadSourceListsCommand.NotifyCanExecuteChanged();
    }

    partial void OnTargetSiteUrlChanged(string value)
    {
        LoadTargetListsCommand.NotifyCanExecuteChanged();
        RunCommand.NotifyCanExecuteChanged();
    }

    /// <summary>
    /// SP-side detection: ask SharePoint whether the selected list has
    /// a Power Apps form bound to it. One REST call against the list's
    /// RootFolder property bag — no Power Apps API hit, no second MSAL
    /// popup. Updates <see cref="DetectedSourceForm"/> +
    /// <see cref="DetectedSourceEnvironmentName"/> on success.
    /// </summary>
    private async Task AutoDetectSourceFormAsync(SharePointListSummary list)
    {
        if (!Guid.TryParse(list.Id, out var listGuid))
        {
            AppendLog("⚠ ID de liste source non parsable en GUID.");
            return;
        }
        var conn = BuildConnection(SourceSiteUrl);
        if (conn is null)
        {
            AppendLog("⚠ URL source invalide pour la détection.");
            return;
        }
        IsDetectingSourceForm = true;
        try
        {
            AppendLog($"Détection du formulaire pour '{list.DisplayName}' (lecture du property bag SharePoint) …");
            var binding = await _formDetector
                .DetectFormForListAsync(conn, listGuid, CancellationToken.None)
                .ConfigureAwait(true);

            if (binding is not null)
            {
                DetectedSourceForm = binding;
                var env = Environments.FirstOrDefault(e => string.Equals(e.Id, binding.EnvironmentId, StringComparison.OrdinalIgnoreCase));
                DetectedSourceEnvironmentName = env?.DisplayName ?? binding.EnvironmentId;
                AppendLog($"✓ Formulaire détecté : « {binding.DisplayName} »"
                    + (string.IsNullOrEmpty(DetectedSourceEnvironmentName)
                        ? "."
                        : $" (env « {DetectedSourceEnvironmentName} »)."));
            }
            else
            {
                DetectedSourceForm = null;
                DetectedSourceEnvironmentName = null;
                AppendLog("Aucun formulaire Power Apps custom détecté pour cette liste (property bag SP vide).");
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Auto-detect source form failed");
            AppendLog($"⚠ Détection échouée : {ex.Message}");
        }
        finally
        {
            IsDetectingSourceForm = false;
            RunCommand.NotifyCanExecuteChanged();
        }
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task RunAsync()
    {
        if (SelectedTargetList is null || TargetEnvironment is null) return;
        if (!Guid.TryParse(SelectedTargetList.Id, out var targetListId))
        {
            AppendLog("⚠ ID de liste cible non parsable en GUID.");
            return;
        }
        IsRunning = true;
        HasResult = false;
        try
        {
            // Build target connection — credentials are resolved live from
            // ConnectionViewModel (matching host first, else persisted form).
            var syntheticTarget = BuildConnection(TargetSiteUrl);
            if (syntheticTarget is null)
            {
                AppendLog("⚠ URL cible invalide.");
                return;
            }

            CustomFormMigrationResult res;
            if (Action == CustomFormAction.Migrate)
            {
                if (DetectedSourceForm is null)
                {
                    AppendLog("⚠ Aucun formulaire source détecté — clique d'abord Détecter le formulaire.");
                    return;
                }
                AppendLog($"Migration : {DetectedSourceForm.DisplayName} → liste {SelectedTargetList.DisplayName} sur {TargetSiteUrl}");
                res = await _formMigrator.MigrateAsync(
                    DetectedSourceForm,
                    TargetEnvironment.Id,
                    syntheticTarget,
                    TargetSiteUrl.Trim(),
                    targetListId,
                    CancellationToken.None).ConfigureAwait(true);
            }
            else // Strip
            {
                AppendLog($"Strip : retrait du formulaire custom sur {SelectedTargetList.DisplayName} ({TargetSiteUrl})");
                res = await _formMigrator.StripAsync(
                    syntheticTarget,
                    targetListId,
                    CancellationToken.None).ConfigureAwait(true);
            }

            LastRunSucceeded = res.Succeeded;
            ResultText = res.Succeeded
                ? $"✓ {res.Phase} : {res.Message ?? "OK"}{(res.NewAppId is null ? "" : $" (nouvelle app {res.NewAppId})")}"
                : $"⚠ {res.Phase} : {res.Message ?? "—"}";
            HasResult = true;
            AppendLog(ResultText);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Custom form standalone run failed");
            LastRunSucceeded = false;
            ResultText = $"⚠ Exception : [{ex.GetType().Name}] {ex.Message}";
            HasResult = true;
            AppendLog(ResultText);
        }
        finally
        {
            IsRunning = false;
        }
    }

    private bool CanRun() =>
        !IsRunning
        && SelectedTargetList is not null
        && TargetEnvironment is not null
        && !string.IsNullOrWhiteSpace(TargetSiteUrl)
        && (Action == CustomFormAction.Strip || DetectedSourceForm is not null);


    private void AppendLog(string line)
    {
        var stamp = DateTime.Now.ToString("HH:mm:ss");
        LogLines.Add($"[{stamp}] {line}");
        // Cap the log to the most recent 200 lines so a runaway scan
        // doesn't bloat the UI. This is purely visual — the structured
        // log file still has everything.
        while (LogLines.Count > 200) LogLines.RemoveAt(0);
        StatusText = line;
    }
}
