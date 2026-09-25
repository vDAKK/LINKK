using LINKK.Domain;
using LINKK.Workers.MigrationApi.ListCopy;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace LINKK.Workers.MigrationApi.Tests;

/// <summary>
/// Dependency ordering and per-list option layering.
///
/// Both are pure decisions taken before any SharePoint call, and both are
/// load-bearing: the order decides whether Lookup columns resolve, and the
/// layering decides what each list is actually copied with. The migration
/// engine now builds one step per list from the same two pieces, so a
/// regression here silently changes every run.
/// </summary>
public sealed class MultiListCopyServiceTests
{
    private static readonly Guid A = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid B = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid C = Guid.Parse("33333333-3333-3333-3333-333333333333");

    private static Job MakeJob() => new()
    {
        Id = Guid.NewGuid(),
        Name = "j",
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

    private static MultiListCopyService Build(params ListDependency[] deps)
    {
        var analyzer = Substitute.For<IListDependencyAnalyzer>();
        analyzer.AnalyzeAsync(Arg.Any<Job>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(deps.ToList());

        return new MultiListCopyService(
            Substitute.For<IListCopyService>(),
            analyzer,
            NullLogger<MultiListCopyService>.Instance);
    }

    [Fact]
    public async Task Dependencies_are_ordered_before_the_lists_that_need_them()
    {
        // B has a Lookup into A, C has one into B. Copying B before A would
        // leave B's Lookup column pointing at rows that don't exist yet.
        var svc = Build(
            new ListDependency(C, "Tâches", [B]),
            new ListDependency(B, "Sous-projets", [A]),
            new ListDependency(A, "Projets", []));

        var ordered = await svc.PreviewOrderAsync(MakeJob(), [A, B, C], default);

        ordered.Select(d => d.SourceListId).Should().Equal(A, B, C);
    }

    [Fact]
    public async Task Dependencies_outside_the_selection_are_treated_as_dep_free()
    {
        // A points at a list the user didn't select. That Lookup will come out
        // blank, which is expected — but it must not stall the ordering.
        var outside = Guid.NewGuid();
        var svc = Build(
            new ListDependency(A, "Projets", [outside]),
            new ListDependency(B, "Tâches", [A]));

        var ordered = await svc.PreviewOrderAsync(MakeJob(), [A, B], default);

        ordered.Select(d => d.SourceListId).Should().Equal(A, B);
    }

    [Fact]
    public async Task Independent_lists_all_survive_the_ordering()
    {
        var svc = Build(
            new ListDependency(A, "A", []),
            new ListDependency(B, "B", []),
            new ListDependency(C, "C", []));

        var ordered = await svc.PreviewOrderAsync(MakeJob(), [A, B, C], default);

        ordered.Should().HaveCount(3);
        ordered.Select(d => d.SourceListId).Should().BeEquivalentTo(new[] { A, B, C });
    }

    [Fact]
    public async Task A_circular_lookup_is_reported_rather_than_silently_dropped()
    {
        // Two lists with Lookups into each other can't be ordered. Dropping one
        // would copy it with a dangling column; the user has to know.
        var svc = Build(
            new ListDependency(A, "A", [B]),
            new ListDependency(B, "B", [A]));

        var act = () => svc.PreviewOrderAsync(MakeJob(), [A, B], default);

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("*Cycle*");
    }

    // ── Per-list option layering ────────────────────────────────────────────

    private static readonly ListCopyOptions Bulk = new()
    {
        CopyItems = true,
        MaxItems = 1000,
        OnConflict = ConflictPolicy.Skip,
        Mode = ListCopyMode.StructureAndContent,
    };

    [Fact]
    public void No_override_returns_the_bulk_options_untouched()
    {
        MultiListCopyService.ApplyOverride(Bulk, null).Should().BeSameAs(Bulk);
    }

    [Fact]
    public void An_override_only_replaces_the_fields_it_sets()
    {
        var result = MultiListCopyService.ApplyOverride(Bulk, new PerListOverride
        {
            TargetTitle = "Projets 2026",
            MaxItems = int.MaxValue,
        });

        result.OverrideTargetTitle.Should().Be("Projets 2026");
        result.MaxItems.Should().Be(int.MaxValue);

        // Untouched fields must still come from the bulk options.
        result.CopyItems.Should().BeTrue();
        result.OnConflict.Should().Be(ConflictPolicy.Skip);
        result.Mode.Should().Be(ListCopyMode.StructureAndContent);
    }

    [Fact]
    public void An_override_can_suppress_items_for_one_list_only()
    {
        var result = MultiListCopyService.ApplyOverride(Bulk, new PerListOverride { CopyItems = false });

        result.CopyItems.Should().BeFalse();
        Bulk.CopyItems.Should().BeTrue("the bulk options must not be mutated");
    }

    [Fact]
    public void Items_only_mode_carries_its_target_list_and_filter()
    {
        var targetList = Guid.NewGuid();
        var result = MultiListCopyService.ApplyOverride(Bulk, new PerListOverride
        {
            Mode = ListCopyMode.ItemsOnly,
            TargetListId = targetList,
            ItemIds = [4, 8, 15],
        });

        result.Mode.Should().Be(ListCopyMode.ItemsOnly);
        result.TargetListId.Should().Be(targetList);
        result.ItemIds.Should().Equal(4, 8, 15);
    }

    [Fact]
    public void Form_action_overrides_carry_the_app_and_environment_ids()
    {
        var result = MultiListCopyService.ApplyOverride(Bulk, new PerListOverride
        {
            FormAction = CustomFormAction.Migrate,
            SourceFormAppId = "app-1",
            SourceFormEnvironmentId = "env-src",
            TargetFormEnvironmentId = "env-tgt",
        });

        result.FormAction.Should().Be(CustomFormAction.Migrate);
        result.SourceFormAppId.Should().Be("app-1");
        result.SourceFormEnvironmentId.Should().Be("env-src");
        result.TargetFormEnvironmentId.Should().Be("env-tgt");
    }
}
