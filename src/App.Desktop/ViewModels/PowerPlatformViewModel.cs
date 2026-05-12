using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LINKK.Workers.PowerPlatform;
using Microsoft.Extensions.Logging;

namespace LINKK.Desktop.ViewModels;

/// <summary>
/// Editable view of one solution environment variable. <see cref="TargetValue"/>
/// is pre-filled with the source value so unchanged variables import without
/// surprise; the user edits it in place. Consumed by
/// <see cref="SolutionZipRewriter.RewriteEnvironmentVariableValues"/>.
/// </summary>
public partial class EnvVariableMappingViewModel : ObservableObject
{
    public SolutionEnvironmentVariable Definition { get; }

    /// <summary>
    /// User-edited target value sent to Dataverse via ComponentParameters
    /// at import time. Empty means "no override" — the target env will use
    /// whatever value (or no value) it already has. For DataSource types,
    /// the solution carries no default, so this starts empty by design.
    /// </summary>
    [ObservableProperty] private string _targetValue;

    /// <summary>
    /// Per-environment value read from the source env's Dataverse (via
    /// <see cref="IPowerPlatformDiscoveryService.GetEnvironmentVariableValuesAsync"/>).
    /// Solutions don't carry this — it has to be fetched separately after
    /// the scan. Null until the fetch completes; displayed in the UI so
    /// the user can copy-paste / cherry-pick when filling target.
    /// </summary>
    [ObservableProperty] private string? _sourceValue;

    public string SchemaName => Definition.SchemaName;
    public string? DisplayName => Definition.DisplayName;
    public string Type => Definition.Type;
    public string? ApiId => Definition.ApiId;
    /// <summary>Default value bundled in the solution zip (Text/Number only; null for DataSource).</summary>
    public string? BundledDefault => Definition.DefaultValue;

    /// <summary>True for a SharePoint Site env var (parameterkey dataset/site/empty + sharepointonline).</summary>
    public bool IsSharePointSite =>
        (ConnectorName?.Contains("sharepointonline", StringComparison.OrdinalIgnoreCase) ?? false)
        && (string.IsNullOrEmpty(ParameterKey) || ParameterKey is "dataset" or "site" or "uri" or "url");

    /// <summary>True for a SharePoint List env var (parameterkey table/list + sharepointonline).</summary>
    public bool IsSharePointList =>
        (ConnectorName?.Contains("sharepointonline", StringComparison.OrdinalIgnoreCase) ?? false)
        && (ParameterKey is "table" or "list");

    /// <summary>Lists offered by the picker when this row is a SP List whose
    /// parent Site has had its target URL filled. Populated by the parent VM
    /// once the lists are fetched from Graph; empty until then.</summary>
    public ObservableCollection<SharePointListSummary> AvailableLists { get; } = [];

    /// <summary>User-picked list — when set, writes the corresponding JSON
    /// to <see cref="TargetValue"/> via the partial change handler so the
    /// ComponentParameters payload is correctly shaped at import.</summary>
    [ObservableProperty] private SharePointListSummary? _selectedList;

    /// <summary>True while we're querying Graph for this row's site lists.</summary>
    [ObservableProperty] private bool _isLoadingLists;

    /// <summary>True when a list picker should show (List env var + lists loaded).</summary>
    public bool ShowListPicker => IsSharePointList && AvailableLists.Count > 0;

    partial void OnSelectedListChanged(SharePointListSummary? value)
    {
        if (value is null) return;
        // Build the canonical Power Platform "list-typed env-var value" JSON.
        // The parent VM also passes us the site URL so the {siteUrl, listId}
        // pair stays in sync — we read it back from _parentSiteUrl which is
        // set during the cascade.
        if (string.IsNullOrEmpty(_parentSiteUrl)) return;
        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            schemaVersion = "1.0",
            parameters = new
            {
                data = new
                {
                    siteUrl = _parentSiteUrl,
                    listId = value.Id,
                },
            },
        });
        TargetValue = json;
    }

    /// <summary>Site URL stamped by the parent VM when the user fills its parent's TargetValue.
    /// Used as the siteUrl half of the (siteUrl, listId) JSON value generated on list pick.</summary>
    private string? _parentSiteUrl;

    public void SetParentSiteUrl(string? siteUrl) => _parentSiteUrl = siteUrl;

    public void OnAvailableListsChanged() => OnPropertyChanged(nameof(ShowListPicker));
    public string? ConnectorName => Definition.ConnectorName;
    public string? ParameterKey => Definition.ParameterKey;
    public string? ParentSchemaName => Definition.ParentSchemaName;

    /// <summary>True when this env var declares an explicit parent dependency.</summary>
    public bool HasParent => !string.IsNullOrEmpty(ParentSchemaName);

    /// <summary>
    /// Human-readable label for the connector + sub-type pill in the UI.
    /// Examples: "SharePoint • Liste", "SharePoint • Site", "Dataverse • Table".
    /// </summary>
    public string SubtypeLabel
    {
        get
        {
            var connector = ConnectorLabel;
            var sub = ParameterKey switch
            {
                "site" => "Site",
                "table" => "Liste",
                "list" => "Liste",
                "library" => "Bibliothèque",
                "documentlibrary" => "Bibliothèque",
                "drive" => "Drive",
                "field" => "Champ",
                "column" => "Colonne",
                _ => ParameterKey ?? "?",
            };
            return string.IsNullOrEmpty(connector) ? sub : $"{connector} • {sub}";
        }
    }

    /// <summary>Short connector display name (e.g. "SharePoint", "Dataverse").</summary>
    public string ConnectorLabel
    {
        get
        {
            var c = ConnectorName ?? "";
            if (c.Contains("sharepointonline", StringComparison.OrdinalIgnoreCase)) return "SharePoint";
            if (c.Contains("commondataservice", StringComparison.OrdinalIgnoreCase)) return "Dataverse";
            if (c.Contains("office365groups", StringComparison.OrdinalIgnoreCase)) return "M365 Groups";
            if (c.Contains("office365users", StringComparison.OrdinalIgnoreCase)) return "M365 Users";
            // Strip the "shared_" prefix many connectors carry.
            return c.StartsWith("shared_", StringComparison.OrdinalIgnoreCase) ? c[7..] : c;
        }
    }

    public EnvVariableMappingViewModel(SolutionEnvironmentVariable def)
    {
        Definition = def;
        // Solutions don't carry a default for DataSource types — TargetValue
        // starts empty. For Text/Number/Boolean defaults can exist; pre-fill.
        _targetValue = def.DefaultValue ?? string.Empty;
        AvailableLists.CollectionChanged += (_, _) => OnAvailableListsChanged();
    }
}

/// <summary>
/// One categorisation bucket displayed as its own card in the env-vars
/// section of the UI. Buckets are derived from each variable's type +
/// (when DataSource) data-source schema, so SharePoint sites, lists and
/// libraries land in distinct groups instead of all under a generic
/// "DataSource" header. The label is in French to match the rest of the
/// view; ordering is set by <see cref="SortKey"/> so Sites come before
/// Lists come before Libraries (mirrors logical dependency order).
/// </summary>
public sealed class EnvVarGroupViewModel
{
    public required string Label { get; init; }
    public required int SortKey { get; init; }
    public required string? Hint { get; init; }
    public ObservableCollection<EnvVariableMappingViewModel> Items { get; } = [];
}

/// <summary>
/// Editable view of a connection reference. Carries the source-side info
/// (logical name + connector) and the user's chosen target connection so
/// the import can pre-bind via ComponentParameters. <see cref="AvailableConnections"/>
/// is populated once the target env is selected — until then the dropdown
/// is empty and the user sees "Choisir un env. cible pour lister".
/// </summary>
public partial class ConnectionRefViewModel : ObservableObject
{
    public string LogicalName { get; }
    public string? DisplayName { get; }
    public string ConnectorId { get; }
    public string ConnectorName { get; }

    /// <summary>Connector short name extracted from <see cref="ConnectorId"/>
    /// (e.g. "shared_sharepointonline"). Used to query connections of the
    /// matching connector in the target env.</summary>
    public string ConnectorLabel
    {
        get
        {
            if (string.IsNullOrEmpty(ConnectorName)) return "?";
            var underscoreIdx = ConnectorName.IndexOf('_');
            return underscoreIdx >= 0 ? ConnectorName[(underscoreIdx + 1)..] : ConnectorName;
        }
    }

    /// <summary>Connections in the target env that match this connector.
    /// Populated by the parent VM after the user picks the target env.</summary>
    public ObservableCollection<PowerPlatformConnection> AvailableConnections { get; } = [];

    /// <summary>User-picked target connection. Null = no binding emitted at import
    /// time, the user has to rebind manually in Power Apps afterwards.</summary>
    [ObservableProperty] private PowerPlatformConnection? _selectedConnection;

    /// <summary>True while connections are being fetched from the target env.</summary>
    [ObservableProperty] private bool _isLoadingConnections;

    /// <summary>
    /// Open the Power Apps make portal at the connection-creation page for
    /// this connector + target env. The portal handles the OAuth consent
    /// flow that the management API doesn't expose. After the user creates
    /// the connection in their browser, they come back and click
    /// "Rafraîchir" to re-pull the list. Stamped lazily by the parent VM
    /// when TargetEnvironment changes.
    /// </summary>
    [ObservableProperty] private string? _createConnectionUrl;

    /// <summary>True when <see cref="CreateConnectionUrl"/> is set — drives
    /// the "Créer…" button's visibility per row.</summary>
    public bool CanCreate => !string.IsNullOrEmpty(CreateConnectionUrl);

    partial void OnCreateConnectionUrlChanged(string? value) => OnPropertyChanged(nameof(CanCreate));

    [RelayCommand]
    private void CreateConnection()
    {
        if (string.IsNullOrEmpty(CreateConnectionUrl)) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(CreateConnectionUrl) { UseShellExecute = true });
        }
        catch
        {
            // Best-effort — if Process.Start fails (sandbox, headless),
            // the URL is still in CreateConnectionUrl so a power user can
            // copy it from the tooltip. Not worth a toast.
        }
    }

    public ConnectionRefViewModel(string logicalName, string? displayName, string connectorId)
    {
        LogicalName = logicalName;
        DisplayName = displayName;
        ConnectorId = connectorId;
        // Extract the connector short name (last segment after the last slash
        // in the OData connectorid). E.g.
        // "/providers/Microsoft.PowerApps/apis/shared_sharepointonline" →
        // "shared_sharepointonline".
        var idx = connectorId.LastIndexOf('/');
        ConnectorName = idx >= 0 && idx < connectorId.Length - 1 ? connectorId[(idx + 1)..] : connectorId;
    }
}

/// <summary>
/// POC view-model wiring the new Power Platform discovery service to a
/// minimal three-pane UI: environments → solutions → detected SharePoint
/// references. End-to-end test rig for the auth + BAP + Dataverse +
/// solution-zip-parse path. No migration yet — that's the next phase.
/// </summary>
public partial class PowerPlatformViewModel : ViewModelBase
{
    private readonly IPowerPlatformDiscoveryService _discovery;
    private readonly ILogger<PowerPlatformViewModel> _logger;

    public ObservableCollection<PowerPlatformEnvironment> Environments { get; } = [];
    public ObservableCollection<PowerPlatformSolution> Solutions { get; } = [];
    /// <summary>Editable environment variables — Phase A's main rebinding axis.</summary>
    public ObservableCollection<EnvVariableMappingViewModel> EnvironmentVariables { get; } = [];
    /// <summary>Same env vars grouped by category for the UI. Built from
    /// <see cref="EnvironmentVariables"/> right after a successful scan.</summary>
    public ObservableCollection<EnvVarGroupViewModel> EnvironmentVariableGroups { get; } = [];
    /// <summary>Detected connection references (display only — rebinding in Phase B).</summary>
    public ObservableCollection<ConnectionRefViewModel> ConnectionReferences { get; } = [];

    [ObservableProperty] private PowerPlatformEnvironment? _selectedEnvironment;
    [ObservableProperty] private PowerPlatformEnvironment? _targetEnvironment;
    [ObservableProperty] private PowerPlatformSolution? _selectedSolution;
    [ObservableProperty] private bool _isLoadingEnvironments;
    [ObservableProperty] private bool _isLoadingSolutions;
    [ObservableProperty] private bool _isExporting;
    [ObservableProperty] private bool _isImporting;
    [ObservableProperty] private double _importProgress;
    /// <summary>True = import the solution as managed (sealed customisations,
    /// upgradeable). False = unmanaged (the target env can keep editing).
    /// Defaults to unmanaged because the typical POC flow is "iterate on
    /// the target".</summary>
    [ObservableProperty] private bool _importAsManaged;
    [ObservableProperty] private string _statusText = "Connectez-vous pour lister les environnements.";

    /// <summary>
    /// Human-readable summary of the importjob.data XML when the last import
    /// completed with errors. Empty on success or before any import.
    /// Surfaced in the Import card so the user doesn't have to leave LINKK
    /// to figure out what failed.
    /// </summary>
    [ObservableProperty] private string _importErrorDetail = "";

    /// <summary>
    /// Last exported solution .zip kept in memory between scan and import so
    /// the user can validate the SharePoint refs first, pick a target env,
    /// then import without re-exporting (which on a 1MB+ solution is a
    /// noticeable round-trip).
    /// </summary>
    private byte[]? _lastExportedZip;
    /// <summary>True after a successful Export+Scan — drives the visibility
    /// of the Import card so the user can't import before having something to
    /// import.</summary>
    [ObservableProperty] private bool _hasExportedSolution;

    public PowerPlatformViewModel(IPowerPlatformDiscoveryService discovery, ILogger<PowerPlatformViewModel> logger)
    {
        _discovery = discovery;
        _logger = logger;
    }

    /// <summary>
    /// Pull the "user-friendly" failure summary out of importjob.data XML.
    /// The XML is a nested mess of <c>&lt;result&gt;</c> elements; we grep
    /// the high-signal attributes (result=failure, errorcode, errortext)
    /// and emit one line per failure. Order-preserving so the first error
    /// (root cause) shows up first.
    /// </summary>
    private static string ExtractFailureSummary(string dataXml)
    {
        if (string.IsNullOrWhiteSpace(dataXml)) return "(import data XML vide)";
        try
        {
            var lines = new List<string>();
            var rx = new System.Text.RegularExpressions.Regex(
                "<result[^>]*result=\"(?<r>[^\"]*)\"[^>]*errorcode=\"(?<c>[^\"]*)\"[^>]*errortext=\"(?<t>[^\"]*)\"",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            foreach (System.Text.RegularExpressions.Match m in rx.Matches(dataXml))
            {
                var verdict = m.Groups["r"].Value;
                if (!string.Equals(verdict, "failure", StringComparison.OrdinalIgnoreCase)) continue;
                var code = m.Groups["c"].Value;
                var text = System.Net.WebUtility.HtmlDecode(m.Groups["t"].Value);
                lines.Add($"• [{code}] {text}");
                if (lines.Count >= 20) break; // cap for the UI
            }
            return lines.Count == 0 ? "(aucune erreur structurée trouvée — voir log pour le XML complet)" : string.Join("\n", lines);
        }
        catch
        {
            return "(impossible de parser le XML de l'import job)";
        }
    }

    [RelayCommand]
    private async Task LoadEnvironmentsAsync()
    {
        IsLoadingEnvironments = true;
        StatusText = "Authentification en cours… (popup MSAL au premier appel)";
        Environments.Clear();
        Solutions.Clear();
        EnvironmentVariables.Clear();
        ConnectionReferences.Clear();
        try
        {
            var envs = await _discovery.ListEnvironmentsAsync(CancellationToken.None).ConfigureAwait(true);
            foreach (var e in envs) Environments.Add(e);
            StatusText = $"{envs.Count} environnement(s) chargé(s).";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "ListEnvironments failed");
            StatusText = $"Erreur : {ex.Message}";
            ToastBus.Show($"Power Platform : {ex.Message}", ToastType.Error);
        }
        finally
        {
            IsLoadingEnvironments = false;
        }
    }

    partial void OnSelectedEnvironmentChanged(PowerPlatformEnvironment? value)
    {
        Solutions.Clear();
        EnvironmentVariables.Clear();
        ConnectionReferences.Clear();
        if (value is null) return;
        _ = LoadSolutionsAsync(value);
    }

    partial void OnTargetEnvironmentChanged(PowerPlatformEnvironment? value)
    {
        // When the user picks (or changes) the target env, refresh every
        // connection-ref's AvailableConnections so the per-ref picker has
        // accurate choices. Existing SelectedConnection values are cleared
        // because they'd belong to the previously-picked env.
        foreach (var cr in ConnectionReferences)
        {
            cr.AvailableConnections.Clear();
            cr.SelectedConnection = null;
            cr.CreateConnectionUrl = value is null ? null
                : $"https://make.powerapps.com/environments/{value.Id}/connections/available?apiName={cr.ConnectorName}";
        }
        if (value is null) return;
        _ = LoadConnectionsForTargetAsync(value);
    }

    /// <summary>
    /// Fired by each <see cref="EnvVariableMappingViewModel"/> when its
    /// TargetValue changes. We only care about Sites — when a user fills
    /// in (or clears) a site URL, cascade the change to every dependent
    /// List variable so their picker reloads.
    /// </summary>
    private void OnEnvVarRowChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(EnvVariableMappingViewModel.TargetValue)) return;
        if (sender is not EnvVariableMappingViewModel siteRow) return;
        if (!siteRow.IsSharePointSite) return;
        _ = CascadeSiteToChildrenAsync(siteRow);
    }

    /// <summary>
    /// Extract the site URL from a Site env var's TargetValue, fetch its
    /// lists via Graph, and stamp every dependent List env var so its
    /// picker shows the right choices. Best-effort — Graph failures (no
    /// scope, bad URL) leave the children's pickers empty and the user can
    /// still type the list GUID by hand.
    /// </summary>
    private async Task CascadeSiteToChildrenAsync(EnvVariableMappingViewModel siteRow)
    {
        var url = ExtractSiteUrl(siteRow.TargetValue);
        var children = EnvironmentVariables
            .Where(v => v.IsSharePointList
                        && string.Equals(v.ParentSchemaName, siteRow.SchemaName, StringComparison.OrdinalIgnoreCase))
            .ToList();
        // Clear pickers first so the UI reflects "loading" even if the URL
        // is junk and we end up with zero results.
        foreach (var c in children)
        {
            c.AvailableLists.Clear();
            c.SelectedList = null;
            c.SetParentSiteUrl(url);
        }
        if (string.IsNullOrWhiteSpace(url)) return;

        foreach (var c in children) c.IsLoadingLists = true;
        try
        {
            // ListSiteListsAsync now takes a TenantConnection (SP REST auth
            // path needs the user's app-registration credentials in tenants
            // without first-party SP delegated pre-consent). For the env-var
            // picker we synthesize a minimal connection from the URL — same
            // fallback behavior as before, just routed through the new API.
            if (!Uri.TryCreate(url, UriKind.Absolute, out var siteUri)) return;
            var conn = new LINKK.Domain.TenantConnection
            {
                TenantId = Guid.Empty,
                TenantDomain = siteUri.Host,
                SiteUrl = siteUri,
                AppClientId = Guid.Empty,
            };
            var lists = await _discovery.ListSiteListsAsync(conn, CancellationToken.None).ConfigureAwait(true);
            foreach (var c in children)
            {
                // Filter pickers by row sub-type: pure Lists pick from generic
                // lists; Library variables pick from doc libraries. Sloppy
                // fallback keeps everything visible if the template is null.
                IEnumerable<SharePointListSummary> filtered = lists;
                if (string.Equals(c.ParameterKey, "library", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(c.ParameterKey, "documentlibrary", StringComparison.OrdinalIgnoreCase))
                {
                    filtered = lists.Where(l => string.Equals(l.WebTemplate, "documentLibrary", StringComparison.OrdinalIgnoreCase));
                }
                else if (string.Equals(c.ParameterKey, "table", StringComparison.OrdinalIgnoreCase)
                         || string.Equals(c.ParameterKey, "list", StringComparison.OrdinalIgnoreCase))
                {
                    filtered = lists.Where(l => !string.Equals(l.WebTemplate, "documentLibrary", StringComparison.OrdinalIgnoreCase));
                }
                foreach (var l in filtered.OrderBy(l => l.DisplayName, StringComparer.OrdinalIgnoreCase))
                    c.AvailableLists.Add(l);
            }
            _logger.LogInformation("Cascaded site '{Site}': {Total} lists, {Children} dependent env var(s).",
                url, lists.Count, children.Count);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Cascade site → lists failed for {Url}", url);
        }
        finally
        {
            foreach (var c in children) c.IsLoadingLists = false;
        }
    }

    /// <summary>
    /// Pull a site URL out of an env var's stored value. Accepts:
    ///   - A bare URL (older or simplified solutions): returned as-is
    ///   - The canonical JSON envelope: <c>{"parameters":{"data":{"siteUrl":"…"}}}</c>
    /// Returns null if nothing usable was found.
    /// </summary>
    private static string? ExtractSiteUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var t = raw.Trim();
        if (t.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || t.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return t;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(t);
            var root = doc.RootElement;
            if (root.TryGetProperty("parameters", out var p)
                && p.ValueKind == System.Text.Json.JsonValueKind.Object
                && p.TryGetProperty("data", out var d)
                && d.ValueKind == System.Text.Json.JsonValueKind.Object)
            {
                if (d.TryGetProperty("siteUrl", out var s) && s.ValueKind == System.Text.Json.JsonValueKind.String)
                    return s.GetString();
                if (d.TryGetProperty("dataSourceUrl", out var ds) && ds.ValueKind == System.Text.Json.JsonValueKind.String)
                    return ds.GetString();
            }
        }
        catch { }
        return null;
    }

    /// <summary>
    /// Build the per-category grouping over <see cref="EnvironmentVariables"/>.
    /// Categories are derived from each variable's type (Text / Number /
    /// Boolean / JSON / Secret) and, for DataSource type, from the
    /// data-source schema parsed out of the JSON default value (sites
    /// before lists before libraries, mirroring the logical dependency
    /// order). Sites come first so the user can edit them before the
    /// dependent rows.
    /// </summary>
    private void RebuildEnvVarGroups()
    {
        EnvironmentVariableGroups.Clear();
        if (EnvironmentVariables.Count == 0) return;

        var groups = new Dictionary<string, EnvVarGroupViewModel>(StringComparer.OrdinalIgnoreCase);
        foreach (var v in EnvironmentVariables)
        {
            var (label, sortKey, hint) = CategoriseEnvVar(v);
            if (!groups.TryGetValue(label, out var g))
            {
                g = new EnvVarGroupViewModel { Label = label, SortKey = sortKey, Hint = hint };
                groups[label] = g;
            }
            g.Items.Add(v);
        }
        foreach (var g in groups.Values.OrderBy(g => g.SortKey).ThenBy(g => g.Label, StringComparer.OrdinalIgnoreCase))
        {
            EnvironmentVariableGroups.Add(g);
        }
    }

    /// <summary>
    /// Map one env variable to a (label, sortKey, hint) tuple that drives
    /// the grouping. SortKey controls the visual order of the cards:
    /// dependency-first (Sites → Drives → Lists / Libraries → Text → other).
    /// </summary>
    private static (string Label, int SortKey, string? Hint) CategoriseEnvVar(EnvVariableMappingViewModel v)
    {
        // DataSource types: discriminate by (connector, parameterKey).
        // Sites first so the user edits them before dependent rows; lists/
        // libraries/fields after their parents.
        if (string.Equals(v.Type, "DataSource", StringComparison.OrdinalIgnoreCase))
        {
            var conn = v.ConnectorName ?? "";
            var pk = v.ParameterKey ?? "";
            if (conn.Contains("sharepointonline", StringComparison.OrdinalIgnoreCase))
            {
                // SP env vars typed as DataSource use the connector-generic
                // parameter-key vocabulary: "dataset" = the SP site itself
                // (the connector calls a site a "dataset" because the
                // concept generalises across data providers), "table" = a
                // list, "library" / "documentlibrary" = doc library,
                // "field" / "column" = a single column inside a list,
                // "drive" = OneDrive / DocLib drive. Empty / null is also
                // a site in older solutions where no parameterkey was set.
                if (string.IsNullOrEmpty(pk) || pk is "site" or "dataset" or "uri" or "url")
                    return ("Sites SharePoint", 10, "Édite ces sites en premier — listes/bibliothèques en dépendent.");
                return pk switch
                {
                    "drive" => ("Drives / Bibliothèques de documents (SP)", 20, "Dépendent d'un site parent."),
                    "library" or "documentlibrary" => ("Bibliothèques SharePoint", 25, "Dépendent d'un site parent."),
                    "table" or "list" => ("Listes SharePoint", 30, "Dépendent d'un site parent."),
                    "field" or "column" => ("Champs SharePoint", 35, "Dépendent d'une liste parent."),
                    _ => ($"Autres ressources SharePoint ({pk})", 38, null),
                };
            }
            if (conn.Contains("commondataservice", StringComparison.OrdinalIgnoreCase))
                return ("Tables Dataverse", 40, null);
            if (conn.Contains("office365groups", StringComparison.OrdinalIgnoreCase))
                return ("M365 Groups", 42, null);
            return ($"Autres sources ({v.ConnectorLabel})", 50, null);
        }
        return v.Type switch
        {
            "Text" => ("Texte", 60, null),
            "Number" => ("Nombre", 70, null),
            "Boolean" => ("Booléen", 80, null),
            "JSON" => ("JSON", 90, null),
            "Secret" => ("Secret", 95, "Les secrets sont stockés chiffrés côté Dataverse — laisser vide pour ne pas écraser le secret cible."),
            _ => (string.IsNullOrEmpty(v.Type) ? "Autre" : v.Type, 100, null),
        };
    }

    /// <summary>
    /// Re-pull connections from the target env. Used by the "Rafraîchir"
    /// button after the user has created a new connection in their browser
    /// — without this, the dropdown would still show the cached pre-create
    /// list.
    /// </summary>
    [RelayCommand]
    private async Task RefreshConnectionsAsync()
    {
        if (TargetEnvironment is null) return;
        await LoadConnectionsForTargetAsync(TargetEnvironment).ConfigureAwait(true);
    }

    /// <summary>
    /// Raised when the user clicks "Cloner le site SharePoint (LINKK)".
    /// ShellViewModel subscribes and drives the cross-tab navigation:
    /// pre-fills the source SP URL on the Connection tab, navigates to it,
    /// and remembers to return here once the migration completes. The arg
    /// is the source SP site URL extracted from the Site env var.
    /// </summary>
    public event EventHandler<string>? SpCloneRequested;

    /// <summary>
    /// "Cloner le site SharePoint (LINKK)". Pulls the source SP URL out of
    /// the detected Site env var (Dataverse source value), then fires
    /// <see cref="SpCloneRequested"/> so the Shell can navigate the user
    /// to Connexions with the source pre-filled. ShellViewModel will route
    /// them back here once <see cref="MigrationViewModel.MigrationCompleted"/>
    /// fires.
    /// </summary>
    [RelayCommand]
    private void OpenSiteMigration()
    {
        var siteVar = EnvironmentVariables.FirstOrDefault(v => v.IsSharePointSite);
        if (siteVar is null)
        {
            ToastBus.Show("Aucune variable Site SP détectée dans la solution exportée.", ToastType.Warning);
            return;
        }
        var url = ExtractSiteUrl(siteVar.SourceValue) ?? ExtractSiteUrl(siteVar.TargetValue);
        if (string.IsNullOrEmpty(url))
        {
            ToastBus.Show("URL source absente — vérifier que la solution contient bien une variable Site.", ToastType.Warning);
            return;
        }
        SpCloneRequested?.Invoke(this, url);
    }

    private async Task LoadConnectionsForTargetAsync(PowerPlatformEnvironment target)
    {
        // Group by connector first so each unique connector is queried once,
        // not once per ref (4 SP refs → 1 ListConnectionsAsync call).
        var byConnector = ConnectionReferences
            .GroupBy(c => c.ConnectorName, StringComparer.OrdinalIgnoreCase)
            .ToList();
        foreach (var group in byConnector)
        {
            foreach (var cr in group) cr.IsLoadingConnections = true;
            try
            {
                var conns = await _discovery.ListConnectionsAsync(target, group.Key, CancellationToken.None).ConfigureAwait(true);
                foreach (var cr in group)
                {
                    cr.AvailableConnections.Clear();
                    foreach (var c in conns) cr.AvailableConnections.Add(c);
                    // Heuristic auto-pick: if there's exactly one connection
                    // of this connector, pre-select it. Reduces clicks in the
                    // common case (one SP connection on the target env).
                    if (conns.Count == 1) cr.SelectedConnection = conns[0];
                }
                _logger.LogInformation("Loaded {Count} connection(s) for connector '{Connector}' on env '{Env}'.",
                    conns.Count, group.Key, target.DisplayName);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "ListConnections failed for connector '{Connector}'", group.Key);
            }
            finally
            {
                foreach (var cr in group) cr.IsLoadingConnections = false;
            }
        }
    }

    private async Task LoadSolutionsAsync(PowerPlatformEnvironment env)
    {
        IsLoadingSolutions = true;
        StatusText = $"Chargement des solutions pour {env.DisplayName}…";
        try
        {
            var sols = await _discovery.ListSolutionsAsync(env, CancellationToken.None).ConfigureAwait(true);
            foreach (var s in sols.OrderBy(s => s.FriendlyName)) Solutions.Add(s);
            StatusText = $"{sols.Count} solution(s) dans {env.DisplayName}.";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "ListSolutions failed");
            StatusText = $"Erreur : {ex.Message}";
            ToastBus.Show($"Power Platform : {ex.Message}", ToastType.Error);
        }
        finally
        {
            IsLoadingSolutions = false;
        }
    }

    /// <summary>
    /// Export the selected solution + scan its zip for SharePoint connection
    /// references. This is the POC's bottom-line validation: if SP refs land
    /// in the inventory output with the expected env vars / conn refs,
    /// the auth + export + parse path is sound and we can build the
    /// cross-env import flow on top.
    /// </summary>
    [RelayCommand]
    private async Task ExportAndScanAsync()
    {
        if (SelectedEnvironment is null || SelectedSolution is null) return;
        IsExporting = true;
        HasExportedSolution = false;
        _lastExportedZip = null;
        EnvironmentVariables.Clear();
        EnvironmentVariableGroups.Clear();
        ConnectionReferences.Clear();
        StatusText = $"Export de « {SelectedSolution.FriendlyName} »…";
        try
        {
            // managed flag is set at EXPORT time — Dataverse's ExportSolution
            // produces either an .zip (unmanaged) or _managed.zip (sealed)
            // archive. The import call just imports whatever's in the zip,
            // so the user's "Importer en managed" choice flows here.
            var zipBytes = await _discovery.ExportSolutionAsync(
                SelectedEnvironment, SelectedSolution.UniqueName, managed: ImportAsManaged,
                CancellationToken.None).ConfigureAwait(true);
            _lastExportedZip = zipBytes;
            HasExportedSolution = true;
            StatusText = $"Solution exportée ({zipBytes.Length:N0} octets). Analyse en cours…";

            var inventory = SolutionInspector.Inspect(zipBytes, _logger);
            foreach (var v in inventory.EnvironmentVariables)
            {
                var vm = new EnvVariableMappingViewModel(v);
                // Watch every row's TargetValue: when a Site row gets a URL,
                // trigger the Graph lookup + populate child Lists' pickers.
                vm.PropertyChanged += OnEnvVarRowChanged;
                EnvironmentVariables.Add(vm);
            }
            foreach (var c in inventory.ConnectionReferences)
                ConnectionReferences.Add(new ConnectionRefViewModel(c.LogicalName, c.DisplayName, c.ConnectorId));
            RebuildEnvVarGroups();

            // Fetch the SOURCE env's current env-variable values + populate
            // SourceValue on each row. Solutions don't carry this — without
            // this call the UI can't show "what is it set to today in the
            // source env" which is the typical anchor when filling the target.
            try
            {
                var sourceValues = await _discovery.GetEnvironmentVariableValuesAsync(SelectedEnvironment, CancellationToken.None).ConfigureAwait(true);
                foreach (var v in EnvironmentVariables)
                {
                    if (sourceValues.TryGetValue(v.SchemaName, out var sv)) v.SourceValue = sv;
                    else v.SourceValue = v.BundledDefault; // Text/Number defaults
                }
                _logger.LogInformation("Fetched {Count} source env-var value(s) from {Env}.", sourceValues.Count, SelectedEnvironment.DisplayName);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Source env-var values fetch failed — UI will show no source side.");
            }

            // If the user already picked a target env (e.g. they swap solution
            // after picking target), re-load connections for the freshly-
            // detected conn refs against that env.
            if (TargetEnvironment is not null)
            {
                _ = LoadConnectionsForTargetAsync(TargetEnvironment);
            }

            StatusText = $"{EnvironmentVariables.Count} variable(s) d'env. + {ConnectionReferences.Count} connection ref(s). Éditez les valeurs et sélectionnez un env. cible.";
            _logger.LogInformation("PowerPlatform: {Vars} env vars, {Conns} conn refs detected on solution '{Sol}'.",
                EnvironmentVariables.Count, ConnectionReferences.Count, SelectedSolution.UniqueName);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Solution export+scan failed");
            StatusText = $"Erreur : {ex.Message}";
            ToastBus.Show($"Power Platform : {ex.Message}", ToastType.Error);
        }
        finally
        {
            IsExporting = false;
        }
    }

    /// <summary>
    /// Import the previously-exported solution into <see cref="TargetEnvironment"/>.
    /// Dataverse import is async — we enqueue the job, then poll <c>importjobs/{id}</c>
    /// every 2s for progress. The poll interval is deliberate: too fast hammers
    /// the throttle, too slow makes the bar look frozen. Two seconds is the
    /// industry default for Dataverse async polling.
    /// </summary>
    [RelayCommand]
    private async Task ImportToTargetAsync()
    {
        if (_lastExportedZip is null || _lastExportedZip.Length == 0)
        {
            ToastBus.Show("Aucune solution exportée à importer.", ToastType.Warning);
            return;
        }
        if (TargetEnvironment is null)
        {
            ToastBus.Show("Sélectionnez un environnement cible.", ToastType.Warning);
            return;
        }
        if (SelectedEnvironment is not null && TargetEnvironment.Id == SelectedEnvironment.Id)
        {
            ToastBus.Show("La cible doit être différente de la source.", ToastType.Warning);
            return;
        }
        IsImporting = true;
        ImportProgress = 0;
        ImportErrorDetail = "";
        StatusText = $"Import de la solution vers « {TargetEnvironment.DisplayName} »…";
        try
        {
            // Env variable target values flow through ComponentParameters,
            // not zip rewriting — DataSource env vars carry no <defaultvalue>
            // node in the exported XML (they're env-specific by design), so
            // there's nothing to patch in the zip. Dataverse takes the
            // override at import time and stores it on the target env.
            byte[] zipToImport = _lastExportedZip;
            Dictionary<string, string>? envVarValues = null;
            var filled = EnvironmentVariables
                .Where(v => !string.IsNullOrWhiteSpace(v.TargetValue))
                .ToList();
            if (filled.Count > 0)
            {
                envVarValues = filled.ToDictionary(
                    v => v.SchemaName,
                    v => v.TargetValue,
                    StringComparer.OrdinalIgnoreCase);
                _logger.LogInformation("Sending {Count} env variable value(s) via ComponentParameters at import.", envVarValues.Count);
            }

            // Collect the user's connection-ref bindings so the import can
            // pre-wire them. Refs without a SelectedConnection are skipped —
            // they'll have to be bound manually in Power Apps after import
            // (or in a later iteration we'll surface a warning here).
            Dictionary<string, string>? connRefBindings = null;
            var bound = ConnectionReferences.Where(c => c.SelectedConnection is not null).ToList();
            if (bound.Count > 0)
            {
                connRefBindings = bound.ToDictionary(
                    c => c.LogicalName,
                    c => c.SelectedConnection!.Id,
                    StringComparer.OrdinalIgnoreCase);
                _logger.LogInformation("Pre-binding {Count} connection reference(s) at import time.", connRefBindings.Count);
            }

            var jobId = await _discovery.StartImportSolutionAsync(
                TargetEnvironment, zipToImport,
                overwriteUnmanagedCustomizations: true, publishWorkflows: true,
                connectionReferenceBindings: connRefBindings,
                environmentVariableValues: envVarValues,
                CancellationToken.None).ConfigureAwait(true);

            // Poll loop — give up after 30 minutes to avoid hanging forever
            // on a wedged async operation; in practice imports complete in
            // seconds for small solutions, minutes for big ones.
            var deadline = DateTime.UtcNow.AddMinutes(30);
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(2000).ConfigureAwait(true);
                var status = await _discovery.GetImportStatusAsync(TargetEnvironment, jobId, CancellationToken.None).ConfigureAwait(true);
                ImportProgress = status.Progress;
                StatusText = $"Import en cours : {status.Progress:F0}%";
                if (status.Completed)
                {
                    if (status.Succeeded)
                    {
                        StatusText = "Solution importée avec succès.";
                        ToastBus.Show("Solution importée.", ToastType.Success);
                    }
                    else
                    {
                        // Dump the full importjob.data XML to the log so we can
                        // pinpoint which component failed (connection refs,
                        // missing dependencies, etc.). Truncated copy in
                        // status text for the UI.
                        var dataXml = status.Data ?? "(no data)";
                        _logger.LogWarning(
                            "Import completed with errors. ImportJob data XML:\n{Data}",
                            dataXml.Length > 8000 ? dataXml[..8000] + "…(truncated)" : dataXml);
                        ImportErrorDetail = ExtractFailureSummary(dataXml);
                        StatusText = "Import terminé avec des erreurs — détails ci-dessous.";
                        ToastBus.Show("Import terminé avec erreurs.", ToastType.Warning);
                    }
                    return;
                }
            }
            StatusText = "Délai d'import dépassé (30 min) — vérifier l'état dans Power Platform Admin.";
            ToastBus.Show("Import : timeout.", ToastType.Warning);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Solution import failed");
            StatusText = $"Erreur : {ex.Message}";
            ToastBus.Show($"Import : {ex.Message}", ToastType.Error);
        }
        finally
        {
            IsImporting = false;
        }
    }
}
