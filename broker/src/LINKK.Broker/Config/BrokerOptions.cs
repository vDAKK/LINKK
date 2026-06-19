namespace LINKK.Broker.Config;

public sealed class BrokerOptions
{
    public string PublisherAppId { get; set; } = "";
    public string RedirectUri { get; set; } = "";
    public string StateHmacKeyBase64 { get; set; } = "";
    public TimeSpan StateMaxAge { get; set; } = TimeSpan.FromMinutes(10);
}
