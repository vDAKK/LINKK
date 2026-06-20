namespace LINKK.Domain;

public sealed record AuditEvent
{
    public long Seq { get; init; }
    public required DateTimeOffset Timestamp { get; init; }
    public Guid? JobId { get; init; }
    public Guid? ArtifactId { get; init; }
    public required AuditEventType Type { get; init; }
    public required AuditOutcome Outcome { get; init; }
    public ArtifactKind? Kind { get; init; }
    public string? SourcePath { get; init; }
    public string? TargetPath { get; init; }
    public required string Message { get; init; }
    public string? Exception { get; init; }
    public string? CountsJson { get; init; }
    public required string Actor { get; init; }
    public string PrevHash { get; init; } = "";
    public string Hash { get; init; } = "";
}
