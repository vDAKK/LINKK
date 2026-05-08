using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace LINKK.Desktop.ViewModels;

public partial class ShellViewModel : ViewModelBase
{
    private readonly ConnectionViewModel _connection;
    private readonly DiscoveryViewModel _discovery;
    private readonly MappingsViewModel _mappings;
    private readonly MigrationViewModel _migration;

    [ObservableProperty]
    private ViewModelBase? _currentPage;

    [ObservableProperty]
    private NavTab _activeTab = NavTab.Connection;

    public ShellViewModel(
        ConnectionViewModel connection,
        DiscoveryViewModel discovery,
        MappingsViewModel mappings,
        MigrationViewModel migration)
    {
        _connection = connection;
        _discovery = discovery;
        _mappings = mappings;
        _migration = migration;

        _connection.ConnectionsChanged += OnConnectionsChanged;
        _migration.JobScopeChanged += (_, e) => _mappings.SetScope(e.Job, e.SelectedLists);
    }

    public void Initialize() => GoConnection();

    private void OnConnectionsChanged(object? sender, EventArgs e)
    {
        _discovery.UpdateConnections(_connection.Source, _connection.Target);
        _mappings.UpdateConnections(_connection.Source, _connection.Target);
        _migration.UpdateConnections(_connection.Source, _connection.Target);

        GoDiscoveryCommand.NotifyCanExecuteChanged();
        GoMappingsCommand.NotifyCanExecuteChanged();
        GoMigrationCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void GoConnection()
    {
        ActiveTab = NavTab.Connection;
        CurrentPage = _connection;
    }

    [RelayCommand(CanExecute = nameof(CanGoOther))]
    private void GoDiscovery()
    {
        ActiveTab = NavTab.Discovery;
        CurrentPage = _discovery;
        _ = _discovery.RefreshAsync();
    }

    [RelayCommand(CanExecute = nameof(CanGoOther))]
    private void GoMappings()
    {
        ActiveTab = NavTab.Mappings;
        CurrentPage = _mappings;
    }

    [RelayCommand(CanExecute = nameof(CanGoOther))]
    private void GoMigration()
    {
        ActiveTab = NavTab.Migration;
        CurrentPage = _migration;
    }

    private bool CanGoOther() =>
        _connection.Source is not null && _connection.Target is not null;
}

public enum NavTab
{
    Connection,
    Discovery,
    Mappings,
    Migration,
}
