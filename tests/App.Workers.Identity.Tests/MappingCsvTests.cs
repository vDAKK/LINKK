using LINKK.Application.Jobs;
using LINKK.Domain;
using LINKK.Infrastructure.SharePoint;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace LINKK.Workers.Identity.Tests;

public class MappingCsvTests
{
    private static MappingService Make(IJobStore store) =>
        new(store, Substitute.For<IPnPContextProvider>(),
            Substitute.For<IIdentityResolver>(), NullLogger<MappingService>.Instance);

    [Fact]
    public async Task Export_then_import_round_trips_rows()
    {
        var jobId = Guid.NewGuid();
        var store = Substitute.For<IJobStore>();
        var rows = new List<Mapping>
        {
            new() { Id = Guid.NewGuid(), JobId = jobId, Type = MappingType.User, SourceKey = "alice@src.com",
                    TargetKey = "i:0#.f|membership|alice@tgt.com", Status = MappingStatus.Resolved, Note = "Alice" },
            new() { Id = Guid.NewGuid(), JobId = jobId, Type = MappingType.Group, SourceKey = "Marketing",
                    Status = MappingStatus.Unresolved, Note = "Marketing Owners" },
        };
        store.GetMappingsAsync(jobId, null, Arg.Any<CancellationToken>()).Returns(rows);

        var csv = await Make(store).ExportCsvAsync(jobId, default);

        csv.Should().Contain("alice@src.com");
        csv.Should().Contain("Marketing");
        csv.Split('\n').Length.Should().BeGreaterThan(2); // header + 2 rows
    }

    [Fact]
    public async Task Import_upserts_and_marks_filled_rows_manual()
    {
        var jobId = Guid.NewGuid();
        var store = Substitute.For<IJobStore>();
        store.FindMappingAsync(jobId, Arg.Any<MappingType>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((Mapping?)null);
        var csv = "Type,SourceKey,SourceDisplay,TargetKey,Status\n" +
                  "User,bob@src.com,Bob,i:0#.f|membership|bob@tgt.com,Manual\n" +
                  "GARBAGE LINE\n";

        var result = await Make(store).ImportCsvAsync(jobId, csv, default);

        result.Imported.Should().Be(1);
        result.Skipped.Should().Be(1);
        await store.Received(1).SaveMappingAsync(
            Arg.Is<Mapping>(m => m.SourceKey == "bob@src.com" && m.Status == MappingStatus.Manual
                                 && m.TargetKey == "i:0#.f|membership|bob@tgt.com"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AutoResolve_routes_users_and_groups_through_resolver()
    {
        var jobId = Guid.NewGuid();
        var job = new Job
        {
            Id = jobId, Name = "j", Options = new JobOptions(),
            Source = T.Conn("src.com"), Target = T.Conn("tgt.com"),
        };
        var store = Substitute.For<IJobStore>();
        var resolver = Substitute.For<IIdentityResolver>();
        store.GetMappingsAsync(jobId, null, Arg.Any<CancellationToken>()).Returns(new List<Mapping>
        {
            new() { Id = Guid.NewGuid(), JobId = jobId, Type = MappingType.User, SourceKey = "u@src.com", Status = MappingStatus.Unresolved },
            new() { Id = Guid.NewGuid(), JobId = jobId, Type = MappingType.Group, SourceKey = "Grp", Status = MappingStatus.Unresolved },
        });
        resolver.ResolveAsync(jobId, job.Target, MappingType.User, "u@src.com", Arg.Any<CancellationToken>())
            .Returns(new PrincipalResolution("i:0#.f|membership|u@tgt.com", ResolutionMethod.EnsureUser, false));
        resolver.ResolveAsync(jobId, job.Target, MappingType.Group, "Grp", Arg.Any<CancellationToken>())
            .Returns(new PrincipalResolution("c:0t.c|tenant|gid", ResolutionMethod.Graph, true));

        var svc = new MappingService(store, Substitute.For<IPnPContextProvider>(), resolver, NullLogger<MappingService>.Instance);
        var resolved = await svc.AutoResolveAsync(job, default);

        resolved.Should().Be(2);
        await resolver.Received(1).ResolveAsync(jobId, job.Target, MappingType.Group, "Grp", Arg.Any<CancellationToken>());
    }
}
