namespace LINKK.Domain;

public sealed record Mapping
{
    public required Guid Id { get; init; }
    public required Guid JobId { get; init; }
    public required MappingType Type { get; init; }
    public required string SourceKey { get; init; }
    public string? TargetKey { get; init; }
    public MappingStatus Status { get; init; } = MappingStatus.Unresolved;
    public string? Note { get; init; }
}
