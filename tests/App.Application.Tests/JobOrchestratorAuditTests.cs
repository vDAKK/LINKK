using LINKK.Application.Audit;
using LINKK.Application.Jobs;
using LINKK.Application.Planning;
using LINKK.Application.Throttling;
using LINKK.Application.Workers;
using LINKK.Domain;
using LINKK.Shared.Dtos;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace LINKK.Application.Tests;

public sealed class JobOrchestratorAuditTests
{
    private static Job MakeJob(AuditLevel level) => new()
    {
        Id = Guid.NewGuid(),
        Name = "j",
        Source = TestConn(),
        Target = TestConn(),
        Options = new JobOptions { AuditLevel = level, MaxParallelism = 1 },
    };

    private static TenantConnection TestConn() => new()
    {
        TenantId = Guid.NewGuid(),
        TenantDomain = "contoso.onmicrosoft.com",
        SiteUrl = new Uri("https://contoso.sharepoint.com/sites/s"),
        AppClientId = Guid.NewGuid(),
    };

    private static (JobOrchestrator orch, List<AuditEvent> recorded) Build(IReadOnlyList<Artifact> artifacts)
    {
        var store = Substitute.For<IJobStore>();
        store.GetArtifactsAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(artifacts);

        var planner = Substitute.For<IDagPlanner>();
        planner.ComputeExecutionLevels(Arg.Any<IReadOnlyList<Artifact>>())
            .Returns(new List<IReadOnlyList<Artifact>> { artifacts });

        var worker = Substitute.For<IWorker>();
        worker.ExecuteAsync(Arg.Any<ArtifactWorkItem>())
            .Returns(WorkerExecutionResult.Completed());

        var workers = Substitute.For<IWorkerRegistry>();
        workers.TryGetWorker(Arg.Any<ArtifactKind>(), out Arg.Any<IWorker?>())
            .Returns(ci => { ci[1] = worker; return true; });

        var throttle = Substitute.For<IThrottlingGovernor>();

        var trail = Substitute.For<IAuditTrail>();
        var recorded = new List<AuditEvent>();
        trail.RecordAsync(Arg.Do<AuditEvent>(recorded.Add), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        var orch = new JobOrchestrator(store, planner, workers, throttle,
            NullLogger<JobOrchestrator>.Instance, trail);
        return (orch, recorded);
    }

    [Fact]
    public async Task Full_level_records_per_artifact_success()
    {
        var art = new Artifact
        {
            Id = Guid.NewGuid(),
            JobId = Guid.NewGuid(),
            Kind = ArtifactKind.File,
            SourceId = "1",
            SourcePath = "/a",
            TargetPath = "/b",
            IdempotencyKey = new IdempotencyKey("k"),
        };
        var (orch, recorded) = Build([art]);
        await orch.StartJobAsync(MakeJob(AuditLevel.Full), default);

        recorded.Select(e => e.Type).Should().Contain(AuditEventType.ArtifactMigrated);
        recorded.Select(e => e.Type).Should().Contain(AuditEventType.JobStarted);
        recorded.Select(e => e.Type).Should().Contain(AuditEventType.JobCompleted);
    }

    [Fact]
    public async Task ErrorsOnly_level_does_not_record_successful_artifacts()
    {
        var art = new Artifact
        {
            Id = Guid.NewGuid(),
            JobId = Guid.NewGuid(),
            Kind = ArtifactKind.File,
            SourceId = "1",
            SourcePath = "/a",
            TargetPath = "/b",
            IdempotencyKey = new IdempotencyKey("k"),
        };
        var (orch, recorded) = Build([art]);
        await orch.StartJobAsync(MakeJob(AuditLevel.ErrorsOnly), default);

        recorded.Select(e => e.Type).Should().NotContain(AuditEventType.ArtifactMigrated);
        recorded.Select(e => e.Type).Should().NotContain(AuditEventType.PhaseSummary);
    }

    [Fact]
    public async Task ErrorsOnly_still_records_job_lifecycle_events()
    {
        var art = new Artifact
        {
            Id = Guid.NewGuid(),
            JobId = Guid.NewGuid(),
            Kind = ArtifactKind.File,
            SourceId = "1",
            SourcePath = "/a",
            TargetPath = "/b",
            IdempotencyKey = new IdempotencyKey("k"),
        };
        var (orch, recorded) = Build([art]);
        await orch.StartJobAsync(MakeJob(AuditLevel.ErrorsOnly), default);

        recorded.Select(e => e.Type).Should().Contain(AuditEventType.JobStarted);
        recorded.Select(e => e.Type).Should().Contain(AuditEventType.JobCompleted);
    }
}
