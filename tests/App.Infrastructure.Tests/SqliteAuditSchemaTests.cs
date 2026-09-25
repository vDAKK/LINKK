using Dapper;
using LINKK.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

namespace LINKK.Infrastructure.Tests;

public sealed class SqliteAuditSchemaTests
{
    [Fact]
    public async Task Migration2_adds_hashchain_columns_to_AuditEvents()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        await SqliteSchema.EnsureLatestAsync(conn, default);

        var cols = (await conn.QueryAsync<string>(
            "SELECT name FROM pragma_table_info('AuditEvents')")).ToHashSet();

        cols.Should().Contain(["Type", "Outcome", "Kind", "SourcePath",
            "TargetPath", "CountsJson", "Actor", "PrevHash", "Hash"]);

        // Not pinned to a literal: this test is about migration 2 having been
        // applied, not about which migration happens to be the newest. Pinning
        // it made every later migration fail this test for no real reason.
        var version = await conn.ExecuteScalarAsync<long>(
            "SELECT MAX(Version) FROM __SchemaVersion");
        version.Should().BeGreaterThanOrEqualTo(2);
    }
}
