using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace LINKK.Desktop.ViewModels;

/// <summary>
/// Accueil / dashboard landing screen. Surfaces the source→target context,
/// a few headline stats, quick-start cards and recent activity. The quick
/// cards and "manage connections / start migration" actions raise
/// <see cref="NavigateRequested"/> so the shell can route — the dashboard
/// itself never owns navigation state.
/// </summary>
public partial class HomeViewModel : ViewModelBase
{
    /// <summary>Raised when the user activates a quick action; the shell maps
    /// the requested <see cref="NavTab"/> onto its router.</summary>
    public event EventHandler<NavTab>? NavigateRequested;

    [ObservableProperty] private string _tenant = "qiminfo365.sharepoint.com";
    [ObservableProperty] private string _sourceShort = "—";
    [ObservableProperty] private string _targetShort = "—";
    [ObservableProperty] private bool _ready;

    /// <summary>Greeting subtitle that adapts to whether both tenants are wired.</summary>
    public string ReadyMessage => Ready
        ? "Vos connexions source et cible sont établies. Vous pouvez lancer une migration ou auditer le périmètre."
        : "Configurez vos connexions source et cible pour démarrer.";

    public string ReadyLabel => Ready ? "Connexions établies" : "À configurer";

    public ObservableCollection<RecentActivity> RecentActivities { get; } =
    [
        new("RUN-0291", "Structure + contenu", "PFJ-DEMO → PFJ-DEMO-PROD", "2 784 items · 6 listes", "2 juin 2026 · 09:14", "ok", "Réussi"),
        new("RUN-0288", "Items uniquement", "PFJ-DEMO → PFJ-DEMO-PROD", "642 items · 3 listes", "30 mai 2026 · 16:42", "warn", "Avertis."),
        new("RUN-0285", "Structure + contenu", "RH-2025 → RH-2026", "7 203 items · 9 listes", "28 mai 2026 · 11:08", "ok", "Réussi"),
        new("RUN-0280", "Formulaire Power Apps", "DGH_Sandbox → DGH_Sandbox_2", "0 item · 2 listes", "24 mai 2026 · 14:20", "danger", "Échec"),
    ];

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
}

/// <summary>One row in the "Activité récente" card on the dashboard.</summary>
public sealed record RecentActivity(
    string Id, string Kind, string Route, string Volume, string Date, string Tone, string StatusLabel)
{
    public bool IsOk => Tone == "ok";
    public bool IsWarn => Tone == "warn";
    public bool IsDanger => Tone == "danger";
}
