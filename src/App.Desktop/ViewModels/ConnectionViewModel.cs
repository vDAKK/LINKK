using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LINKK.Domain;
using LINKK.Workers.Discovery;
using Microsoft.Extensions.Logging;

namespace LINKK.Desktop.ViewModels;

public partial class ConnectionViewModel : ViewModelBase
{
    private readonly IDiscoveryService _discovery;
    private readonly ILogger<ConnectionViewModel> _logger;

    [ObservableProperty] private string _sourceSiteUrl = "";
    [ObservableProperty] private string _sourceTenantId = "common";
    [ObservableProperty] private string _sourceClientId = "31359c7f-bd7e-475c-86db-fdb8c937548e";
    [ObservableProperty] private string _sourceStatus = "Not connected";
    [ObservableProperty] private bool _sourceConnected;
    [ObservableProperty] private bool _sourceConnecting;

    [ObservableProperty] private string _targetSiteUrl = "";
    [ObservableProperty] private string _targetTenantId = "common";
    [ObservableProperty] private string _targetClientId = "31359c7f-bd7e-475c-86db-fdb8c937548e";
    [ObservableProperty] private string _targetStatus = "Not connected";
    [ObservableProperty] private bool _targetConnected;
    [ObservableProperty] private bool _targetConnecting;

    public TenantConnection? Source { get; private set; }
    public TenantConnection? Target { get; private set; }

    public event EventHandler? ConnectionsChanged;

    public ConnectionViewModel(IDiscoveryService discovery, ILogger<ConnectionViewModel> logger)
    {
        _discovery = discovery;
        _logger = logger;
    }

    [RelayCommand]
    private async Task ConnectSourceAsync()
    {
        SourceConnecting = true;
        SourceStatus = "Connecting…";
        try
        {
            var conn = BuildConnection(SourceSiteUrl, SourceTenantId, SourceClientId);
            var title = await _discovery.ProbeConnectionAsync(conn, CancellationToken.None).ConfigureAwait(true);
            Source = conn;
            SourceConnected = true;
            SourceStatus = $"Connected to '{title}'";
            ConnectionsChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Source connection failed");
            SourceConnected = false;
            SourceStatus = $"Failed: {ex.Message}";
        }
        finally
        {
            SourceConnecting = false;
        }
    }

    [RelayCommand]
    private async Task ConnectTargetAsync()
    {
        TargetConnecting = true;
        TargetStatus = "Connecting…";
        try
        {
            var conn = BuildConnection(TargetSiteUrl, TargetTenantId, TargetClientId);
            var title = await _discovery.ProbeConnectionAsync(conn, CancellationToken.None).ConfigureAwait(true);
            Target = conn;
            TargetConnected = true;
            TargetStatus = $"Connected to '{title}'";
            ConnectionsChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Target connection failed");
            TargetConnected = false;
            TargetStatus = $"Failed: {ex.Message}";
        }
        finally
        {
            TargetConnecting = false;
        }
    }

    private static TenantConnection BuildConnection(string siteUrl, string tenantId, string clientId)
    {
        if (string.IsNullOrWhiteSpace(siteUrl))
        {
            throw new ArgumentException("Site URL is required.");
        }

        var uri = new Uri(siteUrl, UriKind.Absolute);
        var domain = uri.Host;
        var tenantGuid = Guid.TryParse(tenantId, out var g) ? g : Guid.Empty;
        var clientGuid = Guid.TryParse(clientId, out var c) ? c : Guid.Empty;

        return new TenantConnection
        {
            TenantId = tenantGuid,
            TenantDomain = domain,
            SiteUrl = uri,
            AppClientId = clientGuid,
        };
    }
}
