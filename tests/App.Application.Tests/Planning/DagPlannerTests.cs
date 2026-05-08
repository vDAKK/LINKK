using LINKK.Application.Planning;
using LINKK.Domain;

namespace LINKK.Application.Tests.Planning;

public class DagPlannerTests
{
    private readonly DagPlanner _planner = new();

    [Fact]
    public void Empty_input_yields_empty_levels()
    {
        var result = _planner.ComputeExecutionLevels([]);
        result.Should().BeEmpty();
    }

    [Fact]
    public void Independent_artifacts_share_a_single_level()
    {
        var artifacts = new[]
        {
            CreateArtifact("a", ArtifactKind.SiteColumn),
            CreateArtifact("b", ArtifactKind.SiteColumn),
            CreateArtifact("c", ArtifactKind.SiteColumn),
        };

        var levels = _planner.ComputeExecutionLevels(artifacts);

        levels.Should().HaveCount(1);
        levels[0].Should().HaveCount(3);
    }

    [Fact]
    public void Linear_dependency_chain_produces_one_level_per_artifact()
    {
        var a = CreateArtifact("a", ArtifactKind.SiteColumn);
        var b = CreateArtifact("b", ArtifactKind.ContentType, dependsOn: [a.Id]);
        var c = CreateArtifact("c", ArtifactKind.List, dependsOn: [b.Id]);

        var levels = _planner.ComputeExecutionLevels([a, b, c]);

        levels.Should().HaveCount(3);
        levels[0].Single().Id.Should().Be(a.Id);
        levels[1].Single().Id.Should().Be(b.Id);
        levels[2].Single().Id.Should().Be(c.Id);
    }

    [Fact]
    public void Cycle_throws()
    {
        var aId = Guid.NewGuid();
        var bId = Guid.NewGuid();
        var a = CreateArtifact("a", ArtifactKind.SiteColumn, id: aId, dependsOn: [bId]);
        var b = CreateArtifact("b", ArtifactKind.ContentType, id: bId, dependsOn: [aId]);

        var act = () => _planner.ComputeExecutionLevels([a, b]);

        act.Should().Throw<InvalidOperationException>().WithMessage("*Cycle*");
    }

    private static Artifact CreateArtifact(
        string name,
        ArtifactKind kind,
        Guid? id = null,
        IReadOnlyList<Guid>? dependsOn = null)
    {
        var artifactId = id ?? Guid.NewGuid();
        return new Artifact
        {
            Id = artifactId,
            JobId = Guid.NewGuid(),
            Kind = kind,
            SourceId = name,
            SourcePath = $"/source/{name}",
            TargetPath = $"/target/{name}",
            IdempotencyKey = IdempotencyKey.Compute(Guid.Empty, name, Guid.Empty, kind, "test"),
            DependsOn = dependsOn ?? [],
        };
    }
}
