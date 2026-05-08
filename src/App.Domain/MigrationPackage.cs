namespace LINKK.Domain;

public sealed record MigrationPackage
{
    public required Guid Id { get; init; }
    public required Guid JobId { get; init; }
    public required string ManifestXmlPath { get; init; }
    public required Uri BlobContainerUrl { get; init; }
    public required byte[] EncryptionKey { get; init; }
    public Guid? SharePointJobId { get; init; }
    public string? SharePointJobStatus { get; init; }
    public ArtifactState State { get; init; } = ArtifactState.Pending;
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
}
