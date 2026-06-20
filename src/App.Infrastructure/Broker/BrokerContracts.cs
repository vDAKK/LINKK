namespace LINKK.Infrastructure.Broker;

public sealed record BrokerTokenResponse(string AccessToken, DateTimeOffset ExpiresOn);
public sealed record BrokerTenant(Guid TenantId, string Role, long ConsentedAtUnix);
public sealed record BrokerSignResponse(string Signature, string CertThumbprint, string Algorithm);

public class BrokerException : Exception
{
    public BrokerException(string message) : base(message) { }
}
public sealed class BrokerUnauthorizedException : BrokerException
{
    public BrokerUnauthorizedException() : base("Broker rejected the API key (401).") { }
}
public sealed class BrokerTenantNotAuthorizedException : BrokerException
{
    public BrokerTenantNotAuthorizedException() : base("Tenant not authorized for this licensee (403).") { }
}
