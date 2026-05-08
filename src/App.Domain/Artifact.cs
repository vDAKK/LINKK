namespace LINKK.Domain;

public sealed record Artifact
{
    public required Guid Id { get; init; }
    public required Guid JobId { get; init; }
    public required ArtifactKind Kind { get; init; }
    public required string SourceId { get; init; }
    public required string SourcePath { get; init; }
    public required string TargetPath { get; init; }
    public required IdempotencyKey IdempotencyKey { get; init; }
    public IReadOnlyList<Guid> DependsOn { get; init; } = [];
    public ArtifactState State { get; init; } = ArtifactState.Pending;
    public int Attempts { get; init; }
    public string? LastError { get; init; }
    public string? CheckpointJson { get; init; }
    public string? PayloadJson { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
}
