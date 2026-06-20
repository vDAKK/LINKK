using LINKK.Domain;

namespace LINKK.Workers.Identity.Tests;

internal static class T
{
    public static TenantConnection Conn(string domain) => new()
    {
        TenantId = Guid.NewGuid(),
        TenantDomain = domain,
        SiteUrl = new Uri($"https://{domain}/sites/x"),
        AppClientId = Guid.NewGuid(),
    };
}
