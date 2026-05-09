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

    public ShellViewModel(
        ConnectionViewModel connection,
        MigrationViewModel migration,
        JobHistoryViewModel history)
    {
        _connection = connection;
        _migration = migration;
        _history = history;

        _connection.ConnectionsChanged += OnConnectionsChanged;
        _connection.ContinueToMigrationRequested += (_, _) => GoMigrationCommand.Execute(null);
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
        ConnectionTag = (src, tgt) switch
        {
            (null, null) => "",
            ({ } s, null) => $"{s.SiteUrl.Host} → —",
            (null, { } t) => $"— → {t.SiteUrl.Host}",
            ({ } s, { } t) => $"{s.SiteUrl.Host} → {t.SiteUrl.Host}",
        };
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

    private bool CanGoMigration() =>
        _connection.Source is not null && _connection.Target is not null;
}

public enum NavTab
{
    Connection,
    Migration,
    History,
}
