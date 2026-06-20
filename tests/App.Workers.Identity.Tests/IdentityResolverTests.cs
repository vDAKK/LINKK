using LINKK.Application.Jobs;
using LINKK.Domain;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace LINKK.Workers.Identity.Tests;

public class IdentityResolverTests
{
    private static IdentityResolver Make(IJobStore store, ISharePointPrincipalEnsurer ensurer) =>
        new(store, ensurer, NullLogger<IdentityResolver>.Instance);

    [Fact]
    public async Task Mapping_hit_wins_and_skips_ensurer()
    {
        var jobId = Guid.NewGuid();
        var store = Substitute.For<IJobStore>();
        var ensurer = Substitute.For<ISharePointPrincipalEnsurer>();
        store.FindMappingAsync(jobId, MappingType.User, "alice@src.com", Arg.Any<CancellationToken>())
            .Returns(new Mapping
            {
                Id = Guid.NewGuid(), JobId = jobId, Type = MappingType.User,
                SourceKey = "alice@src.com", TargetKey = "i:0#.f|membership|alice@tgt.com",
                Status = MappingStatus.Resolved,
            });

        var r = await Make(store, ensurer).ResolveAsync(jobId, T.Conn("tgt.com"), MappingType.User, "alice@src.com", default);

        r.TargetLogin.Should().Be("i:0#.f|membership|alice@tgt.com");
        r.Method.Should().Be(ResolutionMethod.Mapping);
        await ensurer.DidNotReceive().EnsureAsync(Arg.Any<TenantConnection>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task EnsureUser_fallback_resolves_and_persists()
    {
        var jobId = Guid.NewGuid();
        var store = Substitute.For<IJobStore>();
        var ensurer = Substitute.For<ISharePointPrincipalEnsurer>();
        store.FindMappingAsync(jobId, MappingType.User, "i:0#.f|membership|bob@src.com", Arg.Any<CancellationToken>())
            .Returns((Mapping?)null);
        ensurer.EnsureAsync(Arg.Any<TenantConnection>(), "bob@src.com", Arg.Any<CancellationToken>())
            .Returns("i:0#.f|membership|bob@tgt.com");

        var r = await Make(store, ensurer).ResolveAsync(jobId, T.Conn("tgt.com"), MappingType.User, "i:0#.f|membership|bob@src.com", default);

        r.Method.Should().Be(ResolutionMethod.EnsureUser);
        r.TargetLogin.Should().Be("i:0#.f|membership|bob@tgt.com");
        await store.Received(1).SaveMappingAsync(
            Arg.Is<Mapping>(m => m.Status == MappingStatus.Resolved && m.TargetKey == "i:0#.f|membership|bob@tgt.com"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Unresolved_when_no_mapping_and_ensurer_returns_null()
    {
        var jobId = Guid.NewGuid();
        var store = Substitute.For<IJobStore>();
        var ensurer = Substitute.For<ISharePointPrincipalEnsurer>();
        store.FindMappingAsync(jobId, MappingType.User, "ghost@src.com", Arg.Any<CancellationToken>()).Returns((Mapping?)null);
        ensurer.EnsureAsync(Arg.Any<TenantConnection>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((string?)null);

        var r = await Make(store, ensurer).ResolveAsync(jobId, T.Conn("tgt.com"), MappingType.User, "ghost@src.com", default);

        r.Method.Should().Be(ResolutionMethod.None);
        r.TargetLogin.Should().BeNull();
    }

    [Fact]
    public async Task Graph_hit_used_between_mapping_and_ensurer_and_persists()
    {
        var jobId = Guid.NewGuid();
        var store = Substitute.For<IJobStore>();
        var ensurer = Substitute.For<ISharePointPrincipalEnsurer>();
        var graph = Substitute.For<IGraphPrincipalGateway>();
        store.FindMappingAsync(jobId, MappingType.User, "carol@src.com", Arg.Any<CancellationToken>()).Returns((Mapping?)null);
        graph.FindUserAsync(Arg.Any<TenantConnection>(), "carol@src.com", Arg.Any<CancellationToken>())
            .Returns(new GraphPrincipalMatch("oid", "carol@tgt.com", "Carol", false, "i:0#.f|membership|carol@tgt.com"));

        var sut = new IdentityResolver(store, ensurer, NullLogger<IdentityResolver>.Instance, graph);
        var r = await sut.ResolveAsync(jobId, T.Conn("tgt.com"), MappingType.User, "carol@src.com", default);

        r.Method.Should().Be(ResolutionMethod.Graph);
        r.TargetLogin.Should().Be("i:0#.f|membership|carol@tgt.com");
        await ensurer.DidNotReceive().EnsureAsync(Arg.Any<TenantConnection>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await store.Received(1).SaveMappingAsync(Arg.Is<Mapping>(m => m.Status == MappingStatus.Resolved), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Null_gateway_skips_graph_and_uses_ensurer()
    {
        var jobId = Guid.NewGuid();
        var store = Substitute.For<IJobStore>();
        var ensurer = Substitute.For<ISharePointPrincipalEnsurer>();
        store.FindMappingAsync(jobId, MappingType.User, "dan@src.com", Arg.Any<CancellationToken>()).Returns((Mapping?)null);
        ensurer.EnsureAsync(Arg.Any<TenantConnection>(), "dan@src.com", Arg.Any<CancellationToken>())
            .Returns("i:0#.f|membership|dan@tgt.com");

        var sut = new IdentityResolver(store, ensurer, NullLogger<IdentityResolver>.Instance, graph: null);
        var r = await sut.ResolveAsync(jobId, T.Conn("tgt.com"), MappingType.User, "dan@src.com", default);

        r.Method.Should().Be(ResolutionMethod.EnsureUser);
    }

    [Fact]
    public async Task Group_kind_routes_to_FindGroup()
    {
        var jobId = Guid.NewGuid();
        var store = Substitute.For<IJobStore>();
        var ensurer = Substitute.For<ISharePointPrincipalEnsurer>();
        var graph = Substitute.For<IGraphPrincipalGateway>();
        store.FindMappingAsync(jobId, MappingType.Group, "Marketing Owners", Arg.Any<CancellationToken>()).Returns((Mapping?)null);
        graph.FindGroupAsync(Arg.Any<TenantConnection>(), "Marketing Owners", Arg.Any<CancellationToken>())
            .Returns(new GraphPrincipalMatch("gid", "", "Marketing Owners", true, "c:0t.c|tenant|gid"));

        var sut = new IdentityResolver(store, ensurer, NullLogger<IdentityResolver>.Instance, graph);
        var r = await sut.ResolveAsync(jobId, T.Conn("tgt.com"), MappingType.Group, "Marketing Owners", default);

        r.IsGroup.Should().BeTrue();
        r.TargetLogin.Should().Be("c:0t.c|tenant|gid");
        await graph.Received(1).FindGroupAsync(Arg.Any<TenantConnection>(), "Marketing Owners", Arg.Any<CancellationToken>());
        await graph.DidNotReceive().FindUserAsync(Arg.Any<TenantConnection>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }
}
