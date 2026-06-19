using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LINKK.Domain;
using LINKK.Infrastructure.Broker;
using LINKK.Infrastructure.Persistence;
using LINKK.Workers.Discovery;
using LINKK.Workers.PowerPlatform;
using LINKK.Workers.Provisioning;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;

namespace LINKK.Desktop.ViewModels;

public partial class ConnectionViewModel : ViewModelBase
{
    private readonly IDiscoveryService _discovery;
    private readonly IConnectionStore _store;
    private readonly IPowerPlatformAuth _ppAuth;
    private readonly ILogger<ConnectionViewModel> _logger;
    private readonly TenantAuthorizationService _authz;
    private readonly ISecretStore _secrets;

    [ObservableProperty] private string _sourceSiteUrl = "";
    [ObservableProperty] private string _sourceStatus = "Not connected";
    [ObservableProperty] private bool _sourceConnected;
    [ObservableProperty] private bool _sourceConnecting;
    [ObservableProperty] private bool _sourceAuthorized;

    [ObservableProperty] private string _targetSiteUrl = "";
    [ObservableProperty] private string _targetStatus = "Not connected";
    [ObservableProperty] private bool _targetConnected;
    [ObservableProperty] private bool _targetConnecting;
    [ObservableProperty] private bool _targetAuthorized;

    [ObservableProperty] private string _apiKey = "";
    [ObservableProperty] private bool _apiKeySaved;

    public TenantConnection? Source { get; private set; }
    public TenantConnection? Target { get; private set; }

    /// <summary>True only when both Source and Target are connected. Drives the
    /// "Continuer vers Migration" hero CTA on the Connexions page.</summary>
    public bool BothConnected => SourceConnected && TargetConnected;

    public event EventHandler? ConnectionsChanged;

    /// <summary>Raised when the user clicks the hero "Continuer vers Migration"
    /// CTA on the Connexions page. ShellViewModel listens and switches tabs.</summary>
    public event EventHandler? ContinueToMigrationRequested;

    partial void OnSourceConnectedChanged(bool value) => OnPropertyChanged(nameof(BothConnected));
    partial void OnTargetConnectedChanged(bool value) => OnPropertyChanged(nameof(BothConnected));

    [RelayCommand]
    private void ContinueToMigration() =>
        ContinueToMigrationRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private async Task SaveApiKeyAsync()
    {
        if (string.IsNullOrWhiteSpace(ApiKey)) { ToastBus.Show("Clé API vide.", ToastType.Warning); return; }
        await _secrets.SaveAsync("brokerApiKey", ApiKey.Trim(), CancellationToken.None);
        ApiKeySaved = true;
        ToastBus.Show("Clé API enregistrée.", ToastType.Success);
    }

    private async Task LoadApiKeyStateAsync()
        => ApiKeySaved = await _secrets.LoadAsync("brokerApiKey", CancellationToken.None) is not null;

    [RelayCommand]
    private async Task AuthorizeSourceAsync()
    {
        if (string.IsNullOrWhiteSpace(SourceSiteUrl)) { ToastBus.Show("URL source requise.", ToastType.Warning); return; }
        var host = new Uri(SourceSiteUrl).GetLeftPart(UriPartial.Authority);
        if (!await _authz.StartConsentAsync("source", host, CancellationToken.None))
            ToastBus.Show("Configure d'abord la clé API.", ToastType.Warning);
        else
            SourceStatus = "Consentement ouvert dans le navigateur. Après acceptation, clique « Rafraîchir le statut ».";
    }

    [RelayCommand]
    private async Task RefreshSourceStatusAsync()
    {
        var tenant = await _authz.ResolveAuthorizedTenantAsync("source", CancellationToken.None);
        SourceAuthorized = tenant is not null;
        SourceStatus = tenant is not null ? $"Tenant autorisé ({tenant})." : "Pas encore autorisé.";
    }

    [RelayCommand]
    private async Task AuthorizeTargetAsync()
    {
        if (string.IsNullOrWhiteSpace(TargetSiteUrl)) { ToastBus.Show("URL cible requise.", ToastType.Warning); return; }
        var host = new Uri(TargetSiteUrl).GetLeftPart(UriPartial.Authority);
        if (!await _authz.StartConsentAsync("target", host, CancellationToken.None))
            ToastBus.Show("Configure d'abord la clé API.", ToastType.Warning);
        else
            TargetStatus = "Consentement ouvert dans le navigateur. Après acceptation, clique « Rafraîchir le statut ».";
    }

    [RelayCommand]
    private async Task RefreshTargetStatusAsync()
    {
        var tenant = await _authz.ResolveAuthorizedTenantAsync("target", CancellationToken.None);
        TargetAuthorized = tenant is not null;
        TargetStatus = tenant is not null ? $"Tenant autorisé ({tenant})." : "Pas encore autorisé.";
    }

    /// <summary>
    /// Open the "Créer un nouveau site SP" dialog. Requires that at least
    /// one connection (source OR target) is already established — we
    /// piggyback its MSAL auth provider to call SPSiteManager/Create
    /// without a second sign-in. Preference is given to Target (the
    /// typical workflow: connect to target tenant, then provision a new
    /// site there); falls back to Source. On success, the dialog stamps
    /// the new URL into <see cref="TargetSiteUrl"/>.
    /// </summary>
    [RelayCommand]
    private async Task CreateTargetSiteAsync()
    {
        var authCtx = Target ?? Source;
        if (authCtx is null)
        {
            ToastBus.Show("Connecte d'abord au tenant (source ou cible) pour créer un site.", ToastType.Warning);
            return;
        }
        var provisioner = LINKK.Desktop.AppHost.Services.GetService<ISiteProvisioner>();
        var loggerFactory = LINKK.Desktop.AppHost.Services.GetService<ILoggerFactory>();
        if (provisioner is null || loggerFactory is null)
        {
            ToastBus.Show("Service de provisioning non disponible.", ToastType.Error);
            return;
        }
        var vmLogger = loggerFactory.CreateLogger<SiteCreationViewModel>();
        var vm = new SiteCreationViewModel(provisioner, vmLogger, authCtx);
        var dlg = new Views.SiteCreationDialog { DataContext = vm };
        var owner = (global::Avalonia.Application.Current?.ApplicationLifetime
                        as global::Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)
                        ?.MainWindow;
        if (owner is not null) await dlg.ShowDialog(owner);
        else dlg.Show();

        if (vm.CreatedSiteUrl is { } newUrl)
        {
            TargetSiteUrl = newUrl.ToString();
            ToastBus.Show($"Site créé. Clique « Connecter la cible » pour t'y connecter.", ToastType.Success);
        }
    }

    public ConnectionViewModel(
        IDiscoveryService discovery,
        IConnectionStore store,
        IPowerPlatformAuth ppAuth,
        ILogger<ConnectionViewModel> logger,
        TenantAuthorizationService authz,
        ISecretStore secrets)
    {
        _discovery = discovery;
        _store = store;
        _ppAuth = ppAuth;
        _logger = logger;
        _authz = authz;
        _secrets = secrets;

        _ = LoadStoredAsync();
        _ = LoadApiKeyStateAsync();
    }

    private async Task LoadStoredAsync()
    {
        try
        {
            var stored = await _store.LoadAsync(CancellationToken.None).ConfigureAwait(true);
            if (stored?.Source is { } s)
            {
                SourceSiteUrl = s.SiteUrl.ToString();
            }
            if (stored?.Target is { } t)
            {
                TargetSiteUrl = t.SiteUrl.ToString();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load stored connections");
        }
    }

    [RelayCommand]
    private async Task ConnectSourceAsync()
    {
        SourceConnecting = true; SourceStatus = "Connecting…";
        try
        {
            var tenant = await _authz.ResolveAuthorizedTenantAsync("source", CancellationToken.None);
            if (tenant is null) { SourceStatus = "Autorise d'abord ce tenant (bouton Autoriser)."; return; }
            var conn = BuildConnection(SourceSiteUrl, tenant.Value, "source");
            var title = await _discovery.ProbeConnectionAsync(conn, CancellationToken.None).ConfigureAwait(true);
            Source = conn; SourceConnected = true; SourceAuthorized = true;
            SourceStatus = $"Connected to '{title}'";
            await PersistAsync().ConfigureAwait(true);
            ConnectionsChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex) { _logger.LogError(ex, "Source connection failed"); SourceConnected = false; SourceStatus = $"Failed: {ex.Message}"; }
        finally { SourceConnecting = false; }
    }

    [RelayCommand]
    private async Task ConnectTargetAsync()
    {
        TargetConnecting = true; TargetStatus = "Connecting…";
        try
        {
            var tenant = await _authz.ResolveAuthorizedTenantAsync("target", CancellationToken.None);
            if (tenant is null) { TargetStatus = "Autorise d'abord ce tenant (bouton Autoriser)."; return; }
            var conn = BuildConnection(TargetSiteUrl, tenant.Value, "target");
            var title = await _discovery.ProbeConnectionAsync(conn, CancellationToken.None).ConfigureAwait(true);
            Target = conn; TargetConnected = true; TargetAuthorized = true;
            TargetStatus = $"Connected to '{title}'";
            await PersistAsync().ConfigureAwait(true);
            ConnectionsChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex) { _logger.LogError(ex, "Target connection failed"); TargetConnected = false; TargetStatus = $"Failed: {ex.Message}"; }
        finally { TargetConnecting = false; }
    }

    private async Task PersistAsync()
    {
        await _store.SaveAsync(new StoredConnections { Source = Source, Target = Target }, CancellationToken.None).ConfigureAwait(true);
    }

    private static TenantConnection BuildConnection(string siteUrl, Guid tenantId, string role)
    {
        if (string.IsNullOrWhiteSpace(siteUrl)) throw new ArgumentException("Site URL is required.");
        var uri = new Uri(siteUrl, UriKind.Absolute);
        return new TenantConnection
        {
            TenantId = tenantId,
            TenantDomain = uri.Host,
            SiteUrl = uri,
            AppClientId = Guid.Empty, // obsolete in broker mode
            Role = role,
        };
    }
}
