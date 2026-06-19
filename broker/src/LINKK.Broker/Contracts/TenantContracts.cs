namespace LINKK.Broker.Contracts;

public sealed record TenantInfo(Guid TenantId, string Role, long ConsentedAtUnix);
