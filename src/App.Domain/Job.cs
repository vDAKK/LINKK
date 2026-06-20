namespace LINKK.Domain;

public sealed record Job
{
    public required Guid Id { get; init; }
    public required string Name { get; init; }
    public required TenantConnection Source { get; init; }
    public required TenantConnection Target { get; init; }
    public required JobOptions Options { get; init; }
    public JobState State { get; init; } = JobState.Created;
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
    public string? FailureReason { get; init; }

    public TenantTopology Topology =>
        Source.TenantId == Target.TenantId
            ? TenantTopology.SameTenant
            : TenantTopology.DifferentTenant;
}

public sealed record JobOptions
{
    public bool PreserveVersions { get; init; } = true;
    public int? MaxVersionsPerFile { get; init; }
    public bool PreservePermissions { get; init; } = true;
    public bool PreserveSystemMetadata { get; init; } = true;
    public PageStrategy PageStrategy { get; init; } = PageStrategy.Preserve;
    public ConflictPolicy OnConflict { get; init; } = ConflictPolicy.Skip;
    public MigrationMode Mode { get; init; } = MigrationMode.Full;
    public int MaxParallelism { get; init; } = 4;
    public int MaxRequestsPerSecond { get; init; } = 10;
    public AuditLevel AuditLevel { get; init; } = AuditLevel.Summary;
}
