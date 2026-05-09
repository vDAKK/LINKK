using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LINKK.Application.Jobs;
using LINKK.Domain;
using LINKK.Workers.Discovery;
using LINKK.Workers.MigrationApi.ListCopy;
using LINKK.Workers.MigrationApi.SiteSchema;
using LINKK.Workers.Permissions;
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
    private readonly IJobStore _jobStore;
    private readonly AssessmentViewModel _assessment;
    private readonly MappingsViewModel _mappingsVm;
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
    [ObservableProperty] private bool _copySiteNavigation = true;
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
        IJobStore jobStore,
        AssessmentViewModel assessment,
        MappingsViewModel mappings,
        ILogger<MigrationViewModel> logger)
    {
        _discovery = discovery;
        _listCopy = listCopy;
        _multiListCopy = multiListCopy;
        _depAnalyzer = depAnalyzer;
        _permissions = permissions;
        _siteSchema = siteSchema;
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
                vm.PropertyChanged += OnSelectableChanged;
                SourceLists.Add(vm);
            }
            ApplyFilter();
            UpdateSelectionSummary();

            await targetTask.ConfigureAwait(true);
            RefreshTargetExistsHints();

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
        if (_target is null)
        {
            return;
        }
        try
        {
            var targetItems = await _discovery.EnumerateListsAsync(_target, CancellationToken.None).ConfigureAwait(true);
            foreach (var t in targetItems)
            {
                _targetListTitles.Add(t.Title);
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

    partial void OnFilterTextChanged(string value) => ApplyFilter();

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
    }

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

    private void OnSelectableChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SelectableListItemViewModel.IsSelected))
        {
            UpdateSelectionSummary();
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
        if (CopySiteColumns)
        {
            try
            {
                var siteResult = await _siteSchema.CopySiteColumnsAsync(_source, _target, _cts.Token).ConfigureAwait(true);
                AppendLog($"Site columns: {siteResult.FieldsCreated} créées, {siteResult.FieldsAlreadyPresent} déjà présentes, {siteResult.FieldsSkippedOob} OOB ignorées, {siteResult.FieldsFailed} échec(s).");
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
        }

        // Web-level content types — must come AFTER site columns so the field
        // links can resolve. Lists that reuse a custom CT will then bind to the
        // matching target web CT (same hierarchical ID preserves inheritance).
        if (CopySiteContentTypes)
        {
            try
            {
                var ctResult = await _siteSchema.CopySiteContentTypesAsync(_source, _target, _cts.Token).ConfigureAwait(true);
                AppendLog($"Site content types: {ctResult.ContentTypesCreated} créés, {ctResult.ContentTypesAlreadyPresent} déjà présents, {ctResult.ContentTypesSkippedOob} OOB ignorés, {ctResult.ContentTypesFailed} échec(s) — {ctResult.FieldLinksApplied} liens de champs appliqués.");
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
        }

        // Site navigation — top bar + quick launch. Best done at the end of the
        // site-shell phase so the lists have already been created and their
        // links resolve. URLs pointing inside the source site root are
        // rewritten to the target site root.
        if (CopySiteNavigation)
        {
            try
            {
                var navResult = await _siteSchema.CopyNavigationAsync(_source, _target, _cts.Token).ConfigureAwait(true);
                AppendLog($"Navigation: top {navResult.TopNodesCreated} créés / {navResult.TopNodesAlreadyPresent} présents, quick-launch {navResult.QuickLaunchNodesCreated} créés / {navResult.QuickLaunchNodesAlreadyPresent} présents, {navResult.Failed} échec(s).");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Navigation copy failed — site nav will be left as the target's default.");
                AppendLog($"⚠ Copie de la navigation échouée : {ex.Message}");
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
            bool? perListCopyItems = s.CopyItems ? null : false;
            if (renamed is not null || perListCopyItems is not null)
            {
                overrides[id] = new PerListOverride
                {
                    TargetTitle = renamed,
                    CopyItems = perListCopyItems,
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
    }

    partial void OnIsLoadingListsChanged(bool value)
    {
        LoadSourceListsCommand.NotifyCanExecuteChanged();
    }
}
