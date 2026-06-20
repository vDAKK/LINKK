namespace LINKK.Workers.Governance.Store;

public sealed record AuditScanRecord(
    Guid Id,
    Guid TenantId,
    string Scope,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt,
    string Status,
    int SiteCount,
    int GroupCount,
    string? Error);
