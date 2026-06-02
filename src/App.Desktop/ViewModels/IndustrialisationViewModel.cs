using System.Collections.ObjectModel;

namespace LINKK.Desktop.ViewModels;

/// <summary>
/// Industrialisation (migration en lot) module — "Bientôt" placeholder.
/// Previews a queued batch run so users see how repeatable, templated
/// migrations will slot into "Pilotage". No live data yet.
/// </summary>
public sealed class IndustrialisationViewModel : ViewModelBase
{
    public ObservableCollection<BatchRow> Batch { get; } =
    [
        new("Site DRH", "ok", 1.0, "100%"),
        new("Site Compta", "ok", 1.0, "100%"),
        new("Site Projets", "warn", 0.62, "62%"),
        new("Site Archives", "idle", 0.0, "En attente"),
    ];
}

public sealed record BatchRow(string Name, string Tone, double Progress, string Label)
{
    public bool IsOk => Tone == "ok";
    public bool IsWarn => Tone == "warn";
    public bool IsIdle => Tone == "idle";
}
