using Microsoft.Data.Sqlite;

namespace LINKK.Infrastructure.Persistence;

internal static class SqliteSchema
{
    private const int CurrentVersion = 3;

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

        if (current < 2)
        {
            await ApplyMigration2Async(connection, cancellationToken).ConfigureAwait(false);
        }

        if (current < 3)
        {
            await ApplyMigration3Async(connection, cancellationToken).ConfigureAwait(false);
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
            CREATE TABLE Jobs (
                Id              TEXT PRIMARY KEY,
                Name            TEXT NOT NULL,
                SourceJson      TEXT NOT NULL,
                TargetJson      TEXT NOT NULL,
                OptionsJson     TEXT NOT NULL,
                State           TEXT NOT NULL,
                CreatedAt       TEXT NOT NULL,
                StartedAt       TEXT NULL,
                CompletedAt     TEXT NULL,
                FailureReason   TEXT NULL
            );

            CREATE TABLE Artifacts (
                Id              TEXT PRIMARY KEY,
                JobId           TEXT NOT NULL REFERENCES Jobs(Id) ON DELETE CASCADE,
                Kind            TEXT NOT NULL,
                SourceId        TEXT NOT NULL,
                SourcePath      TEXT NOT NULL,
                TargetPath      TEXT NOT NULL,
                IdempotencyKey  TEXT NOT NULL,
                DependsOnJson   TEXT NOT NULL DEFAULT '[]',
                State           TEXT NOT NULL,
                Attempts        INTEGER NOT NULL DEFAULT 0,
                LastError       TEXT NULL,
                CheckpointJson  TEXT NULL,
                PayloadJson     TEXT NULL,
                StartedAt       TEXT NULL,
                CompletedAt     TEXT NULL
            );
            CREATE INDEX IX_Artifacts_JobId ON Artifacts(JobId);
            CREATE UNIQUE INDEX IX_Artifacts_IdempotencyKey ON Artifacts(IdempotencyKey);

            CREATE TABLE Mappings (
                Id          TEXT PRIMARY KEY,
                JobId       TEXT NOT NULL REFERENCES Jobs(Id) ON DELETE CASCADE,
                Type        TEXT NOT NULL,
                SourceKey   TEXT NOT NULL,
                TargetKey   TEXT NULL,
                Status      TEXT NOT NULL,
                Note        TEXT NULL
            );
            CREATE INDEX IX_Mappings_JobId_Type ON Mappings(JobId, Type);

            CREATE TABLE AuditEvents (
                Id          INTEGER PRIMARY KEY AUTOINCREMENT,
                Timestamp   TEXT NOT NULL,
                JobId       TEXT NULL,
                ArtifactId  TEXT NULL,
                Level       TEXT NOT NULL,
                Message     TEXT NOT NULL,
                Exception   TEXT NULL
            );
            CREATE INDEX IX_AuditEvents_JobId ON AuditEvents(JobId);
            """;
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ApplyMigration2Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            ALTER TABLE AuditEvents ADD COLUMN Type        TEXT NOT NULL DEFAULT 'Info';
            ALTER TABLE AuditEvents ADD COLUMN Outcome     TEXT NOT NULL DEFAULT 'Info';
            ALTER TABLE AuditEvents ADD COLUMN Kind        TEXT NULL;
            ALTER TABLE AuditEvents ADD COLUMN SourcePath  TEXT NULL;
            ALTER TABLE AuditEvents ADD COLUMN TargetPath  TEXT NULL;
            ALTER TABLE AuditEvents ADD COLUMN CountsJson  TEXT NULL;
            ALTER TABLE AuditEvents ADD COLUMN Actor       TEXT NOT NULL DEFAULT '';
            ALTER TABLE AuditEvents ADD COLUMN PrevHash    TEXT NOT NULL DEFAULT '';
            ALTER TABLE AuditEvents ADD COLUMN Hash        TEXT NOT NULL DEFAULT '';
            CREATE INDEX IF NOT EXISTS IX_AuditEvents_Type ON AuditEvents(Type);
            CREATE INDEX IF NOT EXISTS IX_AuditEvents_Timestamp ON AuditEvents(Timestamp);
            """;
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Resumable migration plan (MigrationEngine). Separate from Artifacts on
    /// purpose: Artifacts model migrated OBJECTS for the artifact-level DAG,
    /// MigrationSteps model PHASES of a run.
    ///
    /// The UNIQUE index on (JobId, Kind, StepKey) is the load-bearing part — it
    /// is the identity a rebuilt plan re-attaches to after a restart, and what
    /// makes SaveStep an idempotent upsert rather than an append.
    /// </summary>
    private static async Task ApplyMigration3Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS MigrationSteps (
                Id              TEXT PRIMARY KEY,
                JobId           TEXT NOT NULL REFERENCES Jobs(Id) ON DELETE CASCADE,
                Kind            TEXT NOT NULL,
                StepKey         TEXT NOT NULL DEFAULT '',
                Title           TEXT NOT NULL,
                StepOrder       INTEGER NOT NULL,
                State           TEXT NOT NULL,
                Attempts        INTEGER NOT NULL DEFAULT 0,
                LastError       TEXT NULL,
                SummaryJson     TEXT NULL,
                PayloadJson     TEXT NULL,
                StartedAt       TEXT NULL,
                CompletedAt     TEXT NULL
            );
            CREATE INDEX IF NOT EXISTS IX_MigrationSteps_JobId ON MigrationSteps(JobId);
            CREATE UNIQUE INDEX IF NOT EXISTS IX_MigrationSteps_Identity
                ON MigrationSteps(JobId, Kind, StepKey);
            """;
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
