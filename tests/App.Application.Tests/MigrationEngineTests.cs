using LINKK.Application.Audit;
using LINKK.Application.Jobs;
using LINKK.Application.Jobs.Engine;
using LINKK.Domain;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace LINKK.Application.Tests;

public sealed class MigrationEngineTests
{
    /// <summary>
    /// In-memory step store keyed on (JobId, Kind, Key) — deliberately the same
    /// identity as the UNIQUE index in SQLite, so a test that passes here is
    /// actually testing the resume contract and not an Id-keyed fake that would
    /// hide the duplicate-row bug.
    /// </summary>
    private sealed class FakeStepStore : IMigrationStepStore
    {
        private readonly Dictionary<(Guid, MigrationStepKind, string), MigrationStep> _steps = [];

        public int SaveCount { get; private set; }

        public Task<IReadOnlyList<MigrationStep>> GetStepsAsync(Guid jobId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<MigrationStep>>(
                _steps.Values.Where(s => s.JobId == jobId).OrderBy(s => s.Order).ToList());

        public Task SaveStepAsync(MigrationStep step, CancellationToken ct)
        {
            SaveCount++;
            _steps[(step.JobId, step.Kind, step.Key)] = step;
            return Task.CompletedTask;
        }

        public Task DeleteStepsAsync(Guid jobId, CancellationToken ct)
        {
            foreach (var k in _steps.Keys.Where(k => k.Item1 == jobId).ToList())
            {
                _steps.Remove(k);
            }
            return Task.CompletedTask;
        }

        public MigrationStep? Find(MigrationStepKind kind, string key = "") =>
            _steps.Values.FirstOrDefault(s => s.Kind == kind && s.Key == key);
    }

    private static Job MakeJob() => new()
    {
        Id = Guid.NewGuid(),
        Name = "job",
        Source = Conn(),
        Target = Conn(),
        Options = new JobOptions(),
    };

    private static TenantConnection Conn() => new()
    {
        TenantId = Guid.NewGuid(),
        TenantDomain = "contoso.onmicrosoft.com",
        SiteUrl = new Uri("https://contoso.sharepoint.com/sites/s"),
        AppClientId = Guid.NewGuid(),
    };

    private static (MigrationEngine engine, FakeStepStore steps, List<Job> savedJobs) Build()
    {
        var steps = new FakeStepStore();

        var jobs = Substitute.For<IJobStore>();
        var savedJobs = new List<Job>();
        jobs.SaveJobAsync(Arg.Do<Job>(savedJobs.Add), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        var audit = Substitute.For<IAuditTrail>();
        audit.RecordAsync(Arg.Any<AuditEvent>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        var engine = new MigrationEngine(steps, jobs, audit, NullLogger<MigrationEngine>.Instance);
        return (engine, steps, savedJobs);
    }

    private static PlannedStep Step(
        MigrationStepKind kind,
        string key,
        Func<StepContext, Task<StepOutcome>> body,
        bool continueOnError = true) => new()
        {
            Kind = kind,
            Key = key,
            Title = $"{kind}:{key}",
            ContinueOnError = continueOnError,
            ExecuteAsync = body,
        };

    private static PlannedStep Ok(MigrationStepKind kind, string key, List<string>? ran = null) =>
        Step(kind, key, ctx =>
        {
            ran?.Add($"{kind}:{key}");
            return Task.FromResult(StepOutcome.Ok("done"));
        });

    [Fact]
    public async Task Fresh_run_executes_every_step_in_plan_order()
    {
        var (engine, steps, savedJobs) = Build();
        var ran = new List<string>();
        var job = MakeJob();

        var plan = new[]
        {
            Ok(MigrationStepKind.SiteColumns, "", ran),
            Ok(MigrationStepKind.ListCopy, "list-a", ran),
            Ok(MigrationStepKind.ListCopy, "list-b", ran),
        };

        var report = await engine.RunAsync(job, plan, null, null, default);

        ran.Should().Equal("SiteColumns:", "ListCopy:list-a", "ListCopy:list-b");
        report.Outcome.Should().Be(RunOutcome.Completed);
        report.StepsExecuted.Should().Be(3);
        report.StepsResumed.Should().Be(0);
        savedJobs.Last().State.Should().Be(JobState.Completed);
        steps.Find(MigrationStepKind.ListCopy, "list-b")!.State
            .Should().Be(MigrationStepState.Completed);
    }

    [Fact]
    public async Task Resume_skips_completed_steps_and_runs_only_the_rest()
    {
        var (engine, _, _) = Build();
        var job = MakeJob();

        // First run: list-b blows up, everything else lands.
        var firstRan = new List<string>();
        var plan1 = new[]
        {
            Ok(MigrationStepKind.SiteColumns, "", firstRan),
            Ok(MigrationStepKind.ListCopy, "list-a", firstRan),
            Step(MigrationStepKind.ListCopy, "list-b", _ => throw new InvalidOperationException("boom")),
        };
        var first = await engine.RunAsync(job, plan1, null, null, default);
        first.StepsFailed.Should().Be(1);
        firstRan.Should().Equal("SiteColumns:", "ListCopy:list-a");

        // Second run: same plan rebuilt from scratch, list-b now succeeds.
        var secondRan = new List<string>();
        var plan2 = new[]
        {
            Ok(MigrationStepKind.SiteColumns, "", secondRan),
            Ok(MigrationStepKind.ListCopy, "list-a", secondRan),
            Ok(MigrationStepKind.ListCopy, "list-b", secondRan),
        };
        var second = await engine.RunAsync(job, plan2, null, null, default);

        // Only the previously-failed step re-ran — that is the whole point.
        secondRan.Should().Equal("ListCopy:list-b");
        second.StepsResumed.Should().Be(2);
        second.StepsExecuted.Should().Be(1);
        second.Outcome.Should().Be(RunOutcome.Completed);
    }

    [Fact]
    public async Task Resume_matches_on_identity_not_on_step_id()
    {
        // A plan rebuilt after an app restart generates brand-new step Ids.
        // Resume must still re-attach to the persisted rows.
        var (engine, steps, _) = Build();
        var job = MakeJob();

        await engine.RunAsync(job, [Ok(MigrationStepKind.ListCopy, "list-a")], null, null, default);
        var idAfterFirst = steps.Find(MigrationStepKind.ListCopy, "list-a")!.Id;

        var ran = new List<string>();
        var report = await engine.RunAsync(job, [Ok(MigrationStepKind.ListCopy, "list-a", ran)], null, null, default);

        ran.Should().BeEmpty("the step was already completed under the same (job, kind, key)");
        report.StepsResumed.Should().Be(1);
        steps.Find(MigrationStepKind.ListCopy, "list-a")!.Id
            .Should().Be(idAfterFirst, "the persisted row is updated, not duplicated");
    }

    [Fact]
    public async Task Failing_step_does_not_abort_the_run_by_default()
    {
        var (engine, _, savedJobs) = Build();
        var ran = new List<string>();
        var job = MakeJob();

        var plan = new[]
        {
            Step(MigrationStepKind.SiteColumns, "", _ => throw new InvalidOperationException("nope")),
            Ok(MigrationStepKind.ListCopy, "list-a", ran),
        };
        var report = await engine.RunAsync(job, plan, null, null, default);

        ran.Should().Equal("ListCopy:list-a");
        report.Outcome.Should().Be(RunOutcome.Completed);
        report.StepsFailed.Should().Be(1);
        report.Errors.Should().ContainSingle().Which.Should().Contain("nope");
        savedJobs.Last().State.Should().Be(JobState.Completed);
    }

    [Fact]
    public async Task Failing_critical_step_aborts_the_run()
    {
        var (engine, _, savedJobs) = Build();
        var ran = new List<string>();
        var job = MakeJob();

        var plan = new[]
        {
            Step(MigrationStepKind.SiteColumns, "",
                _ => Task.FromResult(StepOutcome.Fail("target unreachable")),
                continueOnError: false),
            Ok(MigrationStepKind.ListCopy, "list-a", ran),
        };
        var report = await engine.RunAsync(job, plan, null, null, default);

        ran.Should().BeEmpty();
        report.Outcome.Should().Be(RunOutcome.Failed);
        report.FailureReason.Should().Be("target unreachable");
        savedJobs.Last().State.Should().Be(JobState.Failed);
        savedJobs.Last().FailureReason.Should().Be("target unreachable");
    }

    [Fact]
    public async Task Pause_stops_at_the_next_step_boundary_and_leaves_the_plan_resumable()
    {
        var (engine, steps, savedJobs) = Build();
        var ran = new List<string>();
        var job = MakeJob();

        var plan = new[]
        {
            Step(MigrationStepKind.SiteColumns, "", ctx =>
            {
                ran.Add("SiteColumns:");
                engine.RequestPause(ctx.Job.Id);   // user clicks Pause mid-step
                return Task.FromResult(StepOutcome.Ok());
            }),
            Ok(MigrationStepKind.ListCopy, "list-a", ran),
        };

        var report = await engine.RunAsync(job, plan, null, null, default);

        // The step in flight finished; the NEXT one never started.
        ran.Should().Equal("SiteColumns:");
        report.Outcome.Should().Be(RunOutcome.Paused);
        savedJobs.Last().State.Should().Be(JobState.Paused);
        savedJobs.Last().CompletedAt.Should().BeNull("a paused job is not finished");
        steps.Find(MigrationStepKind.ListCopy, "list-a").Should().BeNull("it never started");

        // And resuming picks up exactly there.
        var resumeRan = new List<string>();
        var resumed = await engine.RunAsync(job, new[]
        {
            Ok(MigrationStepKind.SiteColumns, "", resumeRan),
            Ok(MigrationStepKind.ListCopy, "list-a", resumeRan),
        }, null, null, default);

        resumeRan.Should().Equal("ListCopy:list-a");
        resumed.Outcome.Should().Be(RunOutcome.Completed);
    }

    [Fact]
    public async Task Cancellation_resets_the_interrupted_step_to_pending()
    {
        var (engine, steps, savedJobs) = Build();
        var job = MakeJob();
        using var cts = new CancellationTokenSource();

        var plan = new[]
        {
            Step(MigrationStepKind.ListCopy, "list-a", ctx =>
            {
                cts.Cancel();
                ctx.CancellationToken.ThrowIfCancellationRequested();
                return Task.FromResult(StepOutcome.Ok());
            }),
        };

        var report = await engine.RunAsync(job, plan, null, null, cts.Token);

        report.Outcome.Should().Be(RunOutcome.Cancelled);
        savedJobs.Last().State.Should().Be(JobState.Cancelled);

        // Interrupted is not failed: the step goes back to Pending so a resume
        // retries it instead of surfacing a spurious error to the user.
        var step = steps.Find(MigrationStepKind.ListCopy, "list-a")!;
        step.State.Should().Be(MigrationStepState.Pending);
        step.LastError.Should().Contain("Interrompu");
    }

    [Fact]
    public async Task A_stale_pause_does_not_stop_the_following_run()
    {
        var (engine, _, _) = Build();
        var job = MakeJob();
        var ran = new List<string>();

        engine.RequestPause(job.Id);                  // pause requested...
        await engine.RunAsync(job, [], null, null, default);  // ...consumed by an empty run

        var report = await engine.RunAsync(job, [Ok(MigrationStepKind.ListCopy, "list-a", ran)],
            null, null, default);

        ran.Should().Equal("ListCopy:list-a");
        report.Outcome.Should().Be(RunOutcome.Completed);
    }

    [Fact]
    public async Task CanResume_is_true_only_when_work_is_both_done_and_left()
    {
        var (engine, _, _) = Build();
        var job = MakeJob();

        (await engine.CanResumeAsync(job.Id, default))
            .Should().BeFalse("nothing has run yet");

        await engine.RunAsync(job, new[]
        {
            Ok(MigrationStepKind.SiteColumns, ""),
            Step(MigrationStepKind.ListCopy, "list-a", _ => throw new InvalidOperationException("boom")),
        }, null, null, default);

        (await engine.CanResumeAsync(job.Id, default))
            .Should().BeTrue("one step succeeded and one is still outstanding");

        await engine.RunAsync(job, new[]
        {
            Ok(MigrationStepKind.SiteColumns, ""),
            Ok(MigrationStepKind.ListCopy, "list-a"),
        }, null, null, default);

        (await engine.CanResumeAsync(job.Id, default))
            .Should().BeFalse("everything is done");
    }

    [Fact]
    public async Task Reset_clears_the_plan_so_the_next_run_starts_from_zero()
    {
        var (engine, _, _) = Build();
        var job = MakeJob();
        var ran = new List<string>();

        await engine.RunAsync(job, [Ok(MigrationStepKind.ListCopy, "list-a")], null, null, default);
        await engine.ResetAsync(job.Id, default);

        var report = await engine.RunAsync(job, [Ok(MigrationStepKind.ListCopy, "list-a", ran)],
            null, null, default);

        ran.Should().Equal("ListCopy:list-a");
        report.StepsResumed.Should().Be(0);
    }

    [Fact]
    public async Task Skipped_steps_are_terminal_and_not_retried_on_resume()
    {
        var (engine, _, _) = Build();
        var job = MakeJob();

        await engine.RunAsync(job,
            [Step(MigrationStepKind.ModernPages, "", _ => Task.FromResult(StepOutcome.Skip("aucune page")))],
            null, null, default);

        var ran = new List<string>();
        var report = await engine.RunAsync(job, [Ok(MigrationStepKind.ModernPages, "", ran)], null, null, default);

        ran.Should().BeEmpty();
        report.StepsResumed.Should().Be(1);
    }

    [Fact]
    public async Task Each_executed_step_reports_started_then_finished_with_its_outcome()
    {
        // The live grid renders from these reports alone — it never polls the
        // step store — so the Started/Finished pair and the outcome carried on
        // Finished are a contract, not an implementation detail.
        var (engine, _, _) = Build();
        var job = MakeJob();
        var seen = new List<EngineProgress>();

        await engine.RunAsync(job, new[]
        {
            Step(MigrationStepKind.ListCopy, "list-a",
                _ => Task.FromResult(StepOutcome.Ok("copiés=412", """{"copied":412,"failed":0}"""))),
            Step(MigrationStepKind.ListCopy, "list-b",
                _ => Task.FromResult(StepOutcome.Fail("429 Too Many Requests"))),
        }, new Progress<EngineProgress>(seen.Add), null, default);

        await Task.Delay(50);

        var a = seen.Where(p => p.StepKey == "list-a").ToList();
        a.Select(p => p.Phase).Should().Equal(StepPhase.Started, StepPhase.Finished);
        a[1].State.Should().Be(MigrationStepState.Completed);
        a[1].Summary.Should().Be("copiés=412");
        a[1].CountsJson.Should().Contain("412");
        a[1].Duration.Should().NotBeNull();

        var b = seen.Where(p => p.StepKey == "list-b").ToList();
        b.Select(p => p.Phase).Should().Equal(StepPhase.Started, StepPhase.Finished);
        b[1].State.Should().Be(MigrationStepState.Failed);
        b[1].Error.Should().Be("429 Too Many Requests");
    }

    [Fact]
    public async Task Percent_complete_counts_a_finished_step_as_done()
    {
        var (engine, _, _) = Build();
        var job = MakeJob();
        var seen = new List<EngineProgress>();

        await engine.RunAsync(job,
            [Ok(MigrationStepKind.ListCopy, "only")],
            new Progress<EngineProgress>(seen.Add), null, default);

        await Task.Delay(50);

        seen.Single(p => p.Phase == StepPhase.Started).PercentComplete.Should().Be(0);
        seen.Single(p => p.Phase == StepPhase.Finished).PercentComplete.Should().Be(1);
    }

    [Fact]
    public async Task Progress_reports_flag_resumed_steps()
    {
        var (engine, _, _) = Build();
        var job = MakeJob();
        await engine.RunAsync(job, [Ok(MigrationStepKind.ListCopy, "list-a")], null, null, default);

        var seen = new List<EngineProgress>();
        await engine.RunAsync(job, new[]
        {
            Ok(MigrationStepKind.ListCopy, "list-a"),
            Ok(MigrationStepKind.ListCopy, "list-b"),
        }, new Progress<EngineProgress>(seen.Add), null, default);

        // Progress<T> marshals through the sync context; give it a beat.
        await Task.Delay(50);

        seen.Should().Contain(p => p.Kind == MigrationStepKind.ListCopy && p.Resumed);
        seen.Should().Contain(p => !p.Resumed);
    }
}
