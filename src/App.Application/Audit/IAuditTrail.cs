using LINKK.Domain;

namespace LINKK.Application.Audit;

public interface IAuditTrail
{
    Task RecordAsync(AuditEvent e, CancellationToken ct);
    Task<IReadOnlyList<AuditEvent>> QueryAsync(AuditQuery filter, CancellationToken ct);
    Task<ChainVerification> VerifyAsync(CancellationToken ct);
    Task<AuditExport> ExportAsync(AuditQuery filter, ExportFormat fmt, bool signed, CancellationToken ct);
}

public sealed record AuditQuery
{
    public Guid? JobId { get; init; }
    public AuditEventType? Type { get; init; }
    public AuditOutcome? Outcome { get; init; }
    public DateTimeOffset? From { get; init; }
    public DateTimeOffset? To { get; init; }
    public int Skip { get; init; }
    public int Take { get; init; } = 100;
}

public sealed record ChainVerification(bool Intact, long? FirstBrokenSeq, long Count);

public enum ExportFormat { Csv, Json }

public sealed record AuditExport(ExportFormat Format, byte[] Content, string SuggestedFileName, bool Signed);
