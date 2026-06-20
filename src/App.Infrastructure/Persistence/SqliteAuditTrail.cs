using System.Text;
using System.Text.Json;
using Dapper;
using LINKK.Application.Audit;
using LINKK.Domain;
using Microsoft.Extensions.Logging;

namespace LINKK.Infrastructure.Persistence;

public sealed class SqliteAuditTrail : IAuditTrail
{
    private readonly ISqliteConnectionFactory _factory;
    private readonly ILogger<SqliteAuditTrail> _logger;
    private readonly SemaphoreSlim _appendLock = new(1, 1);
    private readonly IAuditSigner? _signer;

    public SqliteAuditTrail(ISqliteConnectionFactory factory, ILogger<SqliteAuditTrail> logger, IAuditSigner? signer = null)
    {
        _factory = factory;
        _logger = logger;
        _signer = signer;
    }

    public async Task RecordAsync(AuditEvent e, CancellationToken ct)
    {
        await _appendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await _factory.OpenAsync(ct).ConfigureAwait(false);
            var prevHash = await conn.ExecuteScalarAsync<string?>(
                "SELECT Hash FROM AuditEvents ORDER BY Id DESC LIMIT 1").ConfigureAwait(false)
                ?? AuditCanonical.GenesisHash;

            var hash = AuditCanonical.ComputeHash(prevHash, e);

            await conn.ExecuteAsync(
                """
                INSERT INTO AuditEvents
                    (Timestamp, JobId, ArtifactId, Level, Message, Exception,
                     Type, Outcome, Kind, SourcePath, TargetPath, CountsJson, Actor, PrevHash, Hash)
                VALUES
                    (@Timestamp, @JobId, @ArtifactId, @Level, @Message, @Exception,
                     @Type, @Outcome, @Kind, @SourcePath, @TargetPath, @CountsJson, @Actor, @PrevHash, @Hash);
                """,
                new
                {
                    Timestamp = e.Timestamp.ToUniversalTime().ToString("O"),
                    JobId = e.JobId?.ToString("D"),
                    ArtifactId = e.ArtifactId?.ToString("D"),
                    Level = e.Outcome.ToString(),
                    e.Message,
                    e.Exception,
                    Type = e.Type.ToString(),
                    Outcome = e.Outcome.ToString(),
                    Kind = e.Kind?.ToString(),
                    e.SourcePath,
                    e.TargetPath,
                    e.CountsJson,
                    e.Actor,
                    PrevHash = prevHash,
                    Hash = hash,
                }).ConfigureAwait(false);
        }
        finally
        {
            _appendLock.Release();
        }
    }

    public async Task<ChainVerification> VerifyAsync(CancellationToken ct)
    {
        await using var conn = await _factory.OpenAsync(ct).ConfigureAwait(false);
        var rows = await conn.QueryAsync<AuditRow>(
            "SELECT * FROM AuditEvents ORDER BY Id ASC").ConfigureAwait(false);

        var prev = AuditCanonical.GenesisHash;
        long count = 0;
        foreach (var row in rows)
        {
            count++;
            var e = row.ToDomain();
            if (row.PrevHash != prev || AuditCanonical.ComputeHash(prev, e) != row.Hash)
            {
                return new ChainVerification(false, row.Seq, count);
            }
            prev = row.Hash;
        }
        return new ChainVerification(true, null, count);
    }

    public async Task<IReadOnlyList<AuditEvent>> QueryAsync(AuditQuery filter, CancellationToken ct)
    {
        await using var conn = await _factory.OpenAsync(ct).ConfigureAwait(false);
        var sql = new StringBuilder("SELECT * FROM AuditEvents WHERE 1=1");
        var p = new DynamicParameters();
        if (filter.JobId is { } j) { sql.Append(" AND JobId = @JobId"); p.Add("JobId", j.ToString("D")); }
        if (filter.Type is { } t) { sql.Append(" AND Type = @Type"); p.Add("Type", t.ToString()); }
        if (filter.Outcome is { } o) { sql.Append(" AND Outcome = @Outcome"); p.Add("Outcome", o.ToString()); }
        if (filter.From is { } f) { sql.Append(" AND Timestamp >= @From"); p.Add("From", f.ToUniversalTime().ToString("O")); }
        if (filter.To is { } to) { sql.Append(" AND Timestamp <= @To"); p.Add("To", to.ToUniversalTime().ToString("O")); }
        sql.Append(" ORDER BY Id ASC LIMIT @Take OFFSET @Skip");
        p.Add("Take", filter.Take);
        p.Add("Skip", filter.Skip);

        var rows = await conn.QueryAsync<AuditRow>(sql.ToString(), p).ConfigureAwait(false);
        return rows.Select(r => r.ToDomain()).ToList();
    }

    public async Task<AuditExport> ExportAsync(AuditQuery filter, ExportFormat fmt, bool signed, CancellationToken ct)
    {
        // Export the full matching set, not a single page.
        var all = await QueryAsync(filter with { Skip = 0, Take = int.MaxValue }, ct).ConfigureAwait(false);
        var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss");

        if (fmt == ExportFormat.Csv)
        {
            var sb = new StringBuilder();
            sb.AppendLine("Seq,Timestamp,Type,Outcome,JobId,Kind,SourcePath,TargetPath,Message,Hash");
            foreach (var e in all)
            {
                sb.Append(e.Seq).Append(',')
                  .Append(Csv(e.Timestamp.ToString("O"))).Append(',')
                  .Append(Csv(e.Type.ToString())).Append(',')
                  .Append(Csv(e.Outcome.ToString())).Append(',')
                  .Append(Csv(e.JobId?.ToString("D"))).Append(',')
                  .Append(Csv(e.Kind?.ToString())).Append(',')
                  .Append(Csv(e.SourcePath)).Append(',')
                  .Append(Csv(e.TargetPath)).Append(',')
                  .Append(Csv(e.Message)).Append(',')
                  .Append(Csv(e.Hash)).Append('\n');
            }
            return new AuditExport(ExportFormat.Csv, Encoding.UTF8.GetBytes(sb.ToString()),
                $"linkk-audit-{stamp}.csv", Signed: false);
        }

        var firstHash = all.Count > 0 ? all[0].Hash : AuditCanonical.GenesisHash;
        var lastHash = all.Count > 0 ? all[^1].Hash : AuditCanonical.GenesisHash;
        string? signature = null, thumb = null, algo = null;
        var didSign = false;
        if (signed && _signer is not null)
        {
            // TODO(Task 8): placeholder digest. Task 8 (signed export) must define and
            // document the exact, envelope-reproducible digest over (firstHash, lastHash,
            // count) — not this ad-hoc ComputeHash over the last event. Reproducibility
            // from the envelope alone is required for offline verification.
            var digest = AuditCanonical.ComputeHash(firstHash + lastHash, all.Count > 0 ? all[^1] : SignSeed());
            var sig = await _signer.SignAsync(digest, ct).ConfigureAwait(false);
            if (sig is not null) { signature = sig.Signature; thumb = sig.CertThumbprint; algo = sig.Algorithm; didSign = true; }
        }

        var envelope = new
        {
            events = all,
            exportedAt = DateTimeOffset.UtcNow,
            count = all.Count,
            firstHash,
            lastHash,
            signature,
            certThumbprint = thumb,
            algorithm = algo,
        };
        var json = JsonSerializer.SerializeToUtf8Bytes(envelope, new JsonSerializerOptions { WriteIndented = true });
        return new AuditExport(ExportFormat.Json, json, $"linkk-audit-{stamp}.json", Signed: didSign);

        static string Csv(string? v)
        {
            v ??= "";
            return v.Contains(',') || v.Contains('"') || v.Contains('\n')
                ? "\"" + v.Replace("\"", "\"\"") + "\""
                : v;
        }

        static AuditEvent SignSeed() => new()
        {
            Timestamp = DateTimeOffset.UnixEpoch, Type = AuditEventType.JobStarted,
            Outcome = AuditOutcome.Info, Message = "empty", Actor = "system",
        };
    }

    private sealed class AuditRow
    {
        public long Id { get; set; }
        public long Seq => Id;
        public string Timestamp { get; set; } = "";
        public string? JobId { get; set; }
        public string? ArtifactId { get; set; }
        public string Type { get; set; } = "Info";
        public string Outcome { get; set; } = "Info";
        public string? Kind { get; set; }
        public string? SourcePath { get; set; }
        public string? TargetPath { get; set; }
        public string Message { get; set; } = "";
        public string? Exception { get; set; }
        public string? CountsJson { get; set; }
        public string Actor { get; set; } = "";
        public string PrevHash { get; set; } = "";
        public string Hash { get; set; } = "";

        public AuditEvent ToDomain() => new()
        {
            Seq = Id,
            Timestamp = DateTimeOffset.Parse(Timestamp, null, System.Globalization.DateTimeStyles.RoundtripKind),
            JobId = JobId is null ? null : Guid.Parse(JobId),
            ArtifactId = ArtifactId is null ? null : Guid.Parse(ArtifactId),
            Type = Enum.Parse<AuditEventType>(Type),
            Outcome = Enum.Parse<AuditOutcome>(Outcome),
            Kind = Kind is null ? null : Enum.Parse<ArtifactKind>(Kind),
            SourcePath = SourcePath,
            TargetPath = TargetPath,
            Message = Message,
            Exception = Exception,
            CountsJson = CountsJson,
            Actor = Actor,
            PrevHash = PrevHash,
            Hash = Hash,
        };
    }
}
