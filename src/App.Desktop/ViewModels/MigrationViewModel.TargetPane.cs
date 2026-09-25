using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LINKK.Workers.Discovery;

namespace LINKK.Desktop.ViewModels;

/// <summary>
/// The destination half of the source ↔ target explorer.
///
/// The app already enumerated the target site — but only to flag name clashes
/// on source rows. That same data, shown as a pane, answers the question the
/// old wizard never did: "what does the destination look like, and what is my
/// selection about to do to it?".
///
/// The pane is a PREVIEW, not a mirror: it merges the lists that exist on the
/// target today with ghost rows for the lists the current selection would
/// create. That is a step past ShareGate, which shows the destination as-is and
/// leaves the user to imagine the result.
/// </summary>
public partial class MigrationViewModel
{
    /// <summary>Raw target enumeration, kept so the pane can be rebuilt on every
    /// selection change without re-querying SharePoint.</summary>
    private readonly List<DiscoveredItem> _targetItems = [];

    public ObservableCollection<TargetPaneRow> TargetLists { get; } = [];

    [ObservableProperty] private string _targetPaneSummary = "";

    /// <summary>
    /// Short name of the destination site, for the pane header. Derived here
    /// rather than reusing the shell's label so the pane keeps working whatever
    /// hosts this view.
    /// </summary>
    [ObservableProperty] private string _targetSiteLabel = "Cible non connectée";

    /// <summary>True once the target site has been enumerated at least once.</summary>
    public bool HasTargetLists => TargetLists.Count > 0;

    /// <summary>
    /// Recomputes the destination pane from the current selection. Cheap and
    /// idempotent — called on every checkbox toggle and rename.
    /// </summary>
    private void RebuildTargetPane()
    {
        TargetSiteLabel = _target is null
            ? "Cible non connectée"
            : LastSegmentOf(_target.SiteUrl);

        // What each selected row would land as on the target, after the
        // optional per-row rename. This is the same resolution the run uses,
        // so the preview cannot disagree with the outcome.
        var incoming = SelectedItems
            .Select(s => s.EffectiveTargetTitleOverride ?? s.Title)
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var rows = new List<TargetPaneRow>();

        foreach (var t in _targetItems)
        {
            rows.Add(new TargetPaneRow(
                Title: t.Title,
                Kind: t.Kind == DiscoveredItemKind.Library ? "Library" : "List",
                ItemCount: t.ItemCount,
                IsIncoming: incoming.Contains(t.Title),
                IsNew: false));
        }

        // Ghost rows: selected sources with no counterpart on the target.
        foreach (var title in incoming.Where(t => !_targetItems.Any(
                     x => string.Equals(x.Title, t, StringComparison.OrdinalIgnoreCase))))
        {
            var source = SelectedItems.FirstOrDefault(
                s => string.Equals(s.EffectiveTargetTitleOverride ?? s.Title, title, StringComparison.OrdinalIgnoreCase));

            rows.Add(new TargetPaneRow(
                Title: title,
                Kind: source?.Kind ?? "List",
                ItemCount: null,
                IsIncoming: true,
                IsNew: true));
        }

        TargetLists.Clear();
        foreach (var row in rows.OrderBy(r => r.Title, StringComparer.OrdinalIgnoreCase))
        {
            TargetLists.Add(row);
        }

        var created = rows.Count(r => r.IsNew);
        var merged = rows.Count(r => r.IsIncoming && !r.IsNew);
        TargetPaneSummary = (created, merged) switch
        {
            (0, 0) when rows.Count == 0 => "Cible non chargée",
            (0, 0) => $"{rows.Count} liste(s) sur la cible",
            (0, _) => $"{merged} liste(s) existante(s) recevront du contenu",
            (_, 0) => $"{created} liste(s) seront créées",
            _ => $"{created} créée(s), {merged} existante(s) alimentée(s)",
        };

        OnPropertyChanged(nameof(HasTargetLists));
    }


    // ── Copy options panel + permanent action bar ───────────────────────────
    //
    // The wizard is gone. Selection is the screen; everything that used to be
    // step 1 (type), step 3 (items), step 3.5 (forms) and step 4 (options) is
    // now one panel the user opens when they want it. The action bar below the
    // panes is always present, so the primary verb is never more than a glance
    // away and never silently disabled.

    [ObservableProperty] private bool _isOptionsPanelOpen;

    [RelayCommand]
    private void ToggleOptionsPanel() => IsOptionsPanelOpen = !IsOptionsPanelOpen;

    [RelayCommand]
    private void CloseOptionsPanel() => IsOptionsPanelOpen = false;

    /// <summary>
    /// What the primary button will do, spelled out. A button that says
    /// "Copier 3 objets" is a promise; one that says "Lancer la migration"
    /// is an invitation to guess.
    /// </summary>
    public string CopyButtonLabel => SelectedCount switch
    {
        0 => "Copier",
        1 => "Copier 1 objet",
        _ => $"Copier {SelectedCount} objets",
    };

    /// <summary>
    /// Why the copy cannot start, or empty when it can. Shown next to the
    /// button: a disabled control that does not say why is a dead end.
    /// </summary>
    public string CopyBlockedReason
    {
        get
        {
            if (_source is null) return "Connectez un site source dans Connexions.";
            if (_target is null) return "Connectez un site cible dans Connexions.";
            if (SelectedCount == 0) return "Cochez au moins une liste à gauche.";
            return "";
        }
    }

    public bool IsCopyBlocked => CopyBlockedReason.Length > 0;

    /// <summary>Recomputes the action-bar labels. Called from the same place
    /// the selection counters are refreshed.</summary>
    private void RefreshActionBar()
    {
        OnPropertyChanged(nameof(CopyButtonLabel));
        OnPropertyChanged(nameof(CopyBlockedReason));
        OnPropertyChanged(nameof(IsCopyBlocked));
    }

    /// <summary>Last meaningful URL segment - what users call the site.</summary>
    private static string LastSegmentOf(Uri url)
    {
        var segments = url.Segments
            .Select(x => x.Trim('/'))
            .Where(x => x.Length > 0 && !string.Equals(x, "sites", StringComparison.OrdinalIgnoreCase))
            .ToList();
        return segments.Count > 0 ? segments[^1] : url.Host;
    }
}

/// <summary>
/// One row of the destination pane. A plain record: the pane is rebuilt
/// wholesale on each selection change, so nothing here needs to be observable.
/// </summary>
public sealed record TargetPaneRow(
    string Title,
    string Kind,
    int? ItemCount,
    bool IsIncoming,
    bool IsNew)
{
    /// <summary>Existing list the selection will write into — the case worth a
    /// warning, because content lands next to content already there.</summary>
    public bool IsExistingAndTargeted => IsIncoming && !IsNew;

    /// <summary>Untouched by this run.</summary>
    public bool IsUntouched => !IsIncoming;

    public string ItemCountText => ItemCount?.ToString() ?? "";

    public string StatusText => (IsNew, IsIncoming) switch
    {
        (true, _) => "sera créée",
        (false, true) => "recevra du contenu",
        _ => "",
    };
}
