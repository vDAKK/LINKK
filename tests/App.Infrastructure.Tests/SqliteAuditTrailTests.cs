using LINKK.Application.Audit;
using LINKK.Domain;
using LINKK.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace LINKK.Infrastructure.Tests;

public sealed class SqliteAuditTrailTests
{
    // One shared in-memory DB per trail: keep a connection open so :memory: persists.
    // Each call gets a unique DB name to avoid cross-test interference.
    private static async Task<(SqliteAuditTrail trail, SqliteConnection keepAlive)> MakeAsync()
    {
        var dbName = $"audit_{Guid.NewGuid():N}";
        var connStr = $"Data Source=file:{dbName}?mode=memory&cache=shared";
        var keepAlive = new SqliteConnection(connStr);
        await keepAlive.OpenAsync();
        var factory = new InMemorySqliteConnectionFactory(connStr);
        await using (var c = await factory.OpenAsync(default))
            await SqliteSchema.EnsureLatestAsync(c, default);
        return (new SqliteAuditTrail(factory, NullLogger<SqliteAuditTrail>.Instance), keepAlive);
    }

    private static AuditEvent Evt(string msg, AuditOutcome outcome = AuditOutcome.Info) => new()
    {
        Timestamp = DateTimeOffset.UnixEpoch,
        Type = AuditEventType.JobStarted,
        Outcome = outcome,
        Message = msg,
        Actor = "tester",
    };

    [Fact]
    public async Task Record_then_Verify_reports_intact_chain()
    {
        var (trail, keep) = await MakeAsync();
        await using var _ = keep;
        await trail.RecordAsync(Evt("a"), default);
        await trail.RecordAsync(Evt("b"), default);
        await trail.RecordAsync(Evt("c"), default);

        var v = await trail.VerifyAsync(default);
        v.Intact.Should().BeTrue();
        v.Count.Should().Be(3);
        v.FirstBrokenSeq.Should().BeNull();
    }

    [Fact]
    public async Task Verify_detects_tampering()
    {
        var (trail, keep) = await MakeAsync();
        await using var _ = keep;
        await trail.RecordAsync(Evt("a"), default);
        await trail.RecordAsync(Evt("b"), default);

        // Tamper directly via SQL (simulating an attacker editing the file).
        // Use the same connection string as the keep-alive so we reach the same in-memory DB.
        await using (var conn = new SqliteConnection(keep.ConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE AuditEvents SET Message = 'EVIL' WHERE Id = 1";
            await cmd.ExecuteNonQueryAsync();
        }

        var v = await trail.VerifyAsync(default);
        v.Intact.Should().BeFalse();
        v.FirstBrokenSeq.Should().Be(1);
    }

    [Fact]
    public async Task Parallel_records_produce_linear_intact_chain()
    {
        var (trail, keep) = await MakeAsync();
        await using var _ = keep;
        await Task.WhenAll(Enumerable.Range(0, 50)
            .Select(i => trail.RecordAsync(Evt($"e{i}"), default)));

        var v = await trail.VerifyAsync(default);
        v.Intact.Should().BeTrue();
        v.Count.Should().Be(50);
    }

    [Fact]
    public async Task Query_filters_by_outcome_and_paginates()
    {
        var (trail, keep) = await MakeAsync();
        await using var _ = keep;
        await trail.RecordAsync(Evt("ok1", AuditOutcome.Success), default);
        await trail.RecordAsync(Evt("fail1", AuditOutcome.Failure), default);
        await trail.RecordAsync(Evt("ok2", AuditOutcome.Success), default);

        var failures = await trail.QueryAsync(new AuditQuery { Outcome = AuditOutcome.Failure }, default);
        failures.Should().ContainSingle().Which.Message.Should().Be("fail1");

        var firstTwo = await trail.QueryAsync(new AuditQuery { Take = 2 }, default);
        firstTwo.Should().HaveCount(2);
        var page2 = await trail.QueryAsync(new AuditQuery { Skip = 2, Take = 2 }, default);
        page2.Should().ContainSingle().Which.Message.Should().Be("ok2");
    }

    [Fact]
    public async Task Export_csv_has_header_and_rows()
    {
        var (trail, keep) = await MakeAsync();
        await using var _ = keep;
        await trail.RecordAsync(Evt("hello"), default);

        var export = await trail.ExportAsync(new AuditQuery(), ExportFormat.Csv, signed: false, default);
        var text = System.Text.Encoding.UTF8.GetString(export.Content);
        text.Should().StartWith("Seq,Timestamp,Type,Outcome");
        text.Should().Contain("hello");
        export.Signed.Should().BeFalse();
        export.SuggestedFileName.Should().EndWith(".csv");
    }

    [Fact]
    public async Task Export_json_envelope_carries_chain_bounds()
    {
        var (trail, keep) = await MakeAsync();
        await using var _ = keep;
        await trail.RecordAsync(Evt("a"), default);
        await trail.RecordAsync(Evt("b"), default);

        var export = await trail.ExportAsync(new AuditQuery(), ExportFormat.Json, signed: false, default);
        using var doc = System.Text.Json.JsonDocument.Parse(export.Content);
        doc.RootElement.GetProperty("count").GetInt32().Should().Be(2);
        doc.RootElement.GetProperty("events").GetArrayLength().Should().Be(2);
        doc.RootElement.TryGetProperty("firstHash", out var _firstHash).Should().BeTrue();
        doc.RootElement.TryGetProperty("lastHash", out var _lastHash).Should().BeTrue();
    }
}

internal sealed class InMemorySqliteConnectionFactory(string connStr) : ISqliteConnectionFactory
{
    public string DatabasePath => connStr;
    public async Task<SqliteConnection> OpenAsync(CancellationToken ct)
    {
        var c = new SqliteConnection(connStr);
        await c.OpenAsync(ct);
        return c;
    }
}
