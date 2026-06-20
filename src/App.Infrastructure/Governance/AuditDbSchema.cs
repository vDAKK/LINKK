using Microsoft.Data.Sqlite;

namespace LINKK.Infrastructure.Governance;

internal static class AuditDbSchema
{
    private const int CurrentVersion = 1;

    public static async Task EnsureLatestAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using (var ddl = connection.CreateCommand())
        {
            ddl.CommandText = """
                CREATE TABLE IF NOT EXISTS __SchemaVersion (
                    Version INTEGER NOT NULL PRIMARY KEY
                );
                """;
            await ddl.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var current = await GetCurrentVersionAsync(connection, cancellationToken).ConfigureAwait(false);
        if (current >= CurrentVersion)
        {
            return;
        }

        if (current < 1)
        {
            await ApplyMigration1Async(connection, cancellationToken).ConfigureAwait(false);
        }

        await using (var setVersion = connection.CreateCommand())
        {
            setVersion.CommandText = "INSERT INTO __SchemaVersion (Version) VALUES ($v);";
            setVersion.Parameters.AddWithValue("$v", CurrentVersion);
            await setVersion.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<int> GetCurrentVersionAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(MAX(Version), 0) FROM __SchemaVersion;";
        var result = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToInt32(result);
    }

    private static async Task ApplyMigration1Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE AuditScans (
                Id              TEXT PRIMARY KEY,
                TenantId        TEXT NOT NULL,
                Scope           TEXT NOT NULL,
                StartedAt       TEXT NOT NULL,
                CompletedAt     TEXT NULL,
                Status          TEXT NOT NULL,
                SiteCount       INTEGER NOT NULL DEFAULT 0,
                GroupCount      INTEGER NOT NULL DEFAULT 0,
                Error           TEXT NULL
            );
            CREATE INDEX IX_AuditScans_TenantId_StartedAt ON AuditScans(TenantId, StartedAt DESC);

            CREATE TABLE AuditSites (
                Id              INTEGER PRIMARY KEY AUTOINCREMENT,
                ScanId          TEXT NOT NULL REFERENCES AuditScans(Id) ON DELETE CASCADE,
                SiteId          TEXT NOT NULL,
                Url             TEXT NOT NULL,
                Title           TEXT NOT NULL,
                Template        TEXT NULL,
                CreatedAt       TEXT NULL,
                StorageUsedBytes INTEGER NULL,
                GroupId         TEXT NULL,
                IsTeamsConnected INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IX_AuditSites_ScanId ON AuditSites(ScanId);

            CREATE TABLE AuditGroups (
                Id              INTEGER PRIMARY KEY AUTOINCREMENT,
                ScanId          TEXT NOT NULL REFERENCES AuditScans(Id) ON DELETE CASCADE,
                GroupId         TEXT NOT NULL,
                DisplayName     TEXT NOT NULL,
                GroupType       TEXT NOT NULL,
                Visibility      TEXT NULL,
                MemberCount     INTEGER NULL,
                OwnerCount      INTEGER NULL,
                CreatedAt       TEXT NULL
            );
            CREATE INDEX IX_AuditGroups_ScanId ON AuditGroups(ScanId);
            """;
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
