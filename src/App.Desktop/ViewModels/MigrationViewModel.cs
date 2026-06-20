using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LINKK.Application.Audit;
using LINKK.Application.Jobs;
using LINKK.Domain;
using LINKK.Workers.Discovery;
using LINKK.Workers.MigrationApi.ListCopy;
using LINKK.Workers.MigrationApi.SiteSchema;
using LINKK.Workers.Permissions;
using LINKK.Workers.PowerPlatform;
using Microsoft.Extensions.Logging;

namespace LINKK.Desktop.ViewModels;

public partial class MigrationViewModel : ViewModelBase
{
    private readonly IDiscoveryService _discovery;
    private readonly IListCopyService _listCopy;
    private readonly IMultiListCopyService _multiListCopy;
    private readonly IListDependencyAnalyzer _depAnalyzer;
    private readonly IPermissionsCopyService _permissions;
    private readonly ISiteSchemaCopyService _siteSchema;
    private readonly ISitePagesCopyService _sitePages;
    private readonly ISourceItemBrowser _itemBrowser;
    private readonly IJobStore _jobStore;
    private readonly ICustomFormDetector _formDetector;
    private readonly ICustomFormMigrator _formMigrator;
    private readonly IPowerPlatformDiscoveryService _ppDiscovery;
    private readonly AssessmentViewModel _assessment;
    private readonly MappingsViewModel _mappingsVm;
    private readonly IAuditTrail _audit;
    private readonly ILogger<MigrationViewModel> _logger;

    private TenantConnection? _source;
    private TenantConnection? _target;
    private CancellationTokenSource? _cts;
    private Job? _activeJob;
    private bool _hasAutoLoadedForCurrentSource;

    /// <summary>
    /// Lower-cased titles of every list/library currently present on the target site.
    /// Refreshed alongside source loading; used to flag <see cref="SelectableListItemViewModel.TargetExists"/>
    /// so the UI can warn about clashes before the user clicks Run.
    /// </summary>
    private readonly HashSet<string> _targetListTitles = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// (Id, Title) pairs of target lists, used to populate the per-row
    /// "destination" dropdown when a row is in ItemsOnly mode. Shared
    /// reference across every SelectableListItemViewModel so the
    /// XAML ComboBox can bind to <c>AvailableTargetLists</c> on the row.
    /// </summary>
    public ObservableCollection<TargetListChoice> AvailableTargetLists { get; } = new();

    public AssessmentViewModel Assessment => _assessment;
    public MappingsViewModel Mappings => _mappingsVm;

    [ObservableProperty] private bool _isLoadingLists;
    [ObservableProperty] private bool _isMigrating;
    [ObservableProperty] private bool _copyItems = true;
    [ObservableProperty] private bool _preserveVersions = true;
    [ObservableProperty] private bool _preserveAuthorEditor = true;
    [ObservableProperty] private bool _copyListPermissions = true;
    [ObservableProperty] private bool _copyItemPermissions;
    [ObservableProperty] private bool _copySitePermissions;
    [ObservableProperty] private bool _copySiteColumns = true;
    [ObservableProperty] private bool _copySiteContentTypes = true;
    [ObservableProperty] private bool _copySiteGroups = true;
    [ObservableProperty] private bool _copySiteBranding = true;
    [ObservableProperty] private bool _copyModernPages;
    [ObservableProperty] private bool _copySubSites;
    // CopySiteNavigation default is FALSE: PnP.Core 1.13's Web.Navigation
    // LoadAsync emits an unresolved {Id} REST URL that, even when caught,
    // leaves the shared PnPContext in a state where subsequent Web.* calls
    // (= every list copy that follows) fail with the same "Unresolved tokens"
    // error. Until we have a stable nav-copy path (likely RawRequestAsync or
    // a context-isolated helper) this stays opt-in with a warning.
    [ObservableProperty] private bool _copySiteNavigation;
    [ObservableProperty] private int _maxItems = 1000;
    [ObservableProperty] private string _conflictPolicy = "Skip";
    [ObservableProperty] private double _percentComplete;
    [ObservableProperty] private string _phase = "Ready";
    [ObservableProperty] private string _currentItem = "";
    [ObservableProperty] private string _resultText = "";
    [ObservableProperty] private string? _lastTargetUrl;
    [ObservableProperty] private string _sourceTag = "(no source)";
    [ObservableProperty] private string _targetTag = "(no target)";
    [ObservableProperty] private string _resolvedOrderText = "(aucune liste sélectionnée)";
    [ObservableProperty] private string _filterText = "";
    [ObservableProperty] private string _selectionSummary = "0 sélectionnée(s)";
    [ObservableProperty] private string _runEstimate = "";
    [ObservableProperty] private MigrationStep _currentStep = MigrationStep.Mode;

    /// <summary>
    /// Global migration mode. Drives the per-row sub-row visibility (target
    /// list dropdown / OData filter / item picker only show in ItemsOnly)
    /// and the per-row override built before sending to MultiListCopyService —
    /// every selected list inherits this mode unless we add a per-list
    /// advanced override later.
    /// </summary>
    [ObservableProperty] private ListCopyMode _mode = ListCopyMode.StructureAndContent;

    /// <summary>
    /// True when the global mode is ItemsOnly. Two-way bindable — assigning
    /// true flips <see cref="Mode"/> to ItemsOnly, false flips it to
    /// StructureAndContent. Used by the Step 1 "Items uniquement" radio
    /// card and by Step 2 row template visibility bindings.
    /// </summary>
    public bool IsItemsOnlyMode
    {
        get => Mode == ListCopyMode.ItemsOnly;
        set
        {
            var newMode = value ? ListCopyMode.ItemsOnly : ListCopyMode.StructureAndContent;
            if (newMode != Mode) Mode = newMode;
        }
    }

    /// <summary>
    /// True when the global mode is StructureAndContent. Inverse of
    /// <see cref="IsItemsOnlyMode"/>, exposed as its own get/set property
    /// so the Step 1 "Structure + contenu" radio card can two-way bind
    /// without relying on the non-writable <c>!</c> operator.
    /// </summary>
    public bool IsStructureAndContentMode
    {
        get => Mode == ListCopyMode.StructureAndContent;
        set
        {
            var newMode = value ? ListCopyMode.StructureAndContent : ListCopyMode.ItemsOnly;
            if (newMode != Mode) Mode = newMode;
        }
    }

    partial void OnModeChanged(ListCopyMode value)
    {
        OnPropertyChanged(nameof(IsItemsOnlyMode));
        OnPropertyChanged(nameof(IsStructureAndContentMode));
        // Push the global mode to every row so existing per-row code keeps
        // working (the override builder still reads s.IsItemsOnly). The
        // per-row UI no longer exposes its own checkbox.
        foreach (var s in SourceLists)
        {
            s.IsItemsOnly = value == ListCopyMode.ItemsOnly;
        }
        // The next-step destination depends on Mode (ItemsMapping is only
        // reachable in ItemsOnly), so the Suivant button's enable state on
        // Step 2 should re-evaluate immediately.
        GoNextStepCommand.NotifyCanExecuteChanged();
        RecomputeActiveOptionTags();
    }

    /// <summary>Number of currently-selected source rows. Drives the big "LISTES"
    /// counter on the preview rail.</summary>
    [ObservableProperty] private int _selectedCount;

    /// <summary>Pretty-printed sum of source item counts across the selection
    /// (thin-space thousand separator). Drives the "ITEMS" counter on the rail.</summary>
    [ObservableProperty] private string _estimatedItemCount = "0";

    /// <summary>True when at least one selected row clashes with an existing
    /// target list title — surfaces the warning block on the preview rail.</summary>
    [ObservableProperty] private bool _hasClashes;

    /// <summary>Human-readable clash count for the warning block ("1 conflit détecté").</summary>
    [ObservableProperty] private string _clashSummary = "";

    /// <summary>True after the migration produces a <see cref="ResultText"/> —
    /// drives the "RÉSULTAT" panel visibility on the preview rail.</summary>
    [ObservableProperty] private bool _hasResult;

    /// <summary>Live list of "what's enabled" chip labels — recomputed every
    /// time a Copy* / Preserve* toggle flips. Bound to a WrapPanel-backed
    /// ItemsControl so the preview rail reads as a glance summary.</summary>
    public ObservableCollection<string> ActiveOptionTags { get; } = [];

    /// <summary>
    /// Final state of the most recent run. Drives the outcome banner colour
    /// (success / partial / failure / cancelled) at the top of the preview
    /// rail once a run completes — the user previously had to read the
    /// "x/y OK" string in <see cref="ResultText"/> to figure out whether the
    /// migration actually worked.
    /// </summary>
    [ObservableProperty] private MigrationOutcome _outcome = MigrationOutcome.None;

    public bool IsOutcomeSuccess => Outcome == MigrationOutcome.Success;
    public bool IsOutcomePartial => Outcome == MigrationOutcome.PartialFailure;
    public bool IsOutcomeFailure => Outcome == MigrationOutcome.Failure;
    public bool IsOutcomeCancelled => Outcome == MigrationOutcome.Cancelled;

    public string OutcomeTitle => Outcome switch
    {
        MigrationOutcome.Success => "Migration terminée avec succès",
        MigrationOutcome.PartialFailure => "Migration partiellement réussie",
        MigrationOutcome.Failure => "Échec de la migration",
        MigrationOutcome.Cancelled => "Migration annulée",
        _ => "",
    };

    partial void OnOutcomeChanged(MigrationOutcome value)
    {
        OnPropertyChanged(nameof(IsOutcomeSuccess));
        OnPropertyChanged(nameof(IsOutcomePartial));
        OnPropertyChanged(nameof(IsOutcomeFailure));
        OnPropertyChanged(nameof(IsOutcomeCancelled));
        OnPropertyChanged(nameof(OutcomeTitle));
    }

    /// <summary>True on the very first wizard step — hides the Précédent button.</summary>
    public bool IsFirstStep => CurrentStep == MigrationStep.Mode;

    /// <summary>True on the very last wizard step — hides the Suivant button (the Lancer button on the rail takes over).</summary>
    public bool IsLastStep => CurrentStep == MigrationStep.Options;

    /// <summary>True when Step 1 is current. Drives the IsVisible binding on the Mode card stack.</summary>
    public bool IsOnModeStep => CurrentStep == MigrationStep.Mode;
    /// <summary>True when Step 2 is current. Drives the IsVisible binding on the Selection grid.</summary>
    public bool IsOnSelectionStep => CurrentStep == MigrationStep.Selection;
    /// <summary>True when the ItemsMapping step is current (ItemsOnly mode only).</summary>
    public bool IsOnItemsMappingStep => CurrentStep == MigrationStep.ItemsMapping;
    /// <summary>True when the Options step is current. Drives the IsVisible binding on the Options accordion.</summary>
    public bool IsOnOptionsStep => CurrentStep == MigrationStep.Options;

    /// <summary>
    /// Drives the ProgressBar's <c>IsIndeterminate</c>: true while migration is
    /// running but no per-item progress has been reported yet (= during the
    /// site-level steps + first item enqueue), so the bar shows the moving stripes
    /// animation instead of looking frozen at 0%. Flips to false (= determinate)
    /// as soon as items start reporting actual progress.
    /// </summary>
    public bool IsProgressIndeterminate => IsMigrating && PercentComplete < 1.0;

    /// <summary>Master collection of every source list/library returned by Discovery.</summary>
    public ObservableCollection<SelectableListItemViewModel> SourceLists { get; } = [];

    /// <summary>
    /// Filtered view bound to the UI list. Recomputed when <see cref="FilterText"/>
    /// changes or the master collection is reloaded. Always a subset of <see cref="SourceLists"/>.
    /// </summary>
    public ObservableCollection<SelectableListItemViewModel> FilteredSourceLists { get; } = [];

    public ObservableCollection<string> LogLines { get; } = [];
    public IReadOnlyList<string> ConflictPolicies { get; } = ["Skip", "Overwrite", "Rename"];

    public MigrationViewModel(
        IDiscoveryService discovery,
        IListCopyService listCopy,
        IMultiListCopyService multiListCopy,
        IListDependencyAnalyzer depAnalyzer,
        IPermissionsCopyService permissions,
        ISiteSchemaCopyService siteSchema,
        ISitePagesCopyService sitePages,
        ISourceItemBrowser itemBrowser,
        IJobStore jobStore,
        ICustomFormDetector formDetector,
        ICustomFormMigrator formMigrator,
        IPowerPlatformDiscoveryService ppDiscovery,
        AssessmentViewModel assessment,
        MappingsViewModel mappings,
        IAuditTrail audit,
        ILogger<MigrationViewModel> logger)
    {
        _discovery = discovery;
        _listCopy = listCopy;
        _multiListCopy = multiListCopy;
        _depAnalyzer = depAnalyzer;
        _permissions = permissions;
        _siteSchema = siteSchema;
        _sitePages = sitePages;
        _itemBrowser = itemBrowser;
        _jobStore = jobStore;
        _formDetector = formDetector;
        _formMigrator = formMigrator;
        _ppDiscovery = ppDiscovery;
        _assessment = assessment;
        _mappingsVm = mappings;
        _audit = audit;
        _logger = logger;

        LoadPersistedToggles();
        RecomputeActiveOptionTags();
    }

    // ===== Power Apps custom-form scan (Phase 1bis) ============================
    //
    // The scan command is exposed on the Selection step. It walks every Power
    // Platform env the signed-in user can see and matches FormApps to the
    // currently-loaded source lists by site URL + list GUID. Results land on
    // each row's <see cref="SelectableListItemViewModel.CustomForm"/>; the
    // UI badge + form-action dropdown bind to that.

    /// <summary>True while the scan command is running. Drives the spinner +
    /// disables the Scan button so we don't enqueue overlapping scans.</summary>
    [ObservableProperty] private bool _isScanningForms;

    /// <summary>True after at least one scan run, regardless of how many
    /// bindings were found. Used by the UI to switch the "Scanner les
    /// formulaires" button into a re-scan affordance after the first run.</summary>
    [ObservableProperty] private bool _hasScannedForms;

    /// <summary>Number of selected source lists with a detected custom form.
    /// Drives the "X formulaire(s) détecté(s)" pill on the preview rail.</summary>
    [ObservableProperty] private int _detectedFormCount;

    /// <summary>Target Power Platform environments available for re-publishing
    /// migrated form-apps. Populated on first entry to the FormsMapping step.
    /// One entry per env the user can see; "(Default)" is preselected.</summary>
    public ObservableCollection<PowerPlatformEnvironment> AvailableTargetFormEnvironments { get; } = new();

    /// <summary>User-picked destination env for the migrated form-apps. All
    /// selected forms in Migrate mode are republished to the same env — most
    /// teams keep all SP form-apps on the same env so per-list env picking
    /// would be overkill. Auto-set to the default env on first load.</summary>
    [ObservableProperty] private PowerPlatformEnvironment? _selectedTargetFormEnvironment;

    /// <summary>True when at least one selected list has a detected form. The
    /// FormsMapping wizard step is auto-skipped when false; the badge column
    /// on the selection grid also hides itself to keep the layout clean.</summary>
    public bool HasAnyDetectedForm => SourceLists.Any(s => s.HasCustomForm);

    /// <summary>True when at least one *selected* (= chosen for migration)
    /// list has a detected form. Drives the FormsMapping step's auto-insert
    /// decision in the wizard navigation logic.</summary>
    public bool HasSelectedListsWithForms =>
        SourceLists.Any(s => s.IsSelected && s.HasCustomForm);

    /// <summary>
    /// Scan every Power Platform env reachable by the user, then assign a
    /// <see cref="CustomFormBinding"/> to each source row whose list GUID
    /// shows up in the result. Idempotent — re-running clears prior bindings
    /// before reassigning, so an app that was deleted between scans disappears
    /// from the grid.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanScanForms))]
    public async Task ScanCustomFormsAsync()
    {
        if (_source is null || SourceLists.Count == 0) return;
        IsScanningForms = true;
        try
        {
            // ScanAllEnvironmentsAsync may trigger MSAL interactive auth on
            // first call (BAP / PowerApps scopes). We do this on-demand —
            // never silently in the background — so the popup is tied to
            // a user click rather than a window appearing on app start.
            var siteUrl = _source.SiteUrl.ToString();
            AppendLog($"Scan des formulaires Power Apps custom sur {siteUrl} …");
            var bindings = await _formDetector
                .ScanAllEnvironmentsAsync(siteUrl, CancellationToken.None)
                .ConfigureAwait(true);

            int hits = 0;
            foreach (var row in SourceLists)
            {
                if (row.Item.ListId is Guid id && bindings.TryGetValue(id, out var binding))
                {
                    row.CustomForm = binding;
                    // Default action: leave it alone. The user explicitly
                    // picks Migrate / Strip in the FormsMapping wizard step.
                    row.FormAction = CustomFormAction.None;
                    hits++;
                }
                else
                {
                    row.CustomForm = null;
                }
            }
            DetectedFormCount = hits;
            HasScannedForms = true;
            OnPropertyChanged(nameof(HasAnyDetectedForm));
            OnPropertyChanged(nameof(HasSelectedListsWithForms));
            AppendLog(hits == 0
                ? "Aucun formulaire Power Apps custom détecté sur les listes source."
                : $"{hits} formulaire(s) Power Apps custom détecté(s).");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Custom form scan failed");
            AppendLog($"⚠ Scan des formulaires échoué : {ex.Message}");
        }
        finally
        {
            IsScanningForms = false;
        }
    }

    private bool CanScanForms() =>
        _source is not null && SourceLists.Count > 0 && !IsScanningForms;

    /// <summary>
    /// Populate <see cref="AvailableTargetFormEnvironments"/> from the BAP
    /// API. Called when the user navigates into the FormsMapping wizard
    /// step — the env list is small (typically <10 per tenant) so we do
    /// it lazily rather than on app start.
    /// </summary>
    public async Task LoadTargetFormEnvironmentsAsync()
    {
        if (AvailableTargetFormEnvironments.Count > 0) return; // cached
        try
        {
            var envs = await _ppDiscovery.ListEnvironmentsAsync(CancellationToken.None).ConfigureAwait(true);
            AvailableTargetFormEnvironments.Clear();
            foreach (var e in envs.OrderByDescending(e => e.IsDefault).ThenBy(e => e.DisplayName))
            {
                AvailableTargetFormEnvironments.Add(e);
            }
            // Preselect the tenant's default env — that's where most form-apps
            // end up unless the user has a strict naming convention.
            SelectedTargetFormEnvironment = AvailableTargetFormEnvironments.FirstOrDefault(e => e.IsDefault)
                ?? AvailableTargetFormEnvironments.FirstOrDefault();
        }
        catch (Exception ex)
        {
            AppendLog($"⚠ Liste des environnements Power Platform échouée : {ex.Message}");
        }
    }

    /// <summary>
    /// Where the toggle state file lives. Single-user app, so a flat JSON
    /// file in the OS-specific app-data folder is plenty (no Sqlite for
    /// pure UI preferences).
    /// </summary>
    private static string TogglesPath
    {
        get
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LINKK");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "toggles.json");
        }
    }

    private sealed record PersistedToggles(
        bool? CopyItems, bool? PreserveVersions, bool? PreserveAuthorEditor,
        bool? CopyListPermissions, bool? CopyItemPermissions, bool? CopySitePermissions,
        bool? CopySiteColumns, bool? CopySiteContentTypes, bool? CopySiteGroups,
        bool? CopySiteBranding, bool? CopyModernPages, bool? CopySubSites, bool? CopySiteNavigation,
        int? MaxItems, string? ConflictPolicy);

    /// <summary>
    /// Restore the user's last toggle/dropdown state from disk so opening
    /// the app doesn't reset choices on every launch.
    /// </summary>
    private void LoadPersistedToggles()
    {
        try
        {
            if (!File.Exists(TogglesPath)) return;
            var json = File.ReadAllText(TogglesPath);
            var t = System.Text.Json.JsonSerializer.Deserialize<PersistedToggles>(json);
            if (t is null) return;

            if (t.CopyItems is { } v1) CopyItems = v1;
            if (t.PreserveVersions is { } v2) PreserveVersions = v2;
            if (t.PreserveAuthorEditor is { } v3) PreserveAuthorEditor = v3;
            if (t.CopyListPermissions is { } v4) CopyListPermissions = v4;
            if (t.CopyItemPermissions is { } v5) CopyItemPermissions = v5;
            if (t.CopySitePermissions is { } v6) CopySitePermissions = v6;
            if (t.CopySiteColumns is { } v7) CopySiteColumns = v7;
            if (t.CopySiteContentTypes is { } v8) CopySiteContentTypes = v8;
            if (t.CopySiteGroups is { } v9) CopySiteGroups = v9;
            if (t.CopySiteBranding is { } v10) CopySiteBranding = v10;
            if (t.CopyModernPages is { } v11) CopyModernPages = v11;
            if (t.CopySubSites is { } v12) CopySubSites = v12;
            if (t.CopySiteNavigation is { } v13) CopySiteNavigation = v13;
            if (t.MaxItems is { } v14) MaxItems = v14;
            if (!string.IsNullOrEmpty(t.ConflictPolicy)) ConflictPolicy = t.ConflictPolicy;
        }
        catch
        {
            // Corrupt or unreadable file — fall back to compiled defaults.
        }
    }

    private void PersistToggles()
    {
        try
        {
            var t = new PersistedToggles(
                CopyItems, PreserveVersions, PreserveAuthorEditor,
                CopyListPermissions, CopyItemPermissions, CopySitePermissions,
                CopySiteColumns, CopySiteContentTypes, CopySiteGroups,
                CopySiteBranding, CopyModernPages, CopySubSites, CopySiteNavigation,
                MaxItems, ConflictPolicy);
            File.WriteAllText(TogglesPath, System.Text.Json.JsonSerializer.Serialize(t));
        }
        catch
        {
            // Non-critical — losing the next-launch state is annoying but not fatal.
        }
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
            FilteredSourceLists.Clear();
            _targetListTitles.Clear();
            FilterText = "";
            UpdateSelectionSummary();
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
    /// <summary>
    /// Apply a previous job's configuration to the current Migration view —
    /// re-select the same lists and re-apply the recorded JobOptions. The
    /// user then just has to click Lancer to replay. Source/target are NOT
    /// reconnected here: this assumes the user is already connected to
    /// either the same sites or compatible ones. A mismatch is logged but
    /// not blocking.
    /// </summary>
    public async void ApplyReplayAsync(Job sourceJob, IReadOnlyList<Guid> sourceListIds)
    {
        try
        {
            // Make sure the source-list table is populated before we try to
            // tick checkboxes — the user may have just landed on Migration.
            await AutoLoadIfNeededAsync().ConfigureAwait(true);

            // Connection mismatch hint: SiteUrl differing means the replay
            // will run against a different scope than the original job.
            if (_source is not null && !Uri.Equals(_source.SiteUrl, sourceJob.Source.SiteUrl))
            {
                AppendLog($"⚠ Rejeu : la connexion source actuelle ({_source.SiteUrl}) diffère du job d'origine ({sourceJob.Source.SiteUrl}). Les listes seront cochées par GUID — vérifie que les noms correspondent.");
            }

            // Restore options. Job persists PreserveVersions + OnConflict;
            // the rest of the toggles are transient and stay at the user's
            // current state — that matches how a re-run would behave anyway.
            PreserveVersions = sourceJob.Options.PreserveVersions;
            ConflictPolicy = sourceJob.Options.OnConflict.ToString();

            // Pre-select lists: clear current selection, then tick every
            // row whose ListId matches. Lists from the original job that
            // no longer exist on the current source are silently skipped.
            foreach (var row in SourceLists)
            {
                row.IsSelected = false;
                row.IsAutoIncluded = false;
            }
            var wantedIds = sourceListIds.ToHashSet();
            int matched = 0;
            foreach (var row in SourceLists)
            {
                if (row.Item.ListId is Guid id && wantedIds.Contains(id))
                {
                    row.IsSelected = true;
                    matched++;
                }
            }
            UpdateSelectionSummary();
            AppendLog($"Rejeu préparé : {matched}/{wantedIds.Count} liste(s) du job précédent retrouvée(s) sur la source actuelle. Clique Lancer pour démarrer.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Replay setup failed");
            AppendLog($"⚠ Préparation du rejeu échouée : {ex.Message}");
        }
    }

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
            // Kick off target enumeration in parallel — the result powers the
            // "exists on target" clash-hint pill on each row. If it fails we
            // still load the source successfully; just no clash hints.
            var targetTask = LoadTargetTitlesAsync();

            var items = await _discovery.EnumerateListsAsync(_source, CancellationToken.None).ConfigureAwait(true);
            foreach (var prev in SourceLists)
            {
                prev.PropertyChanged -= OnSelectableChanged;
            }
            SourceLists.Clear();
            foreach (var i in items)
            {
                var vm = new SelectableListItemViewModel(i);
                vm.AvailableTargetLists = AvailableTargetLists;
                vm.PropertyChanged += OnSelectableChanged;
                SourceLists.Add(vm);
            }
            ApplyFilter();
            UpdateSelectionSummary();

            await targetTask.ConfigureAwait(true);
            RefreshTargetExistsHints();
            // Pre-fill SelectedTargetList for any row that already has a
            // matching target by title — saves a click when the user
            // flips the row to ItemsOnly later.
            AutoMatchTargetListsByTitle();

            AppendLog($"Loaded {SourceLists.Count} lists from source ({_targetListTitles.Count} on target).");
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

    private async Task LoadTargetTitlesAsync()
    {
        _targetListTitles.Clear();
        AvailableTargetLists.Clear();
        if (_target is null)
        {
            return;
        }
        try
        {
            var targetItems = await _discovery.EnumerateListsAsync(_target, CancellationToken.None).ConfigureAwait(true);
            foreach (var t in targetItems.OrderBy(t => t.Title, StringComparer.OrdinalIgnoreCase))
            {
                _targetListTitles.Add(t.Title);
                if (t.ListId is { } guid && guid != Guid.Empty)
                {
                    AvailableTargetLists.Add(new TargetListChoice(guid, t.Title));
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not enumerate target lists for clash detection — clash hints disabled.");
        }
    }

    /// <summary>
    /// Walks every loaded source row and updates <see cref="SelectableListItemViewModel.TargetExists"/>
    /// against the cached set of target list titles. The match uses each row's
    /// <c>TargetTitle</c> (after the user's optional rename) — so the clash hint
    /// reflects what would actually happen on Run. An empty TargetTitle behaves
    /// at run-time as "use source title", so we check against that instead.
    /// </summary>
    /// <summary>
    /// For each source row, if the target site has a list with the same
    /// title, pre-select it as <see cref="SelectableListItemViewModel.SelectedTargetList"/>.
    /// The user can override via the dropdown when they flip a row to
    /// ItemsOnly mode. Only sets when not already set so a manual choice
    /// from a previous load isn't clobbered.
    /// </summary>
    private void AutoMatchTargetListsByTitle()
    {
        if (AvailableTargetLists.Count == 0) return;
        var byTitle = AvailableTargetLists.ToDictionary(t => t.Title, t => t, StringComparer.OrdinalIgnoreCase);
        foreach (var row in SourceLists)
        {
            if (row.SelectedTargetList is not null) continue;
            var key = row.EffectiveTargetTitleOverride ?? row.Item.Title;
            if (key is not null && byTitle.TryGetValue(key, out var match))
            {
                row.SelectedTargetList = match;
            }
        }
    }

    private void RefreshTargetExistsHints()
    {
        foreach (var row in SourceLists)
        {
            row.TargetExists = ComputeTargetExists(row);
        }
    }

    private bool ComputeTargetExists(SelectableListItemViewModel row)
    {
        var name = (row.TargetTitle ?? "").Trim();
        if (string.IsNullOrEmpty(name))
        {
            // Empty rename → SP will use the source title — clash-check against that.
            name = row.Title;
        }
        return _targetListTitles.Contains(name);
    }

    /// <summary>
    /// Refresh <see cref="FilteredSourceLists"/> based on <see cref="FilterText"/>. The
    /// match is case-insensitive on Title; an empty filter shows everything.
    /// </summary>
    private void ApplyFilter()
    {
        FilteredSourceLists.Clear();
        var filter = (FilterText ?? "").Trim();
        IEnumerable<SelectableListItemViewModel> source = SourceLists;
        if (filter.Length > 0)
        {
            source = SourceLists.Where(l => l.Title.Contains(filter, StringComparison.OrdinalIgnoreCase));
        }
        foreach (var item in source)
        {
            FilteredSourceLists.Add(item);
        }
    }

    partial void OnFilterTextChanged(string value)
    {
        ApplyFilter();
        OnPropertyChanged(nameof(HasFilter));
    }

    /// <summary>True when a non-empty filter is active. Drives the visibility
    /// of the "Cocher les filtrés" button — that command is only meaningful
    /// when a filter is restricting the table.</summary>
    public bool HasFilter => !string.IsNullOrWhiteSpace(FilterText);

    private void UpdateSelectionSummary()
    {
        var selected = SourceLists.Where(l => l.IsSelected).ToList();
        var n = selected.Count;
        SelectionSummary = n switch
        {
            0 => "0 sélectionnée",
            1 => "1 sélectionnée",
            _ => $"{n} sélectionnées",
        };
        RunEstimate = ComputeRunEstimate(selected);

        // Preview-rail counters — kept in sync with the same selection snapshot.
        SelectedCount = n;
        long itemTotal = 0;
        foreach (var s in selected)
        {
            if (s.Item.ItemCount is int c && c > 0)
            {
                itemTotal += c;
            }
        }
        EstimatedItemCount = FormatThousand(itemTotal);

        var clashes = selected.Count(s => s.TargetExists);
        HasClashes = clashes > 0;
        ClashSummary = clashes switch
        {
            0 => "",
            1 => "1 liste existe déjà sur la cible",
            _ => $"{clashes} listes existent déjà sur la cible",
        };
    }

    private static string FormatThousand(long n) =>
        n.ToString("#,##0", System.Globalization.CultureInfo.InvariantCulture).Replace(",", " ");

    /// <summary>
    /// Refresh the chip list shown on the preview rail. Called every time one
    /// of the migration toggles flips. The order matches the form sections so
    /// the chips read top-to-bottom in the same logical grouping the user just
    /// configured.
    /// </summary>
    private void RecomputeActiveOptionTags()
    {
        ActiveOptionTags.Clear();
        if (CopySiteColumns) ActiveOptionTags.Add("Colonnes site");
        if (CopySiteContentTypes) ActiveOptionTags.Add("Content types");
        if (CopySiteNavigation) ActiveOptionTags.Add("Navigation");
        if (CopySiteBranding) ActiveOptionTags.Add("Branding");
        if (CopyModernPages) ActiveOptionTags.Add("Pages");
        if (CopySubSites) ActiveOptionTags.Add("Sous-sites");
        if (CopyItems) ActiveOptionTags.Add("Items");
        if (PreserveVersions) ActiveOptionTags.Add("Versions");
        if (PreserveAuthorEditor) ActiveOptionTags.Add("Author/Editor");
        if (CopySiteGroups) ActiveOptionTags.Add("Groupes");
        if (CopyListPermissions) ActiveOptionTags.Add("Perms liste");
        if (CopyItemPermissions) ActiveOptionTags.Add("Perms items");
        if (CopySitePermissions) ActiveOptionTags.Add("Perms site");
    }

    private void OnToggleChanged()
    {
        RecomputeActiveOptionTags();
        PersistToggles();
    }

    partial void OnCopySiteColumnsChanged(bool value) => OnToggleChanged();
    partial void OnCopySiteContentTypesChanged(bool value) => OnToggleChanged();
    partial void OnCopySiteNavigationChanged(bool value) => OnToggleChanged();
    partial void OnCopySiteBrandingChanged(bool value) => OnToggleChanged();
    partial void OnCopyModernPagesChanged(bool value) => OnToggleChanged();
    partial void OnCopySubSitesChanged(bool value) => OnToggleChanged();
    partial void OnCopyItemsChanged(bool value) => OnToggleChanged();
    partial void OnPreserveVersionsChanged(bool value) => OnToggleChanged();
    partial void OnPreserveAuthorEditorChanged(bool value) => OnToggleChanged();
    partial void OnCopySiteGroupsChanged(bool value) => OnToggleChanged();
    partial void OnCopyListPermissionsChanged(bool value) => OnToggleChanged();
    partial void OnCopyItemPermissionsChanged(bool value) => OnToggleChanged();
    partial void OnCopySitePermissionsChanged(bool value) => OnToggleChanged();
    partial void OnConflictPolicyChanged(string value) => PersistToggles();
    partial void OnMaxItemsChanged(int value) => PersistToggles();

    partial void OnResultTextChanged(string value) =>
        HasResult = !string.IsNullOrEmpty(value);

    /// <summary>
    /// Rough ETA before the user clicks Run. Uses the per-tenant throttling baseline
    /// (10 req/s, ramps to 50) and an average of ~3 API calls per item (Add + user
    /// fields update + lookup fields update; library files add another stream upload).
    /// We display the conservative end of the range so the user isn't surprised when
    /// it takes longer.
    /// </summary>
    private static string ComputeRunEstimate(IReadOnlyList<SelectableListItemViewModel> selected)
    {
        if (selected.Count == 0)
        {
            return "";
        }

        long itemTotal = 0;
        bool anyUnknown = false;
        foreach (var s in selected)
        {
            if (s.Item.ItemCount is int c && c >= 0)
            {
                if (s.CopyItems)
                {
                    itemTotal += c;
                }
            }
            else
            {
                anyUnknown = true;
            }
        }

        // Baseline rate ≈ 3 items / sec under the governor's initial 10 req/s budget,
        // assuming ~3 API calls per item. Add a 25% safety margin.
        var seconds = (long)Math.Ceiling((itemTotal / 3.0) * 1.25);
        // Always at least a few seconds for schema/views/formatters.
        seconds = Math.Max(seconds, 5 * selected.Count);

        var span = TimeSpan.FromSeconds(seconds);
        var human = span.TotalHours >= 1
            ? $"{(int)span.TotalHours}h{span.Minutes:D2}"
            : span.TotalMinutes >= 1
                ? $"{(int)span.TotalMinutes} min {span.Seconds:D2}s"
                : $"{span.Seconds}s";

        var totalLabel = $"{itemTotal:N0} items";
        var qualifier = anyUnknown ? " (certaines listes : taille inconnue)" : "";
        return $"~ {totalLabel} à migrer · estimation {human}{qualifier}";
    }

    /// <summary>
    /// Selects every currently-visible (filtered) list. Hidden ones (filtered-out)
    /// are not affected — the user gets predictable bulk-action scoping.
    /// </summary>
    [RelayCommand]
    public void SelectAllFiltered()
    {
        foreach (var item in FilteredSourceLists)
        {
            item.IsSelected = true;
        }
    }

    /// <summary>
    /// Walks every currently-selected list's Lookup fields, finds the referenced
    /// source list IDs, and silently checks them in <see cref="SourceLists"/> if
    /// they're not selected yet. Iterates until fixed-point so transitive deps
    /// (A → B → C) are picked up too. Logs the auto-included list names so the
    /// user sees what happened.
    /// </summary>
    private async Task ExpandSelectionWithDependenciesAsync(CancellationToken cancellationToken)
    {
        if (_activeJob is null)
        {
            return;
        }
        var byId = SourceLists.Where(s => s.Item.ListId is not null)
            .ToDictionary(s => s.Item.ListId!.Value);

        // Reset stale flags from previous runs — IsAutoIncluded represents "added by
        // dep expansion in THIS run", not history. Clearing here means a list that
        // was auto-added previously, then manually deselected, then manually
        // re-selected, is treated as a normal user pick this run.
        foreach (var s in SourceLists)
        {
            s.IsAutoIncluded = false;
        }

        var addedNames = new List<string>();
        // Fixed-point loop — keep expanding until no new dep is added in a pass.
        // Caps at 5 passes to bound work in case of weird cycles.
        for (int pass = 0; pass < 5; pass++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var currentIds = SourceLists.Where(s => s.IsSelected && s.Item.ListId is not null)
                .Select(s => s.Item.ListId!.Value)
                .ToList();
            if (currentIds.Count == 0)
            {
                return;
            }
            IReadOnlyCollection<Guid> referenced;
            try
            {
                referenced = await _depAnalyzer.FindAllReferencedListIdsAsync(_activeJob, currentIds, cancellationToken).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Lookup dependency expansion failed — running with the user's original selection.");
                return;
            }

            bool grew = false;
            foreach (var depId in referenced)
            {
                if (!byId.TryGetValue(depId, out var row)) continue;
                if (row.IsSelected) continue;
                row.IsSelected = true;
                row.IsAutoIncluded = true;
                addedNames.Add(row.Title);
                grew = true;
            }
            if (!grew)
            {
                break;
            }
        }

        if (addedNames.Count > 0)
        {
            AppendLog($"Auto-incluses (dépendances Lookup) : {string.Join(", ", addedNames)}");
        }
    }

    /// <summary>
    /// Clears the filter and selects every list discovered on the source — equivalent
    /// to "I want this whole site". Lookup dependencies are auto-included at Run time
    /// anyway, but this one-click path keeps the user from cherry-picking a subset
    /// when their actual intent is "copy the entire site as-is".
    /// </summary>
    [RelayCommand]
    public void SelectEntireSite()
    {
        FilterText = "";
        foreach (var item in SourceLists)
        {
            item.IsSelected = true;
        }
    }

    /// <summary>Deselects every currently-visible (filtered) list.</summary>
    [RelayCommand]
    public void DeselectAllFiltered()
    {
        foreach (var item in FilteredSourceLists)
        {
            item.IsSelected = false;
        }
    }

    /// <summary>
    /// Open the advanced item picker for the given row. The XAML "Choisir items…"
    /// button binds to this command via parent-DataContext relative binding, so
    /// we receive the row VM as <paramref name="row"/>. Builds a fresh
    /// <see cref="ItemPickerViewModel"/> seeded with the current row's
    /// <c>SelectedItemIds</c> (so reopening the dialog pre-ticks past choices),
    /// shows it as a modal child of the main window, and on Valider copies
    /// the picker's accepted IDs back onto the row. Cancel leaves
    /// <c>SelectedItemIds</c> untouched.
    /// </summary>
    [RelayCommand]
    private async Task OpenItemPickerAsync(SelectableListItemViewModel? row)
    {
        if (row is null) return;
        if (_source is null)
        {
            ToastBus.Show("Connectez la source avant de choisir des items.", ToastType.Warning);
            return;
        }
        if (row.Item.ListId is not { } listId)
        {
            ToastBus.Show("Cette ligne n'a pas d'ID de liste — impossible de charger les items.", ToastType.Error);
            return;
        }

        var picker = new ItemPickerViewModel(_itemBrowser, _source, listId, row.Title, _logger);
        picker.Initialize(row.SelectedItemIds);

        var window = new Views.ItemPickerWindow { DataContext = picker };
        var owner = (global::Avalonia.Application.Current?.ApplicationLifetime
                        as global::Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)
                        ?.MainWindow;

        if (owner is not null)
        {
            await window.ShowDialog(owner);
        }
        else
        {
            // Headless / unusual lifetime — fall back to non-modal show. The
            // VM's RequestClose still wires Window.Close, so the dialog
            // closes correctly even without an owner.
            window.Show();
        }

        if (picker.AcceptedIds is not null)
        {
            // Empty-list semantics: user explicitly unticked everything →
            // treat as "no explicit selection" so the OData filter (or
            // unfiltered) takes over again.
            row.SelectedItemIds = picker.AcceptedIds.Count > 0 ? picker.AcceptedIds : null;
            if (picker.AcceptedIds.Count > 0)
            {
                ToastBus.Show($"{picker.AcceptedIds.Count} items sélectionnés pour « {row.Title} ».", ToastType.Success);
            }
        }
    }

    private void OnSelectableChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SelectableListItemViewModel.IsSelected))
        {
            UpdateSelectionSummary();
            // Step 1 → Step 2 enable/disable depends on whether anything is checked.
            GoNextStepCommand.NotifyCanExecuteChanged();
            // The dynamic FormsMapping step inserts only when a selected list
            // has a detected form — the boolean that drives that decision
            // depends on which rows are checked, so refresh on every flip.
            OnPropertyChanged(nameof(HasSelectedListsWithForms));
            _ = OnSelectionChangedAsync();
        }
        else if (e.PropertyName == nameof(SelectableListItemViewModel.CopyItems))
        {
            // Per-row Copy Items toggled → ETA depends on the items count of selected rows.
            UpdateSelectionSummary();
        }
        else if (e.PropertyName == nameof(SelectableListItemViewModel.TargetTitle)
                 && sender is SelectableListItemViewModel row)
        {
            // User typed a new target name → re-evaluate the clash hint for this row only.
            row.TargetExists = ComputeTargetExists(row);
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
        Outcome = MigrationOutcome.None;
        Phase = "Starting…";
        PercentComplete = 0;
        LogLines.Clear();

        // Auto-include Lookup-target lists that the user didn't select. Without this,
        // a list with a Lookup pointing to a list outside the selection ends up with
        // (a) the Lookup column missing on target (provisioner needs the dep ListId
        // mapping to translate the LookupList GUID), and (b) the Lookup values dropped
        // on items. Walking the deps once before the run gives the user the same
        // result as if they had checked the dep boxes themselves.
        await ExpandSelectionWithDependenciesAsync(_cts.Token).ConfigureAwait(true);
        selected = SelectedItems;

        // Site-level information architecture step: replicate the user's custom
        // site columns onto the target web BEFORE starting list copies. Lists
        // that reuse those columns (via SchemaXml replay) will then bind to the
        // matching target site column instead of creating a list-local copy.
        // Toggle behaviour:
        //   ON  → replicate ALL custom site columns (full copy).
        //   OFF → still replicate the columns the SELECTED lists actually
        //         depend on (auto-include). Without this, list field /
        //         content type creation would fail downstream when a list
        //         field references a site column that's missing on target.
        var selectedListIds = selected.Where(s => s.Item.ListId is not null)
            .Select(s => s.Item.ListId!.Value)
            .ToList();
        try
        {
            var siteResult = CopySiteColumns
                ? await _siteSchema.CopySiteColumnsAsync(_source, _target, _cts.Token).ConfigureAwait(true)
                : await _siteSchema.CopyReferencedSiteColumnsAsync(_source, _target, selectedListIds, _cts.Token).ConfigureAwait(true);
            var label = CopySiteColumns ? "Colonnes du site" : "Colonnes du site (auto-incluses)";
            AppendLog($"{label} : {siteResult.FieldsCreated} créées, {siteResult.FieldsAlreadyPresent} déjà présentes, {siteResult.FieldsSkippedOob} OOB ignorées, {siteResult.FieldsFailed} échec(s).");
            foreach (var err in siteResult.Errors.Take(3))
            {
                AppendLog($"  ! {err}");
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Site column copy failed — continuing with list-level columns only.");
            AppendLog($"⚠ Copie des colonnes de site échouée : {ex.Message} — on continue avec les colonnes locales aux listes.");
        }

        // Web-level content types — must come AFTER site columns so the field
        // links can resolve. Same toggle semantics as columns: OFF still
        // copies the CTs that the selected lists derive from (prefix-match
        // on the hierarchical StringId).
        try
        {
            var ctResult = CopySiteContentTypes
                ? await _siteSchema.CopySiteContentTypesAsync(_source, _target, _cts.Token).ConfigureAwait(true)
                : await _siteSchema.CopyReferencedSiteContentTypesAsync(_source, _target, selectedListIds, _cts.Token).ConfigureAwait(true);
            var label = CopySiteContentTypes ? "Content types du site" : "Content types du site (auto-inclus)";
            AppendLog($"{label} : {ctResult.ContentTypesCreated} créés, {ctResult.ContentTypesAlreadyPresent} déjà présents, {ctResult.ContentTypesSkippedOob} OOB ignorés, {ctResult.ContentTypesFailed} échec(s) — {ctResult.FieldLinksApplied} liens de champs appliqués.");
            foreach (var err in ctResult.Errors.Take(3))
            {
                AppendLog($"  ! {err}");
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Site content-types copy failed — continuing without web-level CTs.");
            AppendLog($"⚠ Copie des content types de site échouée : {ex.Message} — on continue avec les CTs locaux aux listes.");
        }

        // Site navigation — disabled by default in this version. PnP.Core 1.13's
        // Web.Navigation LoadAsync emits an unresolved {Id} token that poisons
        // the shared context. The service itself is a no-op stub for now; user
        // toggle stays available so when the API is fixed in Phase 7.4 we just
        // flip the default back on.
        if (CopySiteNavigation)
        {
            AppendLog("⚠ Copie de navigation activée mais désactivée dans cette version (limitation PnP.Core 1.13). À ré-activer en Phase 7.4.");
        }

        // Site groups — replicates custom SP groups to target. OOB groups
        // (Owners/Members/Visitors and the publishing/approval/etc. groups)
        // are skipped. Membership is NOT copied here — the existing user-
        // mapping flow handles that via the role-assignment copy step.
        if (CopySiteGroups)
        {
            try
            {
                var groupResult = await _siteSchema.CopySiteGroupsAsync(_source, _target, _cts.Token).ConfigureAwait(true);
                AppendLog($"Site groups: {groupResult.GroupsCreated} créés, {groupResult.GroupsAlreadyPresent} déjà présents, {groupResult.GroupsSkippedOob} OOB ignorés, {groupResult.GroupsFailed} échec(s).");
                foreach (var err in groupResult.Errors.Take(3))
                {
                    AppendLog($"  ! {err}");
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Site groups copy failed — continuing without them.");
                AppendLog($"⚠ Copie des groupes de site échouée : {ex.Message}");
            }
        }

        // Modern client-side pages — Phase 7.7. OFF by default because the
        // current implementation only carries Text web parts faithfully; non-text
        // web parts (Hero, News, Image, custom SPFx) are dropped with a placeholder
        // and the user might prefer to keep their target pages untouched until
        // we close that gap.
        if (CopyModernPages)
        {
            try
            {
                var pageResult = await _sitePages.CopyModernPagesAsync(_source, _target, _cts.Token).ConfigureAwait(true);
                AppendLog($"Pages modernes : {pageResult.PagesCreated} créées, {pageResult.PagesAlreadyPresent} déjà présentes, {pageResult.PagesFailed} échec(s) — {pageResult.TextBlocksCopied} bloc(s) texte, {pageResult.WebPartsCopied} web part(s) copié(s), {pageResult.WebPartsSkipped} skippé(s).");
                if (pageResult.WebPartsSkipped > 0)
                {
                    AppendLog($"  ↳ Web parts skippés : composant non disponible sur le tenant cible (typique : SPFx custom non déployé). Un placeholder textuel est posé à leur emplacement.");
                }
                foreach (var err in pageResult.Errors.Take(3))
                {
                    AppendLog($"  ! {err}");
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Modern page copy failed.");
                AppendLog($"⚠ Copie des pages modernes échouée : {ex.Message}");
            }
        }

        // Sub-sites — Phase 7.8 opt-in. Creates empty shells (Title/URL/template)
        // matching the source's sub-webs. Their CONTENT is not recursively copied
        // here; the user gets the URL list to re-run a migration against each.
        if (CopySubSites)
        {
            try
            {
                var subResult = await _siteSchema.CopySubSitesAsync(_source, _target, _cts.Token).ConfigureAwait(true);
                AppendLog($"Sous-sites : {subResult.SubSitesCreated} créés, {subResult.SubSitesAlreadyPresent} déjà présents, {subResult.SubSitesFailed} échec(s).");
                if (subResult.ContentToMigrateSeparately.Count > 0)
                {
                    AppendLog($"  ↳ Pour migrer le contenu de chaque sous-site, lance une migration séparée avec la source pointant sur :");
                    foreach (var url in subResult.ContentToMigrateSeparately.Take(10))
                    {
                        AppendLog($"      • {url}");
                    }
                    if (subResult.ContentToMigrateSeparately.Count > 10)
                    {
                        AppendLog($"      … {subResult.ContentToMigrateSeparately.Count - 10} autre(s) — tous listés dans le rapport CSV.");
                    }
                }
                foreach (var err in subResult.Errors.Take(3))
                {
                    AppendLog($"  ! {err}");
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Sub-sites copy failed.");
                AppendLog($"⚠ Copie des sous-sites échouée : {ex.Message}");
            }
        }

        // Site branding — header layout, header emphasis, site logo, megamenu /
        // quick-launch toggles. Pure cosmetic but key for "site identique" feel.
        // Tenant custom themes are NOT copied (would need SP admin API).
        if (CopySiteBranding)
        {
            try
            {
                var brandResult = await _siteSchema.CopySiteBrandingAsync(_source, _target, _cts.Token).ConfigureAwait(true);
                if (brandResult.AppliedProperties.Count > 0)
                {
                    AppendLog($"Branding du site : {brandResult.AppliedProperties.Count} propriété(s) appliquée(s) ({string.Join(", ", brandResult.AppliedProperties)}).");
                }
                if (brandResult.SkippedProperties.Count > 0)
                {
                    AppendLog($"  ↳ skippées (non-chargées côté source) : {string.Join(", ", brandResult.SkippedProperties)}");
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Site branding copy failed — target keeps its visual defaults.");
                AppendLog($"⚠ Copie du branding échouée : {ex.Message}");
            }
        }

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
            PreserveAuthorEditor = PreserveAuthorEditor,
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
        // SQLite OpenAsync respects the CT and throws TaskCanceledException
        // if the user clicks Cancel between Run and the first SaveJob — that
        // exception escapes the outer try/catch (it's still inside RunAsync's
        // setup phase) and surfaces as an unhandled crash. CancellationToken.None
        // here is the right call: this initial Save is just persisting the
        // job's "Running" snapshot for audit, and we don't want the cancel
        // path to leave the DB in a stale state with no record of the run.
        await _jobStore.SaveJobAsync(jobToRun, CancellationToken.None).ConfigureAwait(true);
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
            ResultText = "Migration annulée par l'utilisateur.";
            Phase = "Cancelled";
            Outcome = MigrationOutcome.Cancelled;
            await _jobStore.SaveJobAsync(jobToRun with
            {
                State = JobState.Cancelled,
                CompletedAt = DateTimeOffset.UtcNow,
            }, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Migration failed");
            ResultText = $"Échec de la migration : {ex.Message}";
            Phase = "Failed";
            Outcome = MigrationOutcome.Failure;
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
            // Notify the shell so it can refresh the history view (which
            // already-mounted in the background tab) without the user having
            // to click "Rafraîchir" themselves.
            MigrationCompleted?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Raised after each migration run finishes (success / failure
    /// / cancelled). ShellViewModel listens to refresh the History tab.</summary>
    public event EventHandler? MigrationCompleted;

    private async Task RunSingleAsync(Job job, SelectableListItemViewModel selectable, ListCopyOptions options)
    {
        var progress = new Progress<ListCopyProgress>(p =>
        {
            Phase = p.Phase ?? "";
            CurrentItem = p.CurrentItem ?? "";
            PercentComplete = p.PercentComplete * 100.0;
        });

        // Apply per-row overrides (target rename + per-list copy-items) on top of the
        // bulk options. The global checkboxes still act as defaults; rows leave them
        // alone unless the user touched the per-row controls.
        var perListOptions = options with
        {
            OverrideTargetTitle = selectable.EffectiveTargetTitleOverride,
            CopyItems = selectable.CopyItems && options.CopyItems,
        };

        var displayName = selectable.EffectiveTargetTitleOverride is { } over
            ? $"{selectable.Title} → {over}"
            : selectable.Title;
        AppendLog($"Migrating '{displayName}' …");
        var result = await _listCopy.CopyListAsync(
            job, selectable.Item.ListId!.Value, perListOptions, progress, _cts!.Token).ConfigureAwait(true);

        // Persist a single-list run report so it shows up in the audit folder
        // alongside multi-list runs, with a uniform schema.
        await WriteJobReportAsync(job, [new NamedListCopyResult(selectable.Item.ListId!.Value, selectable.Title, result)]).ConfigureAwait(true);
        AppendLog($"Items copied: {result.ItemsCopied}, failed: {result.ItemsFailed}, skipped: {result.ItemsSkipped}, duration: {result.Duration:g}");
        if (result.FieldsCreated > 0 || result.FieldsFailed > 0 || result.FieldsSkipped > 0)
        {
            AppendLog($"Schéma : {result.FieldsCreated} colonne(s) créée(s), {result.FieldsSkipped} skippée(s), {result.FieldsFailed} échec(s).");
        }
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

        LastTargetUrl = result.TargetListUrl;

        // Single-list outcome: any item-level failure or list-level error is
        // a partial; otherwise success.
        var hasFailures = result.ItemsFailed > 0 || result.Errors.Count > 0 || result.FieldsFailed > 0;
        Outcome = hasFailures ? MigrationOutcome.PartialFailure : MigrationOutcome.Success;
        ResultText = hasFailures
            ? $"Liste copiée avec {result.ItemsFailed} item(s) en échec et {result.Errors.Count} erreur(s) — voir le journal."
            : (result.TargetListUrl is null
                ? "Liste copiée avec succès."
                : $"Liste copiée avec succès vers {result.TargetListUrl}.");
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

        // Build the per-list override map only for rows that actually changed
        // something (rename or per-list "items"). Rows that match the source title
        // and the global flag don't need an entry.
        var overrides = new Dictionary<Guid, PerListOverride>();
        foreach (var s in selected)
        {
            if (s.Item.ListId is not Guid id)
            {
                continue;
            }
            var renamed = s.EffectiveTargetTitleOverride;
            // Per-list copy-items only matters as an override when it differs
            // from the bulk default (true → omit, false → suppress for this list).
            // Exception: auto-included Lookup-target lists ALWAYS force items=true,
            // because the user-selected list's Lookup values would resolve to nothing
            // if the dep list were schema-only.
            bool? perListCopyItems = s.IsAutoIncluded
                ? true
                : (s.CopyItems ? null : false);
            // Same reasoning for MaxItems: the global cap (default 1000) is
            // a "test" knob, but on a Lookup-target list the cap silently
            // breaks every dependent Lookup value pointing past the cap.
            // Lift the cap on auto-included lists so the ItemId mapping
            // table covers everything the parent list might reference.
            int? perListMaxItems = s.IsAutoIncluded ? int.MaxValue : (int?)null;

            // ItemsOnly mode: pass the user-chosen target list id, the
            // optional OData filter, and any explicit item-id selection.
            // Mode is set explicitly only when the row is in ItemsOnly,
            // so the default (StructureAndContent) inherits from bulk
            // options for everything else.
            ListCopyMode? perListMode = s.IsItemsOnly ? ListCopyMode.ItemsOnly : null;
            Guid? perListTargetId = s.IsItemsOnly ? s.SelectedTargetList?.Id : null;
            string? perListFilter = s.IsItemsOnly ? (string.IsNullOrWhiteSpace(s.ItemFilter) ? null : s.ItemFilter) : null;
            IReadOnlyList<int>? perListItemIds = s.IsItemsOnly ? s.SelectedItemIds : null;

            // Form-action override: only emitted when a binding was detected
            // AND the user picked a non-default action in the FormsMapping
            // step. The form-app GUID + env id are propagated so the
            // downstream worker has everything it needs to export/republish.
            CustomFormAction? perListFormAction = s.HasCustomForm && s.FormAction != CustomFormAction.None
                ? s.FormAction
                : null;
            string? perListSrcFormAppId = perListFormAction is not null ? s.CustomForm?.AppId : null;
            string? perListSrcFormEnvId = perListFormAction is not null ? s.CustomForm?.EnvironmentId : null;
            string? perListTgtFormEnvId = perListFormAction == CustomFormAction.Migrate
                ? SelectedTargetFormEnvironment?.Id
                : null;

            if (renamed is not null || perListCopyItems is not null || perListMaxItems is not null
                || perListMode is not null || perListTargetId is not null
                || perListFilter is not null || perListItemIds is not null
                || perListFormAction is not null)
            {
                overrides[id] = new PerListOverride
                {
                    TargetTitle = renamed,
                    CopyItems = perListCopyItems,
                    MaxItems = perListMaxItems,
                    Mode = perListMode,
                    TargetListId = perListTargetId,
                    ItemFilterCaml = perListFilter,
                    ItemIds = perListItemIds,
                    FormAction = perListFormAction,
                    SourceFormAppId = perListSrcFormAppId,
                    SourceFormEnvironmentId = perListSrcFormEnvId,
                    TargetFormEnvironmentId = perListTgtFormEnvId,
                };
            }
        }

        AppendLog($"Migrating {ids.Count} lists in dependency order …{(overrides.Count > 0 ? $" ({overrides.Count} override(s) per list)" : "")}");

        var result = await _multiListCopy.CopySelectionAsync(job, ids, options, overrides, progress, _cts!.Token).ConfigureAwait(true);

        await WriteJobReportAsync(job, result.ListResults).ConfigureAwait(true);

        AppendLog($"Order: {string.Join(" → ", result.ResolvedOrder.Select(g => result.ListResults.FirstOrDefault(r => r.SourceListId == g)?.Title ?? g.ToString("N")))}");
        foreach (var lr in result.ListResults)
        {
            AppendLog($"  • {lr.Title}: copied={lr.Result.ItemsCopied} failed={lr.Result.ItemsFailed} duration={lr.Result.Duration:g}");
            if (lr.Result.FieldsCreated > 0 || lr.Result.FieldsFailed > 0)
            {
                AppendLog($"      schéma: {lr.Result.FieldsCreated} colonne(s) créée(s), {lr.Result.FieldsFailed} échec(s)");
            }
            if (lr.Result.ViewsCopied > 0 || lr.Result.ColumnFormattersCopied > 0)
            {
                AppendLog($"      extras: {lr.Result.ViewsCopied} vue(s), {lr.Result.ColumnFormattersCopied} formatter(s)");
            }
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

        // Post-copy: per-list custom Power Apps form handling. Runs after
        // every list has been provisioned + copied so we know the target
        // list exists; the per-row FormAction comes from the FormsMapping
        // wizard step. Walks only the subset that chose Migrate/Strip.
        await ApplyCustomFormActionsAsync(job, selected, result, _cts.Token).ConfigureAwait(true);

        // Multi-list outcome:
        //   - All N lists copied AND no list-level errors AND every per-list
        //     result has 0 failed items / 0 inner errors → Success
        //   - At least 1 success but anything went wrong elsewhere → PartialFailure
        //   - 0 successful list copies → Failure
        var totalRequested = ids.Count;
        var listLevelFailures = result.Errors.Count;
        var listsWithInnerErrors = result.ListResults.Count(r => r.Result.ItemsFailed > 0 || r.Result.Errors.Count > 0 || r.Result.FieldsFailed > 0);
        var fullySuccessful = result.ListResults.Count(r => r.Result.ItemsFailed == 0 && r.Result.Errors.Count == 0 && r.Result.FieldsFailed == 0);

        if (fullySuccessful == totalRequested)
        {
            Outcome = MigrationOutcome.Success;
            ResultText = $"{totalRequested} liste(s) migrée(s) avec succès — durée {result.TotalDuration:g}.";
        }
        else if (result.ListResults.Count == 0)
        {
            Outcome = MigrationOutcome.Failure;
            ResultText = $"Aucune liste n'a pu être migrée ({listLevelFailures} échec(s) au niveau liste — voir le journal).";
        }
        else
        {
            Outcome = MigrationOutcome.PartialFailure;
            ResultText = $"{fullySuccessful}/{totalRequested} liste(s) migrée(s) intégralement, {listsWithInnerErrors} liste(s) avec erreurs partielles, {listLevelFailures} échec(s) liste — durée {result.TotalDuration:g}.";
        }
        Phase = "Done";
    }

    /// <summary>
    /// Runs the per-list custom-form action (Migrate / Strip) after the
    /// list-copy + permissions passes. Skipped silently for rows that
    /// chose <see cref="CustomFormAction.None"/> or have no detected form.
    /// Failures here are aggregated in the log but never abort the
    /// migration — a broken form-migration shouldn't undo a successful
    /// list copy.
    /// </summary>
    private async Task ApplyCustomFormActionsAsync(
        Job job,
        IReadOnlyList<SelectableListItemViewModel> selected,
        MultiListCopyResult listResult,
        CancellationToken cancellationToken)
    {
        // Filter: rows with a detected form AND a chosen action.
        var toHandle = selected
            .Where(s => s.HasCustomForm && s.FormAction != CustomFormAction.None)
            .ToList();
        if (toHandle.Count == 0) return;

        AppendLog($"Traitement de {toHandle.Count} formulaire(s) Power Apps custom …");

        // Build a quick lookup of target list URLs by source list id so we
        // can resolve the target list GUID per row. The multi-list result
        // doesn't carry the target list GUID directly — we'd need the
        // target site enumeration. Cheaper here: re-enumerate the target
        // once at the start of the form pass.
        var targetLists = await _discovery.EnumerateListsAsync(job.Target, cancellationToken).ConfigureAwait(true);
        var targetByTitle = targetLists
            .Where(t => t.ListId is not null)
            .GroupBy(t => t.Title, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().ListId!.Value, StringComparer.OrdinalIgnoreCase);

        foreach (var row in toHandle)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Effective target title = user override OR source title (same
            // resolution path the list copy uses internally).
            var targetTitle = string.IsNullOrWhiteSpace(row.TargetTitle) ? row.Title : row.TargetTitle;
            if (!targetByTitle.TryGetValue(targetTitle, out var targetListId))
            {
                AppendLog($"  ⚠ {row.Title} — formulaire ignoré : liste cible '{targetTitle}' introuvable sur la cible.");
                continue;
            }

            try
            {
                CustomFormMigrationResult res;
                if (row.FormAction == CustomFormAction.Migrate)
                {
                    if (row.CustomForm is null || SelectedTargetFormEnvironment is null)
                    {
                        AppendLog($"  ⚠ {row.Title} — migration de formulaire impossible : binding source ou env cible manquant.");
                        continue;
                    }
                    res = await _formMigrator.MigrateAsync(
                        row.CustomForm,
                        SelectedTargetFormEnvironment.Id,
                        job.Target,
                        job.Target.SiteUrl.ToString(),
                        targetListId,
                        cancellationToken).ConfigureAwait(true);
                }
                else // Strip
                {
                    res = await _formMigrator.StripAsync(
                        job.Target,
                        targetListId,
                        cancellationToken).ConfigureAwait(true);
                }

                var verb = row.FormAction == CustomFormAction.Migrate ? "migré" : "retiré";
                if (res.Succeeded)
                {
                    AppendLog($"  ✓ {row.Title} — formulaire {verb}{(res.NewAppId is null ? "" : $" (app {res.NewAppId})")}.");
                }
                else
                {
                    AppendLog($"  ! {row.Title} — formulaire {verb} échoué/différé (phase {res.Phase}) : {res.Message}");
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Form action failed for list {Title}", row.Title);
                AppendLog($"  X {row.Title} — exception : [{ex.GetType().Name}] {ex.Message}");
            }
        }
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
            try
            {
                var sp = await _permissions.CopySitePermissionsAsync(job, cancellationToken).ConfigureAwait(true);
                AppendLog($"Site role assignments: copied={sp.RoleAssignmentsCopied}, unresolved={sp.PrincipalsUnresolved}, skipped={sp.RoleAssignmentsSkipped}, roleDefsCreated={sp.RoleDefinitionsCreated}");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Skipping site permissions step");
                AppendLog($"⚠ Permissions de site skippées : [{ex.GetType().Name}] {ex.Message}");
            }
        }

        if (CopyListPermissions || CopyItemPermissions)
        {
            // EnumerateListsAsync on the target can throw on PnP.Core 1.13 enum
            // deserialization quirks (e.g. "FORMS" template). The discovery service
            // already has a fallback path, but if even that fails we don't want the
            // permissions step to torch the whole migration as FATAL — log and skip.
            IReadOnlyList<DiscoveredItem> targetItems;
            try
            {
                targetItems = await _discovery.EnumerateListsAsync(job.Target, cancellationToken).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not enumerate target lists for permissions step — skipping list/item permissions.");
                AppendLog($"⚠ Permissions skippées : impossible d'énumérer les listes cible ({ex.Message}).");
                return;
            }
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
                    // nothing to copy. Per-list try/catch so a single list throwing on the
                    // recurring PnP "FORMS" enum bug doesn't take the whole run to FATAL.
                    try
                    {
                        var lp = await _permissions.CopyListPermissionsAsync(job, srcId, targetId, cancellationToken).ConfigureAwait(true);
                        AppendLog($"List '{s.Title}' role assignments: copied={lp.RoleAssignmentsCopied}, unresolved={lp.PrincipalsUnresolved}, roleDefsCreated={lp.RoleDefinitionsCreated}");
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Skipping list permissions for {Title}", s.Title);
                        AppendLog($"⚠ Permissions liste '{s.Title}' skippées : [{ex.GetType().Name}] {ex.Message}");
                    }
                }

                if (CopyItemPermissions)
                {
                    AppendLog($"Scanning '{s.Title}' for per-item unique permissions …");
                    try
                    {
                        var ip = await _permissions.CopyItemLevelPermissionsAsync(job, srcId, targetId, null, cancellationToken).ConfigureAwait(true);
                        AppendLog($"List '{s.Title}' per-item: copied={ip.RoleAssignmentsCopied}, skipped={ip.RoleAssignmentsSkipped}, unresolved={ip.PrincipalsUnresolved}, roleDefsCreated={ip.RoleDefinitionsCreated}, errors={ip.Errors.Count}");
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Skipping item permissions for {Title}", s.Title);
                        AppendLog($"⚠ Permissions items '{s.Title}' skippées : [{ex.GetType().Name}] {ex.Message}");
                    }
                }
            }
        }
    }

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void Cancel()
    {
        _cts?.Cancel();
    }

    /// <summary>Move to the next wizard step. Bound to "Suivant" buttons.
    /// ItemsMapping is skipped automatically when Mode != ItemsOnly so users
    /// in Structure+Content flow only see 3 steps; ItemsOnly users see 4.
    /// FormsMapping is inserted automatically when at least one selected
    /// list has a detected Power Apps form-binding.</summary>
    [RelayCommand(CanExecute = nameof(CanGoNextStep))]
    private void GoNextStep()
    {
        CurrentStep = CurrentStep switch
        {
            MigrationStep.Mode => MigrationStep.Selection,
            MigrationStep.Selection => NextAfterSelection(),
            MigrationStep.ItemsMapping => HasSelectedListsWithForms ? MigrationStep.FormsMapping : MigrationStep.Options,
            MigrationStep.FormsMapping => MigrationStep.Options,
            _ => CurrentStep,
        };
    }

    private MigrationStep NextAfterSelection()
    {
        // Order of insertion after Selection:
        //   ItemsOnly mode → ItemsMapping comes first (target list pickers)
        //   any selected list has a Power Apps form binding → FormsMapping
        //   otherwise straight to Options.
        if (IsItemsOnlyMode) return MigrationStep.ItemsMapping;
        if (HasSelectedListsWithForms) return MigrationStep.FormsMapping;
        return MigrationStep.Options;
    }

    /// <summary>Move to the previous wizard step. Bound to "Précédent" buttons.
    /// Mirrors GoNextStep's mode-aware path: from Options, return to ItemsMapping
    /// in ItemsOnly flow, otherwise back to Selection.</summary>
    [RelayCommand(CanExecute = nameof(CanGoPreviousStep))]
    private void GoPreviousStep()
    {
        CurrentStep = CurrentStep switch
        {
            MigrationStep.Selection => MigrationStep.Mode,
            MigrationStep.ItemsMapping => MigrationStep.Selection,
            MigrationStep.FormsMapping => IsItemsOnlyMode ? MigrationStep.ItemsMapping : MigrationStep.Selection,
            MigrationStep.Options => PreviousFromOptions(),
            _ => CurrentStep,
        };
    }

    private MigrationStep PreviousFromOptions()
    {
        if (HasSelectedListsWithForms) return MigrationStep.FormsMapping;
        if (IsItemsOnlyMode) return MigrationStep.ItemsMapping;
        return MigrationStep.Selection;
    }

    private bool CanGoNextStep() =>
        CurrentStep switch
        {
            // Step 1 → 2 is always allowed (mode is just a radio with a sensible default).
            MigrationStep.Mode => true,
            // Step 2 → next requires at least one selection.
            MigrationStep.Selection => SourceLists.Any(s => s.IsSelected),
            // Step 3 (ItemsMapping) — always allowed forward; per-row mapping
            // can be left empty (= copy ALL items per OData filter / or all).
            MigrationStep.ItemsMapping => true,
            // Step 3.5 (FormsMapping) — allowed forward even if user leaves
            // every form as "None" (the default); they're consciously opting
            // to not touch the forms.
            MigrationStep.FormsMapping => true,
            // Options is the last step — the rail's Lancer button takes over.
            _ => false,
        };

    private bool CanGoPreviousStep() => CurrentStep != MigrationStep.Mode;

    /// <summary>True when the FormsMapping wizard step is current. Drives the
    /// IsVisible binding on the per-list form-action editor panel.</summary>
    public bool IsOnFormsMappingStep => CurrentStep == MigrationStep.FormsMapping;

    partial void OnCurrentStepChanged(MigrationStep value)
    {
        OnPropertyChanged(nameof(IsFirstStep));
        OnPropertyChanged(nameof(IsLastStep));
        OnPropertyChanged(nameof(IsOnModeStep));
        OnPropertyChanged(nameof(IsOnSelectionStep));
        OnPropertyChanged(nameof(IsOnItemsMappingStep));
        OnPropertyChanged(nameof(IsOnFormsMappingStep));
        OnPropertyChanged(nameof(IsOnOptionsStep));
        if (value == MigrationStep.FormsMapping)
        {
            // Lazy-load Power Platform envs when the user lands on the
            // form mapping step. Fire-and-forget — the combobox just stays
            // empty for a beat if the BAP API is slow.
            _ = LoadTargetFormEnvironmentsAsync();
        }
        // Refresh the selected-rows snapshot used by the mapping step's
        // ItemsControl every time we land on it — additions/removals of
        // checkmarks on Step 2 must show up here without a manual refresh.
        if (value == MigrationStep.ItemsMapping)
        {
            RebuildItemsMappingRows();
        }
        if (value == MigrationStep.FormsMapping)
        {
            RebuildFormsMappingRows();
        }
        GoNextStepCommand.NotifyCanExecuteChanged();
        GoPreviousStepCommand.NotifyCanExecuteChanged();
    }

    /// <summary>
    /// Snapshot of selected source rows shown on the ItemsMapping step
    /// (one card per row). Filtered down from <see cref="SourceLists"/>
    /// to just the ticked ones so the user only sees what they'll
    /// migrate. Rebuilt every time we enter the step.
    /// </summary>
    public ObservableCollection<SelectableListItemViewModel> ItemsMappingRows { get; } = [];

    private void RebuildItemsMappingRows()
    {
        ItemsMappingRows.Clear();
        foreach (var s in SourceLists)
        {
            if (s.IsSelected) ItemsMappingRows.Add(s);
        }
    }

    /// <summary>
    /// Subset of the selected source rows that ALSO have a detected
    /// Power Apps custom form binding. Rebuilt each time the user enters
    /// the FormsMapping wizard step so deletes / re-selections take
    /// effect. Bound to the per-list editor list on that step.
    /// </summary>
    public ObservableCollection<SelectableListItemViewModel> FormsMappingRows { get; } = [];

    private void RebuildFormsMappingRows()
    {
        FormsMappingRows.Clear();
        foreach (var s in SourceLists)
        {
            if (s.IsSelected && s.HasCustomForm) FormsMappingRows.Add(s);
        }
    }

    /// <summary>
    /// Opens the last successful migration's target list URL in the user's default
    /// browser. Surfaced in the Result card after a successful run so the user can
    /// jump straight to the freshly-migrated list to verify.
    /// </summary>
    [RelayCommand]
    private void OpenTargetUrl()
    {
        var url = LastTargetUrl;
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not open target URL {Url}", url);
        }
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

    /// <summary>
    /// Persists a per-list audit CSV under <c>%LOCALAPPDATA%/LINKK/reports/</c>. One
    /// row per list, columns: source title, target title, target URL, items copied /
    /// failed / skipped, views and formatters replayed, duration, error count and
    /// first error message. Best-effort — if the write fails (read-only drive,
    /// permission, …) we just log it and continue.
    /// </summary>
    private async Task WriteJobReportAsync(Job job, IReadOnlyList<NamedListCopyResult> results)
    {
        // Record the run into the immutable audit trail FIRST — this is what
        // populates the "Journal d'audit" screen. Migrations drive the copy
        // services directly (not JobOrchestrator), so without this the trail
        // would never receive a single event. Audit must never break a run.
        await RecordMigrationAuditAsync(job, results).ConfigureAwait(true);

        if (results.Count == 0)
        {
            return;
        }
        try
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var dir = Path.Combine(localAppData, "LINKK", "reports");
            Directory.CreateDirectory(dir);

            var stamp = DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss");
            var shortId = job.Id.ToString("N")[..8];
            var path = Path.Combine(dir, $"job-{shortId}-{stamp}.csv");

            var sb = new System.Text.StringBuilder();
            sb.AppendLine("SourceTitle;TargetTitle;TargetUrl;ItemsCopied;ItemsFailed;ItemsSkipped;ViewsCopied;ColumnFormatters;DurationSeconds;ErrorCount;FirstError");
            foreach (var r in results)
            {
                var firstError = r.Result.Errors.Count > 0 ? r.Result.Errors[0] : "";
                var targetTitleGuess = ExtractTargetTitleFromUrl(r.Result.TargetListUrl) ?? r.Title;
                sb.Append(Csv(r.Title)).Append(';')
                  .Append(Csv(targetTitleGuess)).Append(';')
                  .Append(Csv(r.Result.TargetListUrl ?? "")).Append(';')
                  .Append(r.Result.ItemsCopied).Append(';')
                  .Append(r.Result.ItemsFailed).Append(';')
                  .Append(r.Result.ItemsSkipped).Append(';')
                  .Append(r.Result.ViewsCopied).Append(';')
                  .Append(r.Result.ColumnFormattersCopied).Append(';')
                  .Append(((int)r.Result.Duration.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(';')
                  .Append(r.Result.Errors.Count).Append(';')
                  .Append(Csv(firstError));
                sb.AppendLine();
            }

            await File.WriteAllTextAsync(path, sb.ToString(), System.Text.Encoding.UTF8).ConfigureAwait(true);
            AppendLog($"Rapport CSV : {path}");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to write migration report CSV");
            AppendLog($"⚠ Rapport CSV non écrit : {ex.Message}");
        }
    }

    /// <summary>
    /// Writes one immutable audit chain entry per migration run: a JobStarted
    /// marker, one ArtifactMigrated / ArtifactFailed per list, and a JobCompleted
    /// summary. This is the sole writer feeding the "Journal d'audit" screen.
    /// Failures here are logged and swallowed — the trail must never abort a run.
    /// </summary>
    private async Task RecordMigrationAuditAsync(Job job, IReadOnlyList<NamedListCopyResult> results)
    {
        var actor = job.Source.TenantDomain;
        try
        {
            await _audit.RecordAsync(new AuditEvent
            {
                Timestamp = DateTimeOffset.UtcNow,
                JobId = job.Id,
                Type = AuditEventType.JobStarted,
                Outcome = AuditOutcome.Info,
                Message = $"Migration « {job.Name} » — {results.Count} liste(s) sélectionnée(s).",
                Actor = actor,
            }, CancellationToken.None).ConfigureAwait(true);

            var migrated = 0;
            var withErrors = 0;
            foreach (var r in results)
            {
                var ok = r.Result.ItemsFailed == 0 && r.Result.FieldsFailed == 0 && r.Result.Errors.Count == 0;
                if (ok) migrated++; else withErrors++;

                var countsJson = System.Text.Json.JsonSerializer.Serialize(new
                {
                    itemsCopied = r.Result.ItemsCopied,
                    itemsSkipped = r.Result.ItemsSkipped,
                    itemsFailed = r.Result.ItemsFailed,
                    viewsCopied = r.Result.ViewsCopied,
                    fieldsFailed = r.Result.FieldsFailed,
                    errorCount = r.Result.Errors.Count,
                });

                var detail = $"{r.Result.ItemsCopied} copiés · {r.Result.ItemsSkipped} ignorés · {r.Result.ItemsFailed} en échec";
                await _audit.RecordAsync(new AuditEvent
                {
                    Timestamp = DateTimeOffset.UtcNow,
                    JobId = job.Id,
                    Type = ok ? AuditEventType.ArtifactMigrated : AuditEventType.ArtifactFailed,
                    Outcome = ok ? AuditOutcome.Success : AuditOutcome.Failure,
                    Kind = ArtifactKind.List,
                    SourcePath = r.Title,
                    TargetPath = r.Result.TargetListUrl,
                    Message = ok
                        ? $"Liste « {r.Title} » migrée — {detail}."
                        : $"Liste « {r.Title} » migrée avec erreurs — {detail}.",
                    Exception = r.Result.Errors.Count > 0 ? r.Result.Errors[0] : null,
                    CountsJson = countsJson,
                    Actor = actor,
                }, CancellationToken.None).ConfigureAwait(true);
            }

            await _audit.RecordAsync(new AuditEvent
            {
                Timestamp = DateTimeOffset.UtcNow,
                JobId = job.Id,
                Type = AuditEventType.JobCompleted,
                Outcome = withErrors > 0 ? AuditOutcome.Failure : AuditOutcome.Info,
                Message = $"Migration « {job.Name} » terminée — {migrated} liste(s) OK, {withErrors} avec erreurs.",
                Actor = actor,
            }, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to record migration audit trail for job {JobId}", job.Id);
            AppendLog($"⚠ Journal d'audit non écrit : {ex.Message}");
        }
    }

    /// <summary>CSV-quote a value: wrap in double-quotes and escape embedded quotes / newlines.</summary>
    private static string Csv(string s)
    {
        if (string.IsNullOrEmpty(s))
        {
            return "";
        }
        var needsQuoting = s.Contains(';') || s.Contains('"') || s.Contains('\n') || s.Contains('\r');
        return needsQuoting ? $"\"{s.Replace("\"", "\"\"")}\"" : s;
    }

    private static string? ExtractTargetTitleFromUrl(string? url)
    {
        if (string.IsNullOrEmpty(url))
        {
            return null;
        }
        // ListCopyService builds target URLs as siteRoot + "/Lists/" + EscapeDataString(title)
        // (or siteRoot + "/" + EscapeDataString(title) for libraries). The last
        // path segment unescaped is the target title we want.
        try
        {
            var lastSlash = url.LastIndexOf('/');
            if (lastSlash < 0 || lastSlash == url.Length - 1)
            {
                return null;
            }
            return Uri.UnescapeDataString(url[(lastSlash + 1)..]);
        }
        catch
        {
            return null;
        }
    }

    partial void OnIsMigratingChanged(bool value)
    {
        RunMigrationCommand.NotifyCanExecuteChanged();
        CancelCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(IsProgressIndeterminate));
    }

    partial void OnPercentCompleteChanged(double value)
    {
        OnPropertyChanged(nameof(IsProgressIndeterminate));
    }

    partial void OnIsLoadingListsChanged(bool value)
    {
        LoadSourceListsCommand.NotifyCanExecuteChanged();
    }
}

/// <summary>
/// Steps of the migration wizard. The order is fixed; each step shows only its
/// own options to keep the page focused. The user navigates with Précédent /
/// Suivant on each step; the final step exposes the Lancer button + journal.
/// </summary>
/// <summary>
/// Steps of the migration wizard. Restructured to 3 user-visible steps —
/// the previous 5-step Selection → SiteStructure → Content → Permissions →
/// Launch flow was both deeper than needed and rendered as one monolithic
/// page, so users couldn't tell where they were. The new flow puts the
/// type-of-migration choice up front (matching ShareGate/AvePoint) and
/// folds every option into a single Options step.
/// </summary>
public enum MigrationStep
{
    /// <summary>Step 1 — type of migration (Structure+Content vs Items only).</summary>
    Mode,
    /// <summary>Step 2 — which source lists / libraries to include.</summary>
    Selection,
    /// <summary>Step 3 (ItemsOnly only) — pick target list + items per source row.
    /// Skipped automatically when global Mode == StructureAndContent.</summary>
    ItemsMapping,
    /// <summary>Step 3.5 (auto-skipped when no selected list has a custom Power
    /// Apps form) — per-list choice between Migrate/Strip + target env picker.
    /// Inserted dynamically only when the form scan finds at least one
    /// binding among the selected source lists.</summary>
    FormsMapping,
    /// <summary>Step 4 — every other toggle (site structure, content prefs, permissions).</summary>
    Options,
}

/// <summary>
/// Final state of a migration run. Drives the outcome banner on the preview
/// rail (background colour, icon, headline) so the user sees at a glance
/// whether the run worked, partially worked, or failed.
/// </summary>
public enum MigrationOutcome
{
    None,
    Success,
    PartialFailure,
    Failure,
    Cancelled,
}
