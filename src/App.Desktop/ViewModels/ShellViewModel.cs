using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace LINKK.Desktop.ViewModels;

public partial class ShellViewModel : ViewModelBase
{
    private readonly ConnectionViewModel _connection;
    private readonly DiscoveryViewModel _discovery;
    private readonly MigrationViewModel _migration;

    [ObservableProperty]
    private ViewModelBase? _currentPage;

    [ObservableProperty]
    private NavTab _activeTab = NavTab.Connection;

    public ShellViewModel(
        ConnectionViewModel connection,
        DiscoveryViewModel discovery,
        MigrationViewModel migration)
    {
        _connection = connection;
        _discovery = discovery;
        _migration = migration;

        _connection.ConnectionsChanged += OnConnectionsChanged;
    }

    public void Initialize() => GoConnection();

    private void OnConnectionsChanged(object? sender, EventArgs e)
    {
        _discovery.UpdateConnections(_connection.Source, _connection.Target);
        _migration.UpdateConnections(_connection.Source, _connection.Target);
    }

    [RelayCommand]
    private void GoConnection()
    {
        ActiveTab = NavTab.Connection;
        CurrentPage = _connection;
    }

    [RelayCommand(CanExecute = nameof(CanGoDiscoveryOrMigration))]
    private void GoDiscovery()
    {
        ActiveTab = NavTab.Discovery;
        CurrentPage = _discovery;
        _ = _discovery.RefreshAsync();
    }

    [RelayCommand(CanExecute = nameof(CanGoDiscoveryOrMigration))]
    private void GoMigration()
    {
        ActiveTab = NavTab.Migration;
        CurrentPage = _migration;
    }

    private bool CanGoDiscoveryOrMigration() =>
        _connection.Source is not null && _connection.Target is not null;

    partial void OnActiveTabChanged(NavTab value)
    {
        GoDiscoveryCommand.NotifyCanExecuteChanged();
        GoMigrationCommand.NotifyCanExecuteChanged();
    }
}

public enum NavTab
{
    Connection,
    Discovery,
    Migration,
}
