using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LINKK.Domain;
using LINKK.Workers.Provisioning;
using Microsoft.Extensions.Logging;

namespace LINKK.Desktop.ViewModels;

/// <summary>
/// VM behind the "Créer un nouveau site" modal opened from ConnectionView.
/// Collects URL + title + template, calls <see cref="ISiteProvisioner"/>,
/// and on success exposes <see cref="CreatedSiteUrl"/> for the caller to
/// auto-populate the target connection.
/// </summary>
public partial class SiteCreationViewModel : ObservableObject
{
    private readonly ISiteProvisioner _provisioner;
    private readonly ILogger<SiteCreationViewModel> _logger;
    private readonly TenantConnection _authContext;

    /// <summary>Host of the target tenant (e.g. "contoso.sharepoint.com"),
    /// used to build the full URL preview.</summary>
    public string TenantHost { get; }

    [ObservableProperty] private string _siteSlug = "";
    [ObservableProperty] private string _displayName = "";
    [ObservableProperty] private SiteTemplate _selectedTemplate = SiteTemplate.Communication;
    [ObservableProperty] private string _ownerLogin = "";
    [ObservableProperty] private bool _isCreating;
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private string? _errorText;

    /// <summary>Set on successful creation — caller reads it to know which
    /// URL to wire as the target connection. Null until the create completes.</summary>
    public Uri? CreatedSiteUrl { get; private set; }

    /// <summary>Invoked with <c>true</c> on Accept (after successful create),
    /// <c>false</c> on Cancel. Owning Window subscribes to Close itself.</summary>
    public Action<bool>? RequestClose { get; set; }

    /// <summary>Computed preview of the full URL — surface in the dialog so
    /// the user can sanity-check what's about to be created.</summary>
    public string PreviewUrl => string.IsNullOrWhiteSpace(SiteSlug)
        ? $"https://{TenantHost}/sites/…"
        : $"https://{TenantHost}/sites/{SiteSlug.Trim().Replace(' ', '-')}";

    partial void OnSiteSlugChanged(string value) => OnPropertyChanged(nameof(PreviewUrl));

    /// <summary>Convenience radio bindings for the two-template enum.</summary>
    public bool IsCommunication
    {
        get => SelectedTemplate == SiteTemplate.Communication;
        set { if (value) SelectedTemplate = SiteTemplate.Communication; }
    }
    public bool IsTeamWithoutGroup
    {
        get => SelectedTemplate == SiteTemplate.TeamWithoutGroup;
        set { if (value) SelectedTemplate = SiteTemplate.TeamWithoutGroup; }
    }
    partial void OnSelectedTemplateChanged(SiteTemplate value)
    {
        OnPropertyChanged(nameof(IsCommunication));
        OnPropertyChanged(nameof(IsTeamWithoutGroup));
    }

    public SiteCreationViewModel(
        ISiteProvisioner provisioner,
        ILogger<SiteCreationViewModel> logger,
        TenantConnection authContext)
    {
        _provisioner = provisioner;
        _logger = logger;
        _authContext = authContext;
        TenantHost = authContext.SiteUrl.Host;
    }

    [RelayCommand]
    private async Task CreateAsync()
    {
        ErrorText = null;
        if (string.IsNullOrWhiteSpace(SiteSlug))
        {
            ErrorText = "Slug d'URL requis (ex. MonNouveauSite).";
            return;
        }
        if (string.IsNullOrWhiteSpace(DisplayName))
        {
            ErrorText = "Titre du site requis.";
            return;
        }

        IsCreating = true;
        StatusText = "Création en cours…";
        try
        {
            var url = new Uri(PreviewUrl);
            var req = new SiteCreationRequest(
                AdminContextConnection: _authContext,
                NewSiteUrl: url,
                DisplayName: DisplayName.Trim(),
                Template: SelectedTemplate,
                OwnerLogin: string.IsNullOrWhiteSpace(OwnerLogin) ? null : OwnerLogin.Trim());
            CreatedSiteUrl = await _provisioner.CreateModernSiteAsync(req, CancellationToken.None).ConfigureAwait(true);
            StatusText = $"Site créé : {CreatedSiteUrl}";
            ToastBus.Show("Site créé avec succès.", ToastType.Success);
            RequestClose?.Invoke(true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Site creation failed");
            ErrorText = ex.Message;
            StatusText = "";
        }
        finally
        {
            IsCreating = false;
        }
    }

    [RelayCommand]
    private void Cancel()
    {
        CreatedSiteUrl = null;
        RequestClose?.Invoke(false);
    }
}
