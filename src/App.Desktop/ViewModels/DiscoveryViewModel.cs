using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LINKK.Domain;
using LINKK.Workers.Discovery;
using Microsoft.Extensions.Logging;

namespace LINKK.Desktop.ViewModels;

public partial class DiscoveryViewModel : ViewModelBase
{
    private readonly IDiscoveryService _discovery;
    private readonly ILogger<DiscoveryViewModel> _logger;

    private TenantConnection? _source;
    private TenantConnection? _target;

    [ObservableProperty] private string _status = "Connect a source site to discover lists.";
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private DiscoveredItem? _selectedItem;

    public ObservableCollection<DiscoveredItem> Items { get; } = [];

    public DiscoveryViewModel(IDiscoveryService discovery, ILogger<DiscoveryViewModel> logger)
    {
        _discovery = discovery;
        _logger = logger;
    }

    public void UpdateConnections(TenantConnection? source, TenantConnection? target)
    {
        _source = source;
        _target = target;
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        if (_source is null)
        {
            Status = "No source connection.";
            return;
        }

        IsLoading = true;
        Status = "Loading lists from source…";
        try
        {
            var items = await _discovery.EnumerateListsAsync(_source, CancellationToken.None).ConfigureAwait(true);
            Items.Clear();
            foreach (var item in items)
            {
                Items.Add(item);
            }
            Status = $"{Items.Count} lists / libraries found.";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Discovery failed");
            Status = $"Failed: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }
}
