using Dapper;
using LINKK.Application.Jobs.Engine;
using LINKK.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace LINKK.Infrastructure.Tests;

public sealed class SqliteMigrationStepStoreTests : IDisposable
{
    private readonly string _dbPath =
        Path.Combine(Path.GetTempPath(), $"linkk-steps-{Guid.NewGuid():N}.db");

    private SqliteMigrationStepStore NewStore() =>
        new(new SqliteConnectionFactory(NullLogger<SqliteConnectionFactory>.Instance, _dbPath),
            NullLogger<SqliteMigrationStepStore>.Instance);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (File.Exists(_dbPath))
            {
                File.Delete(_dbPath);
            }
        }
        catch (IOException)
        {
            // Temp file left behind on a locked handle is harmless.
        }
    }

    /// <summary>A job row has to exist first: MigrationSteps.JobId is a FK.</summary>
    private async Task<Guid> SeedJobAsync()
    {
        var jobId = Guid.NewGuid();
        var factory = new SqliteConnectionFactory(NullLogger<SqliteConnectionFactory>.Instance, _dbPath);
        await using var conn = await factory.OpenAsync(default);
        await conn.ExecuteAsync(
            """
            INSERT INTO Jobs (Id, Name, SourceJson, TargetJson, OptionsJson, State, CreatedAt)
            VALUES (@Id, 'j', '{}', '{}', '{}', 'Created', @Now);
            """,
            new { Id = jobId.ToString("D"), Now = DateTimeOffset.UtcNow.ToString("O") });
        return jobId;
    }

    private static MigrationStep Step(Guid jobId, MigrationStepKind kind, string key, int order) => new()
    {
        Id = Guid.NewGuid(),
        JobId = jobId,
        Kind = kind,
        Key = key,
        Title = $"{kind} {key}",
        Order = order,
    };

    [Fact]
    public async Task Migration3_creates_the_MigrationSteps_table()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        await SqliteSchema.EnsureLatestAsync(conn, default);

        var cols = (await conn.QueryAsync<string>(
            "SELECT name FROM pragma_table_info('MigrationSteps')")).ToHashSet();

        cols.Should().Contain(["Id", "JobId", "Kind", "StepKey", "Title", "StepOrder",
            "State", "Attempts", "LastError", "SummaryJson", "PayloadJson",
            "StartedAt", "CompletedAt"]);
    }

    [Fact]
    public async Task Steps_round_trip_and_come_back_in_plan_order()
    {
        var jobId = await SeedJobAsync();
        var store = NewStore();

        await store.SaveStepAsync(Step(jobId, MigrationStepKind.ListCopy, "b", 2) with
        {
            State = MigrationStepState.Completed,
            Attempts = 1,
            SummaryJson = """{"copied":12}""",
            CompletedAt = DateTimeOffset.UtcNow,
        }, default);
        await store.SaveStepAsync(Step(jobId, MigrationStepKind.SiteColumns, "", 0), default);
        await store.SaveStepAsync(Step(jobId, MigrationStepKind.ListCopy, "a", 1), default);

        var steps = await store.GetStepsAsync(jobId, default);

        steps.Select(s => s.Order).Should().Equal(0, 1, 2);
        steps.Select(s => s.Key).Should().Equal("", "a", "b");

        var completed = steps.Single(s => s.Key == "b");
        completed.State.Should().Be(MigrationStepState.Completed);
        completed.Kind.Should().Be(MigrationStepKind.ListCopy);
        completed.SummaryJson.Should().Be("""{"copied":12}""");
        completed.CompletedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task Saving_the_same_identity_updates_in_place_instead_of_duplicating()
    {
        // This is the behaviour resume depends on: a plan rebuilt after a restart
        // generates fresh step Ids, so an Id-keyed upsert would insert a second
        // row and the engine would never see the earlier "Completed".
        var jobId = await SeedJobAsync();
        var store = NewStore();

        var first = Step(jobId, MigrationStepKind.ListCopy, "list-a", 0);
        await store.SaveStepAsync(first, default);

        var rebuiltWithNewId = Step(jobId, MigrationStepKind.ListCopy, "list-a", 0) with
        {
            State = MigrationStepState.Completed,
            Attempts = 2,
        };
        rebuiltWithNewId.Id.Should().NotBe(first.Id);
        await store.SaveStepAsync(rebuiltWithNewId, default);

        var steps = await store.GetStepsAsync(jobId, default);
        steps.Should().ContainSingle();
        steps[0].State.Should().Be(MigrationStepState.Completed);
        steps[0].Attempts.Should().Be(2);
    }

    [Fact]
    public async Task Same_kind_with_different_keys_are_distinct_steps()
    {
        var jobId = await SeedJobAsync();
        var store = NewStore();

        await store.SaveStepAsync(Step(jobId, MigrationStepKind.ListCopy, "list-a", 0), default);
        await store.SaveStepAsync(Step(jobId, MigrationStepKind.ListCopy, "list-b", 1), default);

        (await store.GetStepsAsync(jobId, default)).Should().HaveCount(2);
    }

    [Fact]
    public async Task Delete_clears_only_the_targeted_job()
    {
        var jobA = await SeedJobAsync();
        var jobB = await SeedJobAsync();
        var store = NewStore();

        await store.SaveStepAsync(Step(jobA, MigrationStepKind.ListCopy, "x", 0), default);
        await store.SaveStepAsync(Step(jobB, MigrationStepKind.ListCopy, "x", 0), default);

        await store.DeleteStepsAsync(jobA, default);

        (await store.GetStepsAsync(jobA, default)).Should().BeEmpty();
        (await store.GetStepsAsync(jobB, default)).Should().ContainSingle();
    }
}
