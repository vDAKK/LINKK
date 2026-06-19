namespace LINKK.Broker.Contracts;

public sealed record TokenRequest(Guid TenantId, string Resource);
public sealed record TokenResponse(string AccessToken, DateTimeOffset ExpiresOn);
