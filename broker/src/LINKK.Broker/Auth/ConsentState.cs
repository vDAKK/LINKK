namespace LINKK.Broker.Auth;

/// <summary>Payload embedded (signed) in the OAuth admin-consent <c>state</c>.</summary>
public sealed record ConsentState(Guid LicenseeId, string Role, string Nonce, long IssuedAtUnix);
