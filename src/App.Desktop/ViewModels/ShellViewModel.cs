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

    public ShellViewModel(
        ConnectionViewModel connection,
        MigrationViewModel migration,
        JobHistoryViewModel history)
    {
        _connection = connection;
        _migration = migration;
        _history = history;

        _connection.ConnectionsChanged += OnConnectionsChanged;
    }

    public void Initialize() => GoConnection();

    private void OnConnectionsChanged(object? sender, EventArgs e)
    {
        _migration.UpdateConnections(_connection.Source, _connection.Target);
        GoMigrationCommand.NotifyCanExecuteChanged();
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
