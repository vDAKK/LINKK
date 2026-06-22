using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LINKK.Domain;
using LINKK.Infrastructure.Persistence;
using LINKK.Workers.Discovery;
using LINKK.Workers.PowerPlatform;
using LINKK.Workers.Provisioning;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;

namespace LINKK.Desktop.ViewModels;

public partial class ConnectionViewModel : ViewModelBase
{
    // LINKK's own multi-tenant Entra app registration — consented (delegated)
    // for SharePoint + Graph + Dataverse + BAP. Hard-wired here (no UI field):
    // the Connexions tab no longer exposes Client ID since the app reg is fixed.
    // The previous Azure PowerShell first-party id (1950a258-…) lacked SharePoint
    // delegated permissions on customer tenants and returned 401 on REST calls.
    // Kept in sync with DelegatedSharePointTokenProvider.AppClientId /
    // PowerPlatformAuth.DefaultClientId.
    private const string DefaultClientId = "40aa2512-d55d-41ec-87da-c3634d81f19c";

    private readonly IDiscoveryService _discovery;
    private readonly IConnectionStore _store;
    private readonly IPowerPlatformAuth _ppAuth;
    private readonly ILogger<ConnectionViewModel> _logger;

    [ObservableProperty] private string _sourceSiteUrl = "";
    [ObservableProperty] private string _sourceTenantId = "common";
    [ObservableProperty] private string _sourceClientId = DefaultClientId;
    [ObservableProperty] private string _sourceStatus = "Not connected";
    [ObservableProperty] private bool _sourceConnected;
    [ObservableProperty] private bool _sourceConnecting;
    [ObservableProperty] private bool _sourceNeedsConsent;

    [ObservableProperty] private string _targetSiteUrl = "";
    [ObservableProperty] private string _targetTenantId = "common";
    [ObservableProperty] private string _targetClientId = DefaultClientId;
    [ObservableProperty] private string _targetStatus = "Not connected";
    [ObservableProperty] private bool _targetConnected;
    [ObservableProperty] private bool _targetConnecting;
    [ObservableProperty] private bool _targetNeedsConsent;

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
            // Reuse the auth-context tenant id for the new target by
            // default — the new site lives on the same tenant.
            if (string.IsNullOrEmpty(TargetTenantId) || TargetTenantId == "common")
            {
                TargetTenantId = authCtx.TenantId == Guid.Empty ? "common" : authCtx.TenantId.ToString("D");
            }
            ToastBus.Show($"Site créé. Clique « Connecter la cible » pour t'y connecter.", ToastType.Success);
        }
    }

    public ConnectionViewModel(
        IDiscoveryService discovery,
        IConnectionStore store,
        IPowerPlatformAuth ppAuth,
        ILogger<ConnectionViewModel> logger)
    {
        _discovery = discovery;
        _store = store;
        _ppAuth = ppAuth;
        _logger = logger;

        _ = LoadStoredAsync();
    }

    /// <summary>
    /// Push the active app-registration credentials to PowerPlatformAuth so
    /// every Power Platform / Graph / BAP call uses the SAME app reg the
    /// SharePoint connection is using. Resolves the "popup spam + 401 because
    /// the default first-party app lacks SP delegated permissions on this
    /// tenant" problem: with one app reg consented to all required scopes,
    /// users see one popup and every API works.
    /// </summary>
    private void PushCredentialsToPowerPlatformAuth()
    {
        // Prefer Source over Target; both should be on the same tenant in
        // practice and the credentials are interchangeable. We use the
        // first one with a non-empty AppClientId.
        Guid clientId = Guid.Empty, tenantId = Guid.Empty;
        if (Source is { } s && s.AppClientId != Guid.Empty)
        {
            clientId = s.AppClientId;
            tenantId = s.TenantId;
        }
        else if (Target is { } t && t.AppClientId != Guid.Empty)
        {
            clientId = t.AppClientId;
            tenantId = t.TenantId;
        }
        else
        {
            // No connected TenantConnection yet — try the persisted form
            // values (the user may have configured them but not clicked
            // Connect yet).
            if (Guid.TryParse(SourceClientId, out var cid)) clientId = cid;
            if (Guid.TryParse(SourceTenantId, out var tid)) tenantId = tid;
        }
        if (clientId != Guid.Empty || tenantId != Guid.Empty)
        {
            _ppAuth.Configure(clientId, tenantId);
        }
    }

    /// <summary>Legacy clientId we used before unifying on Azure PowerShell —
    /// stored connections from older sessions still carry it. Treat as
    /// "use default" so the new clientId kicks in transparently on next launch.</summary>
    private static readonly Guid LegacyPnPMgmtShellId = Guid.Parse("31359c7f-bd7e-475c-86db-fdb8c937548e");

    private async Task LoadStoredAsync()
    {
        try
        {
            var stored = await _store.LoadAsync(CancellationToken.None).ConfigureAwait(true);
            if (stored?.Source is { } s)
            {
                SourceSiteUrl = s.SiteUrl.ToString();
                SourceTenantId = s.TenantId == Guid.Empty ? "common" : s.TenantId.ToString("D");
                SourceClientId = (s.AppClientId == Guid.Empty || s.AppClientId == LegacyPnPMgmtShellId)
                    ? SourceClientId
                    : s.AppClientId.ToString("D");
            }
            if (stored?.Target is { } t)
            {
                TargetSiteUrl = t.SiteUrl.ToString();
                TargetTenantId = t.TenantId == Guid.Empty ? "common" : t.TenantId.ToString("D");
                TargetClientId = (t.AppClientId == Guid.Empty || t.AppClientId == LegacyPnPMgmtShellId)
                    ? TargetClientId
                    : t.AppClientId.ToString("D");
            }
            // Unified-auth mode: the user app reg has BAP + PowerApps +
            // SP + Graph delegated permissions. Push to PowerPlatformAuth
            // so every API call flows through the SAME app reg → one
            // popup, one admin consent, one cache.
            PushCredentialsToPowerPlatformAuth();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load stored connections");
        }
    }

    [RelayCommand]
    private async Task ConnectSourceAsync()
    {
        SourceConnecting = true;
        SourceStatus = "Connecting…";
        SourceNeedsConsent = false;
        try
        {
            var conn = BuildConnection(SourceSiteUrl, SourceTenantId, SourceClientId);
            var title = await _discovery.ProbeConnectionAsync(conn, CancellationToken.None).ConfigureAwait(true);
            Source = conn;
            SourceConnected = true;
            SourceStatus = $"Connected to '{title}'";
            await PersistAsync().ConfigureAwait(true);
            PushCredentialsToPowerPlatformAuth();
            ConnectionsChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Source connection failed");
            SourceConnected = false;
            (SourceStatus, SourceNeedsConsent) = InterpretError(ex, SourceSiteUrl);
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
        TargetNeedsConsent = false;
        try
        {
            var conn = BuildConnection(TargetSiteUrl, TargetTenantId, TargetClientId);
            var title = await _discovery.ProbeConnectionAsync(conn, CancellationToken.None).ConfigureAwait(true);
            Target = conn;
            TargetConnected = true;
            PushCredentialsToPowerPlatformAuth();
            TargetStatus = $"Connected to '{title}'";
            await PersistAsync().ConfigureAwait(true);
            ConnectionsChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Target connection failed");
            TargetConnected = false;
            (TargetStatus, TargetNeedsConsent) = InterpretError(ex, TargetSiteUrl);
        }
        finally
        {
            TargetConnecting = false;
        }
    }

    /// <summary>
    /// Opens the Microsoft admin-consent URL for the configured ClientId in the user's
    /// default browser. The admin signs in with their tenant Global Admin / SP Admin
    /// account and clicks Accept; the app is then registered for the whole tenant.
    /// </summary>
    [RelayCommand]
    private void RegisterSourceApp() => OpenAdminConsent(SourceSiteUrl, SourceClientId, forSource: true);

    [RelayCommand]
    private void RegisterTargetApp() => OpenAdminConsent(TargetSiteUrl, TargetClientId, forSource: false);

    private void OpenAdminConsent(string siteUrl, string clientId, bool forSource)
    {
        var tenant = InferTenantDomain(siteUrl) ?? "common";
        var cid = string.IsNullOrWhiteSpace(clientId) ? DefaultClientId : clientId.Trim();
        var url = $"https://login.microsoftonline.com/{Uri.EscapeDataString(tenant)}/adminconsent?client_id={Uri.EscapeDataString(cid)}&redirect_uri=http://localhost";
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            _logger.LogInformation("Opened admin-consent URL for tenant {Tenant} client {Client}", tenant, cid);

            const string hint =
                "Le navigateur s'ouvre. Connectez-vous avec un compte administrateur et cliquez sur Accepter. "
                + "Le navigateur affichera ensuite une page « localhost can't connect » — ce comportement est normal et le consentement est validé. "
                + "Revenez ensuite ici puis cliquez sur Connecter.";
            if (forSource)
            {
                SourceStatus = hint;
                SourceNeedsConsent = false;
            }
            else
            {
                TargetStatus = hint;
                TargetNeedsConsent = false;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to open admin-consent URL");
        }
    }

    private static string? InferTenantDomain(string siteUrl)
    {
        if (!Uri.TryCreate(siteUrl, UriKind.Absolute, out var uri))
        {
            return null;
        }
        var host = uri.Host;
        const string suffix = ".sharepoint.com";
        if (!host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        var tenant = host[..^suffix.Length];
        return $"{tenant}.onmicrosoft.com";
    }

    private static (string Status, bool NeedsConsent) InterpretError(Exception ex, string siteUrl)
    {
        var msg = ex.Message ?? "";
        if (msg.Contains("AADSTS700016", StringComparison.OrdinalIgnoreCase))
        {
            var tenant = InferTenantDomain(siteUrl) ?? "ce tenant";
            return (
                $"L'app PnP Management Shell n'est pas enregistrée dans {tenant}. "
                + "Cliquez sur « Enregistrer l'application dans le tenant » (Options avancées) — un administrateur du tenant doit accepter une seule fois. "
                + "Alternative PowerShell : Register-PnPManagementShellAccess.",
                NeedsConsent: true);
        }
        if (msg.Contains("AADSTS65001", StringComparison.OrdinalIgnoreCase))
        {
            return (
                "Consentement requis : ton compte n'a pas (encore) consenti l'app sur ce tenant. "
                + "Un administrateur doit cliquer sur « Enregistrer l'application dans le tenant ».",
                NeedsConsent: true);
        }
        if (msg.Contains("AADSTS50105", StringComparison.OrdinalIgnoreCase))
        {
            return ("Compte non assigné : ton utilisateur n'est pas autorisé à utiliser cette application sur le tenant.", NeedsConsent: false);
        }
        return ($"Failed: {msg}", NeedsConsent: false);
    }

    private async Task PersistAsync()
    {
        await _store.SaveAsync(new StoredConnections { Source = Source, Target = Target }, CancellationToken.None).ConfigureAwait(true);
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
