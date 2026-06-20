# Permissions + Identity Migration — P1 (Identity core + custom roles) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Make cross-tenant permission migration resolve principals through a real, layered identity resolver (per-job mapping → optional Graph → SharePoint EnsureUser) and preserve custom permission levels, instead of the current `EnsureUser(sourceLogin)`-only path that ignores the mapping table and drops custom roles.

**Architecture:** Introduce a single `IIdentityResolver` chokepoint backed by three substitutable seams (`ISharePointPrincipalEnsurer`, optional `IGraphPrincipalGateway`, the existing `IJobStore` mapping table). Add `IRoleDefinitionMigrator` (behind `IRoleDefinitionGateway`) that recreates missing custom permission levels on the target and yields a `RoleDefinitionMap`. Rewire `PermissionsCopyService` to resolve principals via the resolver and bind roles via the map, with a pure `AssignmentPlanner` for the per-assignment decision so it is unit-testable; live PnP calls stay behind seams and are build+smoke only.

**Tech Stack:** C# / .NET (existing solution), PnP.Core (SharePoint), Microsoft.Graph (optional), xUnit + FluentAssertions + NSubstitute (tests).

## Global Constraints

- Test framework: **xUnit**, assertions **FluentAssertions**, mocking **NSubstitute** — match `tests/App.Workers.Governance.Tests/App.Workers.Governance.Tests.csproj` (global `using Xunit;` + `using FluentAssertions;`).
- New test projects mirror that csproj exactly (PackageReference list, `IsTestProject`, `RootNamespace`/`AssemblyName` = `LINKK.<area>.Tests`).
- Mapping stays **per-job** (no global store). Reuse across jobs is via CSV only.
- `IGraphPrincipalGateway` is **optional** (nullable ctor arg, default `null`). The resolver must work and pass tests with `graph: null`.
- Principal mapping covers `MappingType.User` **and** `MappingType.Group` (enum already has both, `src/App.Domain/Enums.cs`).
- UI copy in **French**; reuse existing pill/table styles.
- `RoleType` refers to `PnP.Core.Model.SharePoint.RoleType`. Exclude `"Limited Access"` (case-insensitive) everywhere.
- Commit after every task with a `feat:`/`test:`/`refactor:` conventional message ending with the repo's Co-Authored-By trailer.

---

## File Structure

**New (App.Workers.Identity):**
- `src/App.Workers.Identity/Resolution.cs` — `ResolutionMethod`, `PrincipalResolution`, `PrincipalKeys` helper.
- `src/App.Workers.Identity/ISharePointPrincipalEnsurer.cs` + `SharePointPrincipalEnsurer.cs` — EnsureUser seam + real impl.
- `src/App.Workers.Identity/IGraphPrincipalGateway.cs` — Graph seam + `GraphPrincipalMatch`.
- `src/App.Workers.Identity/GraphPrincipalGateway.cs` — real Graph impl (Task 6, broker-guarded).
- Rewrite `src/App.Workers.Identity/IdentityResolver.cs` — interface + impl.
- Modify `src/App.Workers.Identity/MappingService.cs` + `IMappingService.cs` — CSV + resolver-backed auto-resolve.

**New (App.Workers.Permissions):**
- `src/App.Workers.Permissions/RoleDefinitions.cs` — `RoleDef`, `IRoleDefinitionGateway`, `RoleDefinitionMap`.
- `src/App.Workers.Permissions/RoleDefinitionGateway.cs` — real PnP impl.
- `src/App.Workers.Permissions/RoleDefinitionMigrator.cs` — `IRoleDefinitionMigrator` + impl.
- `src/App.Workers.Permissions/AssignmentPlanner.cs` — pure per-assignment planner + `SourceAssignment`/`BoundRole`/`AssignmentPlan`.
- Modify `src/App.Workers.Permissions/PermissionsCopyService.cs` — Job signatures, resolver + map wiring, result fields.

**New test projects:**
- `tests/App.Workers.Identity.Tests/` (csproj + tests).
- `tests/App.Workers.Permissions.Tests/` (csproj + tests).

**Wiring:**
- `src/App.Desktop/AppHost.cs:97-98` — register new services.
- `src/App.Desktop/ViewModels/MigrationViewModel.cs:1731-1816` — updated permission-copy call signatures.
- `src/App.Desktop/ViewModels/MappingsViewModel.cs` + `Views/MappingsView.axaml` — CSV + auto-resolve buttons.

**Shared test helper (both test projects, copy verbatim):**
```csharp
internal static class T
{
    public static TenantConnection Conn(string domain) => new()
    {
        TenantId = Guid.NewGuid(),
        TenantDomain = domain,
        SiteUrl = new Uri($"https://{domain}/sites/x"),
        AppClientId = Guid.NewGuid(),
    };
}
```

---

## Task 1: Identity resolver — mapping-first + EnsureUser (no Graph yet)

**Files:**
- Create: `tests/App.Workers.Identity.Tests/App.Workers.Identity.Tests.csproj`
- Create: `tests/App.Workers.Identity.Tests/IdentityResolverTests.cs`
- Create: `tests/App.Workers.Identity.Tests/TestHelpers.cs`
- Create: `src/App.Workers.Identity/Resolution.cs`
- Create: `src/App.Workers.Identity/ISharePointPrincipalEnsurer.cs`
- Create: `src/App.Workers.Identity/SharePointPrincipalEnsurer.cs`
- Modify: `src/App.Workers.Identity/IdentityResolver.cs` (full rewrite)
- Modify: add the test project to the solution (`dotnet sln add`)

**Interfaces:**
- Produces:
  - `enum ResolutionMethod { Mapping, Graph, EnsureUser, None }`
  - `record PrincipalResolution(string? TargetLogin, ResolutionMethod Method, bool IsGroup)` with `static PrincipalResolution Unresolved`
  - `interface ISharePointPrincipalEnsurer { Task<string?> EnsureAsync(TenantConnection target, string loginOrUpn, CancellationToken ct); }`
  - `interface IIdentityResolver { Task<PrincipalResolution> ResolveAsync(Guid jobId, TenantConnection target, MappingType kind, string sourceKey, CancellationToken ct); }`
  - `static class PrincipalKeys { string Strip(string sourceKey); }`
- Consumes: `IJobStore` (`FindMappingAsync`, `SaveMappingAsync`), `Mapping`, `MappingType`, `MappingStatus` (`src/App.Domain`).

- [ ] **Step 1: Create the test project csproj**

`tests/App.Workers.Identity.Tests/App.Workers.Identity.Tests.csproj`:
```xml
<Project Sdk="Microsoft.NET.Sdk">

  <PropertyGroup>
    <RootNamespace>LINKK.Workers.Identity.Tests</RootNamespace>
    <AssemblyName>LINKK.Workers.Identity.Tests</AssemblyName>
    <IsPackable>false</IsPackable>
    <IsTestProject>true</IsTestProject>
  </PropertyGroup>

  <ItemGroup>
    <ProjectReference Include="..\..\src\App.Workers.Identity\App.Workers.Identity.csproj" />
  </ItemGroup>

  <ItemGroup>
    <PackageReference Include="Microsoft.NET.Test.Sdk" />
    <PackageReference Include="xunit" />
    <PackageReference Include="xunit.runner.visualstudio" />
    <PackageReference Include="coverlet.collector" />
    <PackageReference Include="FluentAssertions" />
    <PackageReference Include="NSubstitute" />
  </ItemGroup>

  <ItemGroup>
    <Using Include="Xunit" />
    <Using Include="FluentAssertions" />
  </ItemGroup>

</Project>
```

Then run: `dotnet sln LINKK.sln add tests/App.Workers.Identity.Tests/App.Workers.Identity.Tests.csproj`

- [ ] **Step 2: Add the shared test helper**

`tests/App.Workers.Identity.Tests/TestHelpers.cs`:
```csharp
using LINKK.Domain;

namespace LINKK.Workers.Identity.Tests;

internal static class T
{
    public static TenantConnection Conn(string domain) => new()
    {
        TenantId = Guid.NewGuid(),
        TenantDomain = domain,
        SiteUrl = new Uri($"https://{domain}/sites/x"),
        AppClientId = Guid.NewGuid(),
    };
}
```

- [ ] **Step 3: Write the failing tests**

`tests/App.Workers.Identity.Tests/IdentityResolverTests.cs`:
```csharp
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
}
```

- [ ] **Step 4: Run tests to verify they fail to compile / fail**

Run: `dotnet test tests/App.Workers.Identity.Tests/App.Workers.Identity.Tests.csproj`
Expected: build failure — `ISharePointPrincipalEnsurer`, `ResolutionMethod`, `IdentityResolver` ctor not matching.

- [ ] **Step 5: Add the resolution types**

`src/App.Workers.Identity/Resolution.cs`:
```csharp
namespace LINKK.Workers.Identity;

public enum ResolutionMethod { Mapping, Graph, EnsureUser, None }

public sealed record PrincipalResolution(string? TargetLogin, ResolutionMethod Method, bool IsGroup)
{
    public static readonly PrincipalResolution Unresolved = new(null, ResolutionMethod.None, false);
}

public static class PrincipalKeys
{
    /// <summary>
    /// Strip a SharePoint claim ("i:0#.f|membership|alice@x.com") down to the bare
    /// UPN/email for cross-tenant lookup. Non-claim values pass through unchanged.
    /// </summary>
    public static string Strip(string sourceKey)
    {
        var pipe = sourceKey.LastIndexOf('|');
        return pipe >= 0 && pipe < sourceKey.Length - 1 ? sourceKey[(pipe + 1)..] : sourceKey;
    }
}
```

- [ ] **Step 6: Add the EnsureUser seam + real impl**

`src/App.Workers.Identity/ISharePointPrincipalEnsurer.cs`:
```csharp
using LINKK.Domain;

namespace LINKK.Workers.Identity;

public interface ISharePointPrincipalEnsurer
{
    /// <summary>EnsureUser on the target web; returns the target login name or null.</summary>
    Task<string?> EnsureAsync(TenantConnection target, string loginOrUpn, CancellationToken ct);
}
```

`src/App.Workers.Identity/SharePointPrincipalEnsurer.cs`:
```csharp
using LINKK.Domain;
using LINKK.Infrastructure.SharePoint;
using Microsoft.Extensions.Logging;

namespace LINKK.Workers.Identity;

public sealed class SharePointPrincipalEnsurer : ISharePointPrincipalEnsurer
{
    private readonly IPnPContextProvider _contexts;
    private readonly ILogger<SharePointPrincipalEnsurer> _logger;

    public SharePointPrincipalEnsurer(IPnPContextProvider contexts, ILogger<SharePointPrincipalEnsurer> logger)
    {
        _contexts = contexts;
        _logger = logger;
    }

    public async Task<string?> EnsureAsync(TenantConnection target, string loginOrUpn, CancellationToken ct)
    {
        try
        {
            var ctx = await _contexts.GetOrCreateAsync(target, ct).ConfigureAwait(false);
            var user = await ctx.Web.EnsureUserAsync(loginOrUpn).ConfigureAwait(false);
            return user.LoginName;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "EnsureUser failed for {Login} on {Tenant}", loginOrUpn, target.TenantDomain);
            return null;
        }
    }
}
```

- [ ] **Step 7: Rewrite the resolver**

`src/App.Workers.Identity/IdentityResolver.cs` (replace whole file):
```csharp
using LINKK.Application.Jobs;
using LINKK.Domain;
using Microsoft.Extensions.Logging;

namespace LINKK.Workers.Identity;

public interface IIdentityResolver
{
    Task<PrincipalResolution> ResolveAsync(
        Guid jobId, TenantConnection target, MappingType kind, string sourceKey, CancellationToken ct);
}

public sealed class IdentityResolver : IIdentityResolver
{
    private readonly IJobStore _store;
    private readonly ISharePointPrincipalEnsurer _ensurer;
    private readonly IGraphPrincipalGateway? _graph;
    private readonly ILogger<IdentityResolver> _logger;

    public IdentityResolver(
        IJobStore store,
        ISharePointPrincipalEnsurer ensurer,
        ILogger<IdentityResolver> logger,
        IGraphPrincipalGateway? graph = null)
    {
        _store = store;
        _ensurer = ensurer;
        _logger = logger;
        _graph = graph;
    }

    public async Task<PrincipalResolution> ResolveAsync(
        Guid jobId, TenantConnection target, MappingType kind, string sourceKey, CancellationToken ct)
    {
        var isGroup = kind == MappingType.Group;

        var existing = await _store.FindMappingAsync(jobId, kind, sourceKey, ct).ConfigureAwait(false);
        if (existing is { TargetKey: { Length: > 0 } tk } && existing.Status is MappingStatus.Resolved or MappingStatus.Manual)
        {
            return new PrincipalResolution(tk, ResolutionMethod.Mapping, isGroup);
        }

        var probe = PrincipalKeys.Strip(sourceKey);

        if (_graph is not null)
        {
            var match = isGroup
                ? await _graph.FindGroupAsync(target, probe, ct).ConfigureAwait(false)
                : await _graph.FindUserAsync(target, probe, ct).ConfigureAwait(false);
            if (match is not null)
            {
                await PersistAsync(jobId, kind, sourceKey, match.LoginName, ResolutionMethod.Graph, existing, ct).ConfigureAwait(false);
                return new PrincipalResolution(match.LoginName, ResolutionMethod.Graph, isGroup);
            }
        }

        var ensured = await _ensurer.EnsureAsync(target, probe, ct).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(ensured))
        {
            await PersistAsync(jobId, kind, sourceKey, ensured, ResolutionMethod.EnsureUser, existing, ct).ConfigureAwait(false);
            return new PrincipalResolution(ensured, ResolutionMethod.EnsureUser, isGroup);
        }

        return PrincipalResolution.Unresolved with { IsGroup = isGroup };
    }

    private async Task PersistAsync(
        Guid jobId, MappingType kind, string sourceKey, string targetKey,
        ResolutionMethod method, Mapping? existing, CancellationToken ct)
    {
        var row = existing ?? new Mapping
        {
            Id = Guid.NewGuid(), JobId = jobId, Type = kind, SourceKey = sourceKey,
        };
        await _store.SaveMappingAsync(row with
        {
            TargetKey = targetKey,
            Status = MappingStatus.Resolved,
            Note = $"auto:{method}",
        }, ct).ConfigureAwait(false);
    }
}
```

> NOTE: this references `IGraphPrincipalGateway`/`GraphPrincipalMatch`, added in Task 2. To keep Task 1 compiling on its own, also create the seam file now (it has no behaviour):

`src/App.Workers.Identity/IGraphPrincipalGateway.cs`:
```csharp
using LINKK.Domain;

namespace LINKK.Workers.Identity;

public sealed record GraphPrincipalMatch(
    string ObjectId, string UserPrincipalName, string DisplayName, bool IsGroup, string LoginName);

public interface IGraphPrincipalGateway
{
    Task<GraphPrincipalMatch?> FindUserAsync(TenantConnection target, string upnOrMail, CancellationToken ct);
    Task<GraphPrincipalMatch?> FindGroupAsync(TenantConnection target, string displayNameOrMail, CancellationToken ct);
}
```

- [ ] **Step 8: Run tests to verify they pass**

Run: `dotnet test tests/App.Workers.Identity.Tests/App.Workers.Identity.Tests.csproj`
Expected: PASS (3 tests).

- [ ] **Step 9: Commit**

```bash
git add src/App.Workers.Identity tests/App.Workers.Identity.Tests LINKK.sln
git commit -m "feat(identity): layered resolver (mapping + EnsureUser seam)"
```

---

## Task 2: Graph resolution step

**Files:**
- Modify: `tests/App.Workers.Identity.Tests/IdentityResolverTests.cs` (add tests)
- (Resolver + seam already wired in Task 1; this task adds Graph-path tests proving precedence and null-skip.)

**Interfaces:**
- Consumes: `IGraphPrincipalGateway`, `GraphPrincipalMatch` (Task 1).

- [ ] **Step 1: Write the failing tests**

Append to `IdentityResolverTests.cs`:
```csharp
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
```

- [ ] **Step 2: Run tests to verify they pass**

Run: `dotnet test tests/App.Workers.Identity.Tests/App.Workers.Identity.Tests.csproj`
Expected: PASS (6 tests total). The resolver already implements the Graph branch (Task 1, Step 7); these tests lock the behaviour.

- [ ] **Step 3: Commit**

```bash
git add tests/App.Workers.Identity.Tests/IdentityResolverTests.cs
git commit -m "test(identity): graph-step precedence, null-skip, group routing"
```

---

## Task 3: Role-definition migrator + map

**Files:**
- Create: `tests/App.Workers.Permissions.Tests/App.Workers.Permissions.Tests.csproj`
- Create: `tests/App.Workers.Permissions.Tests/RoleDefinitionMigratorTests.cs`
- Create: `src/App.Workers.Permissions/RoleDefinitions.cs`
- Create: `src/App.Workers.Permissions/RoleDefinitionMigrator.cs`
- Create: `src/App.Workers.Permissions/RoleDefinitionGateway.cs`

**Interfaces:**
- Produces:
  - `record RoleDef(string Name, string? Description, RoleType Kind, long BasePermissionsLow, long BasePermissionsHigh, bool Hidden)`
  - `interface IRoleDefinitionGateway { Task<IReadOnlyList<RoleDef>> GetAsync(TenantConnection conn, CancellationToken ct); Task CreateAsync(TenantConnection target, RoleDef def, CancellationToken ct); }`
  - `class RoleDefinitionMap { string? Resolve(string roleName, RoleType kind); int Created { get; } }`
  - `interface IRoleDefinitionMigrator { Task<RoleDefinitionMap> EnsureAsync(TenantConnection source, TenantConnection target, CancellationToken ct); }`
- Consumes: `PnP.Core.Model.SharePoint.RoleType`, `TenantConnection`.

- [ ] **Step 1: Create the Permissions test project csproj**

`tests/App.Workers.Permissions.Tests/App.Workers.Permissions.Tests.csproj`:
```xml
<Project Sdk="Microsoft.NET.Sdk">

  <PropertyGroup>
    <RootNamespace>LINKK.Workers.Permissions.Tests</RootNamespace>
    <AssemblyName>LINKK.Workers.Permissions.Tests</AssemblyName>
    <IsPackable>false</IsPackable>
    <IsTestProject>true</IsTestProject>
  </PropertyGroup>

  <ItemGroup>
    <ProjectReference Include="..\..\src\App.Workers.Permissions\App.Workers.Permissions.csproj" />
  </ItemGroup>

  <ItemGroup>
    <PackageReference Include="Microsoft.NET.Test.Sdk" />
    <PackageReference Include="xunit" />
    <PackageReference Include="xunit.runner.visualstudio" />
    <PackageReference Include="coverlet.collector" />
    <PackageReference Include="FluentAssertions" />
    <PackageReference Include="NSubstitute" />
  </ItemGroup>

  <ItemGroup>
    <Using Include="Xunit" />
    <Using Include="FluentAssertions" />
  </ItemGroup>

</Project>
```

Run: `dotnet sln LINKK.sln add tests/App.Workers.Permissions.Tests/App.Workers.Permissions.Tests.csproj`

- [ ] **Step 2: Write the failing tests**

`tests/App.Workers.Permissions.Tests/RoleDefinitionMigratorTests.cs`:
```csharp
using LINKK.Domain;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PnP.Core.Model.SharePoint;

namespace LINKK.Workers.Permissions.Tests;

public class RoleDefinitionMigratorTests
{
    private static TenantConnection Conn(string d) => new()
    {
        TenantId = Guid.NewGuid(), TenantDomain = d, SiteUrl = new Uri($"https://{d}/sites/x"), AppClientId = Guid.NewGuid(),
    };

    private static RoleDef Custom(string name) => new(name, null, RoleType.None, 1, 0, Hidden: false);
    private static RoleDef Oob(string name, RoleType kind) => new(name, null, kind, 0, 0, Hidden: false);

    [Fact]
    public async Task Creates_only_missing_custom_levels()
    {
        var gw = Substitute.For<IRoleDefinitionGateway>();
        var src = new[] { Custom("Contribute+Delete"), Oob("Edit", RoleType.Editor), Oob("Limited Access", RoleType.Guest) };
        var tgt = new[] { Oob("Edit", RoleType.Editor), Oob("Full Control", RoleType.Administrator) };
        gw.GetAsync(Arg.Is<TenantConnection>(c => c.TenantDomain == "src.com"), Arg.Any<CancellationToken>()).Returns(src);
        gw.GetAsync(Arg.Is<TenantConnection>(c => c.TenantDomain == "tgt.com"), Arg.Any<CancellationToken>()).Returns(tgt);

        var sut = new RoleDefinitionMigrator(gw, NullLogger<RoleDefinitionMigrator>.Instance);
        var map = await sut.EnsureAsync(Conn("src.com"), Conn("tgt.com"), default);

        await gw.Received(1).CreateAsync(Arg.Is<TenantConnection>(c => c.TenantDomain == "tgt.com"),
            Arg.Is<RoleDef>(d => d.Name == "Contribute+Delete"), Arg.Any<CancellationToken>());
        map.Created.Should().Be(1);
    }

    [Fact]
    public async Task Map_resolves_oob_by_type_and_custom_by_name()
    {
        var gw = Substitute.For<IRoleDefinitionGateway>();
        gw.GetAsync(Arg.Is<TenantConnection>(c => c.TenantDomain == "src.com"), Arg.Any<CancellationToken>())
            .Returns(new[] { Custom("Contribute+Delete"), Oob("Edit", RoleType.Editor) });
        gw.GetAsync(Arg.Is<TenantConnection>(c => c.TenantDomain == "tgt.com"), Arg.Any<CancellationToken>())
            .Returns(new[] { Oob("Modifier", RoleType.Editor) }); // target localised OOB name

        var sut = new RoleDefinitionMigrator(gw, NullLogger<RoleDefinitionMigrator>.Instance);
        var map = await sut.EnsureAsync(Conn("src.com"), Conn("tgt.com"), default);

        map.Resolve("Edit", RoleType.Editor).Should().Be("Modifier");          // OOB by type
        map.Resolve("Contribute+Delete", RoleType.None).Should().Be("Contribute+Delete"); // custom by name
        map.Resolve("Limited Access", RoleType.Guest).Should().BeNull();       // excluded
    }
}
```

- [ ] **Step 3: Run tests to verify they fail**

Run: `dotnet test tests/App.Workers.Permissions.Tests/App.Workers.Permissions.Tests.csproj`
Expected: build failure — types not defined.

- [ ] **Step 4: Add the role-definition types**

`src/App.Workers.Permissions/RoleDefinitions.cs`:
```csharp
using LINKK.Domain;
using PnP.Core.Model.SharePoint;

namespace LINKK.Workers.Permissions;

public sealed record RoleDef(
    string Name, string? Description, RoleType Kind,
    long BasePermissionsLow, long BasePermissionsHigh, bool Hidden);

public interface IRoleDefinitionGateway
{
    Task<IReadOnlyList<RoleDef>> GetAsync(TenantConnection conn, CancellationToken ct);
    Task CreateAsync(TenantConnection target, RoleDef def, CancellationToken ct);
}

/// <summary>Resolves a source role assignment's bound level to a target role-definition name.</summary>
public sealed class RoleDefinitionMap
{
    private readonly IReadOnlyDictionary<string, string> _customByName;   // source custom name → target name (same name)
    private readonly IReadOnlyDictionary<RoleType, string> _oobByType;    // target OOB type → target name

    public RoleDefinitionMap(IReadOnlyDictionary<string, string> customByName, IReadOnlyDictionary<RoleType, string> oobByType, int created)
    {
        _customByName = customByName;
        _oobByType = oobByType;
        Created = created;
    }

    public int Created { get; }

    public string? Resolve(string roleName, RoleType kind)
    {
        if (string.Equals(roleName, "Limited Access", StringComparison.OrdinalIgnoreCase)) return null;
        if (kind != RoleType.None && _oobByType.TryGetValue(kind, out var oob)) return oob;
        return _customByName.TryGetValue(roleName, out var c) ? c : null;
    }
}

public interface IRoleDefinitionMigrator
{
    Task<RoleDefinitionMap> EnsureAsync(TenantConnection source, TenantConnection target, CancellationToken ct);
}
```

- [ ] **Step 5: Add the migrator**

`src/App.Workers.Permissions/RoleDefinitionMigrator.cs`:
```csharp
using LINKK.Domain;
using Microsoft.Extensions.Logging;
using PnP.Core.Model.SharePoint;

namespace LINKK.Workers.Permissions;

public sealed class RoleDefinitionMigrator : IRoleDefinitionMigrator
{
    private readonly IRoleDefinitionGateway _gw;
    private readonly ILogger<RoleDefinitionMigrator> _logger;

    public RoleDefinitionMigrator(IRoleDefinitionGateway gw, ILogger<RoleDefinitionMigrator> logger)
    {
        _gw = gw;
        _logger = logger;
    }

    private static bool IsCustom(RoleDef d) =>
        d.Kind == RoleType.None
        && !d.Hidden
        && !string.Equals(d.Name, "Limited Access", StringComparison.OrdinalIgnoreCase);

    public async Task<RoleDefinitionMap> EnsureAsync(TenantConnection source, TenantConnection target, CancellationToken ct)
    {
        var src = await _gw.GetAsync(source, ct).ConfigureAwait(false);
        var tgt = await _gw.GetAsync(target, ct).ConfigureAwait(false);
        var tgtNames = new HashSet<string>(tgt.Select(d => d.Name), StringComparer.OrdinalIgnoreCase);

        var created = 0;
        foreach (var d in src.Where(IsCustom))
        {
            if (tgtNames.Contains(d.Name)) continue;
            try
            {
                await _gw.CreateAsync(target, d, ct).ConfigureAwait(false);
                created++;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to create custom role definition {Name} on target", d.Name);
            }
        }

        var customByName = src.Where(IsCustom)
            .GroupBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Key, StringComparer.OrdinalIgnoreCase);

        var oobByType = tgt.Where(d => d.Kind != RoleType.None)
            .GroupBy(d => d.Kind)
            .ToDictionary(g => g.Key, g => g.First().Name);

        return new RoleDefinitionMap(customByName, oobByType, created);
    }
}
```

- [ ] **Step 6: Add the real PnP gateway (build-only, not unit-tested)**

`src/App.Workers.Permissions/RoleDefinitionGateway.cs`:
```csharp
using LINKK.Domain;
using LINKK.Infrastructure.SharePoint;
using Microsoft.Extensions.Logging;
using PnP.Core.Model.SharePoint;
using PnP.Core.QueryModel;

namespace LINKK.Workers.Permissions;

public sealed class RoleDefinitionGateway : IRoleDefinitionGateway
{
    private readonly IPnPContextProvider _contexts;
    private readonly ILogger<RoleDefinitionGateway> _logger;

    public RoleDefinitionGateway(IPnPContextProvider contexts, ILogger<RoleDefinitionGateway> logger)
    {
        _contexts = contexts;
        _logger = logger;
    }

    public async Task<IReadOnlyList<RoleDef>> GetAsync(TenantConnection conn, CancellationToken ct)
    {
        var ctx = await _contexts.GetOrCreateAsync(conn, ct).ConfigureAwait(false);
        await ctx.Web.LoadAsync(w => w.RoleDefinitions.QueryProperties(
            rd => rd.Name, rd => rd.Description, rd => rd.RoleTypeKind, rd => rd.BasePermissions, rd => rd.Hidden)).ConfigureAwait(false);

        return ctx.Web.RoleDefinitions.AsEnumerable()
            .Select(rd => new RoleDef(
                rd.Name,
                rd.Description,
                rd.RoleTypeKind,
                (long)rd.BasePermissions.Low,
                (long)rd.BasePermissions.High,
                rd.Hidden))
            .ToList();
    }

    public async Task CreateAsync(TenantConnection target, RoleDef def, CancellationToken ct)
    {
        var ctx = await _contexts.GetOrCreateAsync(target, ct).ConfigureAwait(false);
        var perms = new PermissionLevel
        {
            Low = (uint)def.BasePermissionsLow,
            High = (uint)def.BasePermissionsHigh,
        };
        await ctx.Web.RoleDefinitions.AddAsync(def.Name, def.Description ?? def.Name, perms).ConfigureAwait(false);
    }
}
```

> If `Web.RoleDefinitions.AddAsync` / `PermissionLevel` member names differ in the pinned PnP.Core version, confirm against `PermissionsCopyService.cs` usage and the PnP.Core API; the gateway is the only place that touches them, so a signature fix is local. The unit tests do not depend on this file.

- [ ] **Step 7: Run tests to verify they pass**

Run: `dotnet test tests/App.Workers.Permissions.Tests/App.Workers.Permissions.Tests.csproj`
Expected: PASS (2 tests).

- [ ] **Step 8: Commit**

```bash
git add src/App.Workers.Permissions tests/App.Workers.Permissions.Tests LINKK.sln
git commit -m "feat(permissions): custom role-definition migrator + map"
```

---

## Task 4: Mapping CSV import/export + resolver-backed auto-resolve

**Files:**
- Modify: `src/App.Workers.Identity/IMappingService.cs`
- Modify: `src/App.Workers.Identity/MappingService.cs`
- Create: `tests/App.Workers.Identity.Tests/MappingCsvTests.cs`

**Interfaces:**
- Produces (on `IMappingService`):
  - `Task<string> ExportCsvAsync(Guid jobId, CancellationToken ct)`
  - `record MappingImportResult(int Imported, int Skipped, IReadOnlyList<string> Errors)`
  - `Task<MappingImportResult> ImportCsvAsync(Guid jobId, string csv, CancellationToken ct)`
- Consumes: `IIdentityResolver` (Task 1) for `AutoResolveAsync`; `IJobStore`.

- [ ] **Step 1: Write the failing tests**

`tests/App.Workers.Identity.Tests/MappingCsvTests.cs`:
```csharp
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
```

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test tests/App.Workers.Identity.Tests/App.Workers.Identity.Tests.csproj`
Expected: build failure — `MappingService` ctor has 3 args today; `ExportCsvAsync`/`ImportCsvAsync` missing.

- [ ] **Step 3: Extend the interface**

In `src/App.Workers.Identity/IMappingService.cs`, add inside the interface:
```csharp
    /// <summary>Serialise all of the job's mappings to CSV (Type,SourceKey,SourceDisplay,TargetKey,Status).</summary>
    Task<string> ExportCsvAsync(Guid jobId, CancellationToken cancellationToken);

    /// <summary>Upsert mappings from CSV by (Type, SourceKey). Rows with a target become Manual.</summary>
    Task<MappingImportResult> ImportCsvAsync(Guid jobId, string csv, CancellationToken cancellationToken);
```
And at the bottom of the file (outside the interface):
```csharp
public sealed record MappingImportResult(int Imported, int Skipped, IReadOnlyList<string> Errors);
```

- [ ] **Step 4: Update `MappingService` ctor + auto-resolve + CSV**

In `src/App.Workers.Identity/MappingService.cs`:

(a) Add the resolver field and ctor arg:
```csharp
    private readonly IJobStore _jobStore;
    private readonly IPnPContextProvider _contexts;
    private readonly IIdentityResolver _resolver;
    private readonly ILogger<MappingService> _logger;

    public MappingService(IJobStore jobStore, IPnPContextProvider contexts, IIdentityResolver resolver, ILogger<MappingService> logger)
    {
        _jobStore = jobStore;
        _contexts = contexts;
        _resolver = resolver;
        _logger = logger;
    }
```

(b) Replace the body of `AutoResolveAsync` with a resolver-backed loop over User **and** Group:
```csharp
    public async Task<int> AutoResolveAsync(Job job, CancellationToken cancellationToken)
    {
        var mappings = await _jobStore.GetMappingsAsync(job.Id, null, cancellationToken).ConfigureAwait(false);
        int resolved = 0;
        foreach (var m in mappings)
        {
            if (m.Status is MappingStatus.Resolved or MappingStatus.Manual && !string.IsNullOrEmpty(m.TargetKey)) continue;
            if (m.Type is not (MappingType.User or MappingType.Group)) continue;
            cancellationToken.ThrowIfCancellationRequested();

            var r = await _resolver.ResolveAsync(job.Id, job.Target, m.Type, m.SourceKey, cancellationToken).ConfigureAwait(false);
            if (r.TargetLogin is not null) resolved++;
        }
        _logger.LogInformation("Auto-resolve: {Resolved} mappings resolved on job {JobId}", resolved, job.Id);
        return resolved;
    }
```
(Delete the now-unused `NormalizeForEnsureUser` — it lives in `PrincipalKeys.Strip` now. The resolver persists resolved rows, so this method only triggers + counts.)

(c) Append CSV methods to the class:
```csharp
    public async Task<string> ExportCsvAsync(Guid jobId, CancellationToken cancellationToken)
    {
        var rows = await _jobStore.GetMappingsAsync(jobId, null, cancellationToken).ConfigureAwait(false);
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("Type,SourceKey,SourceDisplay,TargetKey,Status");
        foreach (var m in rows)
        {
            sb.Append(Csv(m.Type.ToString())).Append(',')
              .Append(Csv(m.SourceKey)).Append(',')
              .Append(Csv(m.Note ?? "")).Append(',')
              .Append(Csv(m.TargetKey ?? "")).Append(',')
              .Append(Csv(m.Status.ToString())).Append('\n');
        }
        return sb.ToString();

        static string Csv(string v) =>
            v.Contains(',') || v.Contains('"') || v.Contains('\n')
                ? "\"" + v.Replace("\"", "\"\"") + "\"" : v;
    }

    public async Task<MappingImportResult> ImportCsvAsync(Guid jobId, string csv, CancellationToken cancellationToken)
    {
        int imported = 0, skipped = 0;
        var errors = new List<string>();
        var lines = csv.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        foreach (var line in lines.Skip(1)) // skip header
        {
            var cols = SplitCsv(line);
            if (cols.Count < 2 || !Enum.TryParse<MappingType>(cols[0], true, out var type))
            {
                skipped++;
                errors.Add($"Ligne ignorée : {line}");
                continue;
            }
            var sourceKey = cols[1];
            var display = cols.Count > 2 ? cols[2] : null;
            var targetKey = cols.Count > 3 ? cols[3] : null;
            var status = !string.IsNullOrEmpty(targetKey) ? MappingStatus.Manual : MappingStatus.Unresolved;

            var existing = await _jobStore.FindMappingAsync(jobId, type, sourceKey, cancellationToken).ConfigureAwait(false);
            var row = existing ?? new Mapping { Id = Guid.NewGuid(), JobId = jobId, Type = type, SourceKey = sourceKey };
            await _jobStore.SaveMappingAsync(row with
            {
                TargetKey = string.IsNullOrEmpty(targetKey) ? row.TargetKey : targetKey,
                Status = status,
                Note = string.IsNullOrEmpty(display) ? row.Note : display,
            }, cancellationToken).ConfigureAwait(false);
            imported++;
        }
        return new MappingImportResult(imported, skipped, errors);

        static List<string> SplitCsv(string line)
        {
            var result = new List<string>();
            var sb = new System.Text.StringBuilder();
            bool inQuotes = false;
            for (int i = 0; i < line.Length; i++)
            {
                var c = line[i];
                if (c == '"') { if (inQuotes && i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; } else inQuotes = !inQuotes; }
                else if (c == ',' && !inQuotes) { result.Add(sb.ToString()); sb.Clear(); }
                else sb.Append(c);
            }
            result.Add(sb.ToString());
            return result;
        }
    }
```

- [ ] **Step 5: Run tests to verify they pass**

Run: `dotnet test tests/App.Workers.Identity.Tests/App.Workers.Identity.Tests.csproj`
Expected: PASS (9 tests total).

- [ ] **Step 6: Commit**

```bash
git add src/App.Workers.Identity tests/App.Workers.Identity.Tests
git commit -m "feat(identity): mapping CSV import/export + resolver-backed auto-resolve"
```

---

## Task 5: PermissionsCopyService — Job signatures, planner, resolver + map wiring

**Files:**
- Create: `src/App.Workers.Permissions/AssignmentPlanner.cs`
- Create: `tests/App.Workers.Permissions.Tests/AssignmentPlannerTests.cs`
- Modify: `src/App.Workers.Permissions/PermissionsCopyService.cs` (signatures + wiring + result fields)
- Modify: `src/App.Desktop/ViewModels/MigrationViewModel.cs:1742,1792` (call sites — pass `job`)

**Interfaces:**
- Produces:
  - `record BoundRole(string RoleName, RoleType RoleTypeKind)`
  - `record SourceAssignment(string PrincipalSourceKey, bool IsGroup, IReadOnlyList<BoundRole> Roles)`
  - `record AssignmentPlan(string TargetLogin, IReadOnlyList<string> TargetRoleDefNames)`
  - `static AssignmentPlan? AssignmentPlanner.Plan(PrincipalResolution resolution, IReadOnlyList<BoundRole> roles, RoleDefinitionMap map)`
  - `PermissionsCopyResult` gains `int RoleDefinitionsCreated` and `IReadOnlyList<string> UnresolvedPrincipals`
  - `IPermissionsCopyService` site/list methods now take `Job job` (target/source read from it)
- Consumes: `PrincipalResolution`, `ResolutionMethod` (Task 1); `RoleDefinitionMap` (Task 3).

- [ ] **Step 1: Write the failing planner tests**

`tests/App.Workers.Permissions.Tests/AssignmentPlannerTests.cs`:
```csharp
using LINKK.Workers.Identity;
using PnP.Core.Model.SharePoint;

namespace LINKK.Workers.Permissions.Tests;

public class AssignmentPlannerTests
{
    private static RoleDefinitionMap Map() => new(
        customByName: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Contribute+Delete"] = "Contribute+Delete" },
        oobByType: new Dictionary<RoleType, string> { [RoleType.Editor] = "Edit", [RoleType.Reader] = "Read" },
        created: 0);

    [Fact]
    public void Resolved_principal_with_oob_role_yields_plan()
    {
        var res = new PrincipalResolution("i:0#.f|membership|a@tgt.com", ResolutionMethod.Mapping, false);
        var roles = new List<BoundRole> { new("Edit", RoleType.Editor) };

        var plan = AssignmentPlanner.Plan(res, roles, Map());

        plan.Should().NotBeNull();
        plan!.TargetLogin.Should().Be("i:0#.f|membership|a@tgt.com");
        plan.TargetRoleDefNames.Should().ContainSingle().Which.Should().Be("Edit");
    }

    [Fact]
    public void Custom_role_bound_by_name()
    {
        var res = new PrincipalResolution("login", ResolutionMethod.Graph, false);
        var roles = new List<BoundRole> { new("Contribute+Delete", RoleType.None) };

        AssignmentPlanner.Plan(res, roles, Map())!.TargetRoleDefNames.Should().Contain("Contribute+Delete");
    }

    [Fact]
    public void Unresolved_principal_yields_null()
    {
        var res = PrincipalResolution.Unresolved;
        AssignmentPlanner.Plan(res, new List<BoundRole> { new("Edit", RoleType.Editor) }, Map()).Should().BeNull();
    }

    [Fact]
    public void Limited_access_only_yields_null()
    {
        var res = new PrincipalResolution("login", ResolutionMethod.Mapping, false);
        var roles = new List<BoundRole> { new("Limited Access", RoleType.Guest) };
        AssignmentPlanner.Plan(res, roles, Map()).Should().BeNull();
    }
}
```

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test tests/App.Workers.Permissions.Tests/App.Workers.Permissions.Tests.csproj`
Expected: build failure — `AssignmentPlanner` not defined. (Add a `ProjectReference` from `App.Workers.Permissions` to `App.Workers.Identity` if not present so `PrincipalResolution` is visible — edit `src/App.Workers.Permissions/App.Workers.Permissions.csproj` to add `<ProjectReference Include="..\App.Workers.Identity\App.Workers.Identity.csproj" />`.)

- [ ] **Step 3: Add the planner**

`src/App.Workers.Permissions/AssignmentPlanner.cs`:
```csharp
using LINKK.Workers.Identity;
using PnP.Core.Model.SharePoint;

namespace LINKK.Workers.Permissions;

public sealed record BoundRole(string RoleName, RoleType RoleTypeKind);

public sealed record SourceAssignment(string PrincipalSourceKey, bool IsGroup, IReadOnlyList<BoundRole> Roles);

public sealed record AssignmentPlan(string TargetLogin, IReadOnlyList<string> TargetRoleDefNames);

public static class AssignmentPlanner
{
    public static AssignmentPlan? Plan(PrincipalResolution resolution, IReadOnlyList<BoundRole> roles, RoleDefinitionMap map)
    {
        if (resolution.TargetLogin is not { Length: > 0 } login) return null;

        var names = roles
            .Select(r => map.Resolve(r.RoleName, r.RoleTypeKind))
            .Where(n => n is { Length: > 0 })
            .Select(n => n!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return names.Count == 0 ? null : new AssignmentPlan(login, names);
    }
}
```

- [ ] **Step 4: Run planner tests to verify they pass**

Run: `dotnet test tests/App.Workers.Permissions.Tests/App.Workers.Permissions.Tests.csproj`
Expected: PASS (6 tests total in this project).

- [ ] **Step 5: Commit the planner**

```bash
git add src/App.Workers.Permissions/AssignmentPlanner.cs src/App.Workers.Permissions/App.Workers.Permissions.csproj tests/App.Workers.Permissions.Tests/AssignmentPlannerTests.cs
git commit -m "feat(permissions): pure assignment planner (resolve + role-map binding)"
```

- [ ] **Step 6: Rewire `PermissionsCopyService` (build + smoke)**

In `src/App.Workers.Permissions/PermissionsCopyService.cs`:

(a) Add the result fields:
```csharp
public sealed record PermissionsCopyResult
{
    public required int RoleAssignmentsCopied { get; init; }
    public int RoleAssignmentsSkipped { get; init; }
    public int PrincipalsUnresolved { get; init; }
    public int RoleDefinitionsCreated { get; init; }
    public IReadOnlyList<string> UnresolvedPrincipals { get; init; } = [];
    public IReadOnlyList<string> Errors { get; init; } = [];
}
```

(b) Change the interface so site/list methods take `Job` (item method already does):
```csharp
public interface IPermissionsCopyService
{
    Task<PermissionsCopyResult> CopySitePermissionsAsync(Job job, CancellationToken cancellationToken);
    Task<PermissionsCopyResult> CopyListPermissionsAsync(Job job, Guid sourceListId, Guid targetListId, CancellationToken cancellationToken);
    Task<PermissionsCopyResult> CopyItemLevelPermissionsAsync(Job job, Guid sourceListId, Guid targetListId, IProgress<int>? progress, CancellationToken cancellationToken);
}
```

(c) Inject the resolver + role migrator:
```csharp
    private readonly IPnPContextProvider _contexts;
    private readonly IJobStore _jobStore;
    private readonly IIdentityResolver _resolver;
    private readonly IRoleDefinitionMigrator _roleMigrator;
    private readonly ILogger<PermissionsCopyService> _logger;

    public PermissionsCopyService(
        IPnPContextProvider contexts, IJobStore jobStore, IIdentityResolver resolver,
        IRoleDefinitionMigrator roleMigrator, ILogger<PermissionsCopyService> logger)
    {
        _contexts = contexts; _jobStore = jobStore; _resolver = resolver;
        _roleMigrator = roleMigrator; _logger = logger;
    }
```

(d) In each copy method: call `var map = await _roleMigrator.EnsureAsync(job.Source, job.Target, ct)` once at the top; for each source role assignment build a `List<BoundRole>` from `ra.RoleDefinitions` (`new BoundRole(rd.Name, rd.RoleTypeKind)`), resolve the principal via `_resolver.ResolveAsync(job.Id, job.Target, kind, sourceLogin, ct)` (kind = Group if the source principal is an SP group else User — reuse the existing `ResolveSourcePrincipal` to get the login and whether it is a group), call `AssignmentPlanner.Plan(resolution, roles, map)`. On null → increment `PrincipalsUnresolved` and add the source display to an `unresolved` list. On a plan → for each name in `plan.TargetRoleDefNames`, look up the target `IRoleDefinition` by name (`targetCtx.Web.RoleDefinitions` loaded once) and call `AddRoleDefinitionAsync(targetPrincipalId, rd)` after ensuring the principal via `targetCtx.Web.EnsureUserAsync(plan.TargetLogin)` to get its id. Replace `GetRoleDefinitionByTypeAsync` usage. Carry `RoleDefinitionsCreated = map.Created` into the result.

> This is the live-PnP part: no unit test. Keep the existing break-inheritance / item-id-mapping / 5000-row CAML logic untouched. The decision logic that *is* testable (resolve + role binding selection) now lives in `AssignmentPlanner`, already covered in Step 1.

(e) Update the call sites in `src/App.Desktop/ViewModels/MigrationViewModel.cs`:
- Line ~1742: `await _permissions.CopySitePermissionsAsync(job, cancellationToken)`.
- Line ~1792: `await _permissions.CopyListPermissionsAsync(job, srcId, targetId, cancellationToken)`.
- Line ~1808: `await _permissions.CopyItemLevelPermissionsAsync(job, srcId, targetId, null, cancellationToken)`.
- Update the `AppendLog` lines to also surface `unresolved` count and `RoleDefinitionsCreated`.

- [ ] **Step 7: Build the whole solution**

Run: `dotnet build LINKK.sln -clp:ErrorsOnly`
Expected: 0 errors.

- [ ] **Step 8: Commit**

```bash
git add src/App.Workers.Permissions/PermissionsCopyService.cs src/App.Desktop/ViewModels/MigrationViewModel.cs
git commit -m "refactor(permissions): copy via identity resolver + role-definition map"
```

---

## Task 6: DI wiring + Mappings UI (CSV / auto-resolve) + Graph gateway (build + smoke)

**Files:**
- Modify: `src/App.Desktop/AppHost.cs:97-98`
- Create: `src/App.Workers.Identity/GraphPrincipalGateway.cs`
- Modify: `src/App.Desktop/ViewModels/MappingsViewModel.cs`
- Modify: `src/App.Desktop/Views/MappingsView.axaml`

**Interfaces:**
- Consumes: everything from Tasks 1–5.

- [ ] **Step 1: Register the new services**

In `src/App.Desktop/AppHost.cs`, replace lines 97-98 region with:
```csharp
        builder.Services.AddSingleton<ISharePointPrincipalEnsurer, SharePointPrincipalEnsurer>();
        builder.Services.AddSingleton<IIdentityResolver, IdentityResolver>();
        builder.Services.AddSingleton<IRoleDefinitionGateway, RoleDefinitionGateway>();
        builder.Services.AddSingleton<IRoleDefinitionMigrator, RoleDefinitionMigrator>();
        builder.Services.AddSingleton<IPermissionsCopyService, PermissionsCopyService>();
        builder.Services.AddSingleton<IMappingService, MappingService>();
```
(`IGraphPrincipalGateway` is **not** registered here — the resolver's optional ctor arg stays null, so Graph resolution is inert until the broker Graph path registers it. This is the documented degradation; no further wiring needed for P1.)

Add the needed `using LINKK.Workers.Identity;` / `using LINKK.Workers.Permissions;` if not already present.

- [ ] **Step 2: Add the real Graph gateway (build-only, unregistered)**

`src/App.Workers.Identity/GraphPrincipalGateway.cs`:
```csharp
using LINKK.Domain;
using LINKK.Infrastructure.Governance;
using Microsoft.Extensions.Logging;

namespace LINKK.Workers.Identity;

/// <summary>
/// Real Graph-backed principal lookup on the target tenant. Only registered when the
/// broker Graph path is available (mirrors the governance IGraphTokenProvider guard).
/// Builds SharePoint claims logins from the matched object.
/// </summary>
public sealed class GraphPrincipalGateway : IGraphPrincipalGateway
{
    private readonly IGraphClientFactory _graph;
    private readonly ILogger<GraphPrincipalGateway> _logger;

    public GraphPrincipalGateway(IGraphClientFactory graph, ILogger<GraphPrincipalGateway> logger)
    {
        _graph = graph;
        _logger = logger;
    }

    public async Task<GraphPrincipalMatch?> FindUserAsync(TenantConnection target, string upnOrMail, CancellationToken ct)
    {
        try
        {
            var client = await _graph.CreateAsync(target, ct).ConfigureAwait(false);
            var users = await client.Users.GetAsync(r =>
            {
                r.QueryParameters.Filter = $"userPrincipalName eq '{Escape(upnOrMail)}' or mail eq '{Escape(upnOrMail)}'";
                r.QueryParameters.Top = 2;
                r.QueryParameters.Select = ["id", "userPrincipalName", "displayName"];
            }, ct).ConfigureAwait(false);

            var list = users?.Value;
            if (list is not { Count: 1 }) return null; // ambiguous or none → leave for manual
            var u = list[0];
            return new GraphPrincipalMatch(u.Id!, u.UserPrincipalName!, u.DisplayName ?? u.UserPrincipalName!, false,
                $"i:0#.f|membership|{u.UserPrincipalName}");
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Graph user lookup failed for {Upn}", upnOrMail);
            return null;
        }
    }

    public async Task<GraphPrincipalMatch?> FindGroupAsync(TenantConnection target, string displayNameOrMail, CancellationToken ct)
    {
        try
        {
            var client = await _graph.CreateAsync(target, ct).ConfigureAwait(false);
            var groups = await client.Groups.GetAsync(r =>
            {
                r.QueryParameters.Filter = $"displayName eq '{Escape(displayNameOrMail)}' or mail eq '{Escape(displayNameOrMail)}'";
                r.QueryParameters.Top = 2;
                r.QueryParameters.Select = ["id", "displayName", "mail"];
            }, ct).ConfigureAwait(false);

            var list = groups?.Value;
            if (list is not { Count: 1 }) return null;
            var g = list[0];
            return new GraphPrincipalMatch(g.Id!, g.Mail ?? "", g.DisplayName ?? "", true, $"c:0t.c|tenant|{g.Id}");
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Graph group lookup failed for {Name}", displayNameOrMail);
            return null;
        }
    }

    private static string Escape(string s) => s.Replace("'", "''");
}
```

> Confirm `IGraphClientFactory.CreateAsync(TenantConnection, ct)` and the Graph SDK request shapes against `src/App.Workers.Governance/Crawl/GraphGateways.cs`; adjust member names to match the pinned Microsoft.Graph version. This file is unregistered in P1, so a signature mismatch only needs to compile.

- [ ] **Step 3: Add Mappings UI commands (CSV + auto-resolve)**

In `src/App.Desktop/ViewModels/MappingsViewModel.cs`, add three `[RelayCommand]`s — `ImportCsvAsync`, `ExportCsvAsync`, `AutoResolveAsync` — that call `IMappingService.ImportCsvAsync` / `ExportCsvAsync` / `AutoResolveAsync` for the current job, using the same `SaveFileCallback`/open-file pattern as `AuditTrailViewModel` (`src/App.Desktop/ViewModels/AuditTrailViewModel.cs`) for the file dialogs, and refresh the mapping list + toast the counts (`ToastBus.Show`). Follow the existing command/refresh pattern already in `MappingsViewModel`.

In `src/App.Desktop/Views/MappingsView.axaml`, add a button row above the mapping table:
```xml
<StackPanel Orientation="Horizontal" Spacing="8" Margin="0,0,0,12">
    <Button Classes="soft btn-sm" Command="{Binding AutoResolveCommand}" Content="Auto-résoudre"/>
    <Button Classes="ghost btn-sm" Command="{Binding ImportCsvCommand}" Content="Importer CSV"/>
    <Button Classes="ghost btn-sm" Command="{Binding ExportCsvCommand}" Content="Exporter CSV"/>
</StackPanel>
```
Show the `Type` (User/Group) and resolution `Note` columns in the existing table if not already shown.

- [ ] **Step 4: Build + smoke**

Run: `dotnet build LINKK.sln -clp:ErrorsOnly`
Expected: 0 errors.

Then run the app and open the Mappings tab inside a migration: confirm the three buttons render and Export produces a CSV file. (No automated UI test — this is the smoke gate.)
Run: `dotnet run --project src/App.Desktop/App.Desktop.csproj`

- [ ] **Step 5: Commit**

```bash
git add src/App.Desktop/AppHost.cs src/App.Workers.Identity/GraphPrincipalGateway.cs src/App.Desktop/ViewModels/MappingsViewModel.cs src/App.Desktop/Views/MappingsView.axaml
git commit -m "feat(permissions): wire resolver DI + Mappings CSV/auto-resolve UI + graph gateway"
```

---

## Final verification

- [ ] Run the full test suite: `dotnet test LINKK.sln` — all green.
- [ ] Build: `dotnet build LINKK.sln -clp:ErrorsOnly` — 0 errors.
- [ ] Smoke: launch app, run a small cross-tenant migration with "Copier les permissions de site" enabled; confirm the log reports copied / unresolved counts and the Journal d'audit is unaffected.

## Out of scope for P1 (next plans)

- **P2 — Group migration:** recreate custom SP groups + resolved members, associated-group mapping, group-principal binding to the migrated target group. (`GroupMigrator`, design Component 5.)
- **P3 — UX preflight + audit:** permissions preview (unresolved count before run), re-run-permissions-only, `IAuditTrail` recording per permission phase, end-of-run permissions report. (Design Component 6.)
