namespace LINKK.Broker.Contracts;

public sealed record SignRequest(string Digest);

public sealed record SignResponse(string Signature, string CertThumbprint, string Algorithm);
