using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace LINKK.Desktop.ViewModels;

public partial class ShellViewModel : ViewModelBase
{
    private readonly ConnectionViewModel _connection;
    private readonly DiscoveryViewModel _discovery;
    private readonly AssessmentViewModel _assessment;
    private readonly MappingsViewModel _mappings;
    private readonly MigrationViewModel _migration;
    private readonly JobHistoryViewModel _history;

    [ObservableProperty]
    private ViewModelBase? _currentPage;

    [ObservableProperty]
    private NavTab _activeTab = NavTab.Connection;

    public ShellViewModel(
        ConnectionViewModel connection,
        DiscoveryViewModel discovery,
        AssessmentViewModel assessment,
        MappingsViewModel mappings,
        MigrationViewModel migration,
        JobHistoryViewModel history)
    {
        _connection = connection;
        _discovery = discovery;
        _assessment = assessment;
        _mappings = mappings;
        _migration = migration;
        _history = history;

        _connection.ConnectionsChanged += OnConnectionsChanged;
        _migration.JobScopeChanged += (_, e) =>
        {
            _mappings.SetScope(e.Job, e.SelectedLists);
            _assessment.SetScope(e.SelectedLists);
        };
    }

    public void Initialize() => GoConnection();

    private void OnConnectionsChanged(object? sender, EventArgs e)
    {
        _discovery.UpdateConnections(_connection.Source, _connection.Target);
        _assessment.UpdateConnections(_connection.Source, _connection.Target);
        _mappings.UpdateConnections(_connection.Source, _connection.Target);
        _migration.UpdateConnections(_connection.Source, _connection.Target);

        GoDiscoveryCommand.NotifyCanExecuteChanged();
        GoAssessmentCommand.NotifyCanExecuteChanged();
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
    private void GoAssessment()
    {
        ActiveTab = NavTab.Assessment;
        CurrentPage = _assessment;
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

    [RelayCommand]
    private void GoHistory()
    {
        ActiveTab = NavTab.History;
        CurrentPage = _history;
        _ = _history.RefreshAsync();
    }

    private bool CanGoOther() =>
        _connection.Source is not null && _connection.Target is not null;
}

public enum NavTab
{
    Connection,
    Discovery,
    Assessment,
    Mappings,
    Migration,
    History,
}
