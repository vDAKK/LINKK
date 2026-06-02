using System.Collections.ObjectModel;

namespace LINKK.Desktop.ViewModels;

/// <summary>
/// Audit module — "Bientôt" placeholder. Shows a designed preview of the
/// future migrability dashboard behind a soft veil so users can see how the
/// feature will land in the "Pilotage" group. No live data yet.
/// </summary>
public sealed class AuditViewModel : ViewModelBase
{
    public ObservableCollection<AuditFinding> Findings { get; } =
    [
        new("Bloquant", true, "Colonne « Géolocalisation » non supportée"),
        new("Attention", false, "Permissions uniques sur 240 items"),
        new("Attention", false, "2 formulaires Power Apps custom détectés"),
        new("Attention", false, "Liste « Journal d'audit » > 4 000 items"),
    ];
}

public sealed record AuditFinding(string Severity, bool IsBlocking, string Text);
