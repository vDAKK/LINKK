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
