using LINKK.Application.Jobs;
using LINKK.Domain;
using LINKK.Infrastructure.SharePoint;
using Microsoft.Extensions.Logging;
using PnP.Core.Model.SharePoint;
using PnP.Core.QueryModel;

namespace LINKK.Workers.Identity;

public sealed class MappingService : IMappingService
{
    private readonly IJobStore _jobStore;
    private readonly IPnPContextProvider _contexts;
    private readonly ILogger<MappingService> _logger;

    public MappingService(IJobStore jobStore, IPnPContextProvider contexts, ILogger<MappingService> logger)
    {
        _jobStore = jobStore;
        _contexts = contexts;
        _logger = logger;
    }

    public async Task<int> ScanListPrincipalsAsync(Job job, Guid sourceListId, CancellationToken cancellationToken)
    {
        var sourceCtx = await _contexts.GetOrCreateAsync(job.Source, cancellationToken).ConfigureAwait(false);

        var list = await sourceCtx.Web.Lists.GetByIdAsync(
            sourceListId,
            l => l.Title,
            l => l.Fields.QueryProperties(f => f.InternalName, f => f.FieldTypeKind, f => f.Hidden, f => f.ReadOnlyField)).ConfigureAwait(false);

        var userFields = list.Fields.AsEnumerable()
            .Where(f => f.FieldTypeKind == FieldType.User)
            .Select(f => f.InternalName)
            .ToList();

        if (userFields.Count == 0)
        {
            _logger.LogInformation("No User fields on list '{Title}'", list.Title);
            return 0;
        }

        await list.LoadItemsByCamlQueryAsync("<View Scope='RecursiveAll'><RowLimit>5000</RowLimit></View>").ConfigureAwait(false);

        var unique = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in list.Items.AsEnumerable())
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var fieldName in userFields)
            {
                var raw = item[fieldName];
                ExtractPrincipals(raw, unique);
            }
        }

        // Also scan site Owners/Members/Visitors of the source so the user can pre-map them.
        try
        {
            await sourceCtx.Web.LoadAsync(w => w.AssociatedOwnerGroup, w => w.AssociatedMemberGroup, w => w.AssociatedVisitorGroup).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not load associated groups for source web");
        }

        int created = 0;
        foreach (var (key, label) in unique)
        {
            var existing = await _jobStore.FindMappingAsync(job.Id, MappingType.User, key, cancellationToken).ConfigureAwait(false);
            if (existing is not null)
            {
                continue;
            }
            await _jobStore.SaveMappingAsync(new Mapping
            {
                Id = Guid.NewGuid(),
                JobId = job.Id,
                Type = MappingType.User,
                SourceKey = key,
                Status = MappingStatus.Unresolved,
                Note = label,
            }, cancellationToken).ConfigureAwait(false);
            created++;
        }

        _logger.LogInformation("Principal scan: {Created} new principals on job {JobId}", created, job.Id);
        return created;
    }

    public async Task<int> AutoResolveAsync(Job job, CancellationToken cancellationToken)
    {
        var targetCtx = await _contexts.GetOrCreateAsync(job.Target, cancellationToken).ConfigureAwait(false);
        var mappings = await _jobStore.GetMappingsAsync(job.Id, MappingType.User, cancellationToken).ConfigureAwait(false);
        int resolved = 0;

        foreach (var m in mappings)
        {
            if (m.Status == MappingStatus.Resolved && !string.IsNullOrEmpty(m.TargetKey))
            {
                continue;
            }
            cancellationToken.ThrowIfCancellationRequested();

            // The source key may be UPN, email, or a "i:0#.f|membership|alice@..." claim.
            var probe = NormalizeForEnsureUser(m.SourceKey);
            try
            {
                var user = await targetCtx.Web.EnsureUserAsync(probe).ConfigureAwait(false);
                await _jobStore.SaveMappingAsync(m with
                {
                    TargetKey = user.LoginName,
                    Status = MappingStatus.Resolved,
                }, cancellationToken).ConfigureAwait(false);
                resolved++;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Auto-resolve failed for {Key}", m.SourceKey);
            }
        }

        _logger.LogInformation("Auto-resolve: {Resolved}/{Total} mappings resolved on job {JobId}", resolved, mappings.Count, job.Id);
        return resolved;
    }

    public Task<Mapping?> ResolveAsync(Guid jobId, MappingType type, string sourceKey, CancellationToken cancellationToken) =>
        _jobStore.FindMappingAsync(jobId, type, sourceKey, cancellationToken);

    public Task<IReadOnlyList<Mapping>> GetMappingsAsync(Guid jobId, MappingType? type, CancellationToken cancellationToken) =>
        _jobStore.GetMappingsAsync(jobId, type, cancellationToken);

    public async Task SetTargetAsync(Guid mappingId, string? targetKey, MappingStatus status, CancellationToken cancellationToken)
    {
        var existing = await _jobStore.GetMappingAsync(mappingId, cancellationToken).ConfigureAwait(false);
        if (existing is null)
        {
            return;
        }
        await _jobStore.SaveMappingAsync(existing with
        {
            TargetKey = targetKey,
            Status = status,
        }, cancellationToken).ConfigureAwait(false);
    }

    private static void ExtractPrincipals(object? value, IDictionary<string, string> into)
    {
        if (value is null)
        {
            return;
        }

        switch (value)
        {
            case IFieldUserValue u:
                AddUser(u, into);
                break;
            case IFieldValueCollection collection:
                foreach (var v in collection.Values)
                {
                    if (v is IFieldUserValue uu)
                    {
                        AddUser(uu, into);
                    }
                }
                break;
            case System.Collections.IEnumerable enumerable when value is not string:
                foreach (var v in enumerable)
                {
                    if (v is IFieldUserValue uu)
                    {
                        AddUser(uu, into);
                    }
                }
                break;
        }
    }

    private static void AddUser(IFieldUserValue u, IDictionary<string, string> into)
    {
        // PnP returns LookupValue (display) + LookupId (site user id) + a few claim-formatted variants.
        var key = u.Principal?.LoginName ?? u.LookupValue;
        if (string.IsNullOrEmpty(key))
        {
            return;
        }
        into[key] = u.LookupValue ?? key;
    }

    private static string NormalizeForEnsureUser(string sourceKey)
    {
        // Claim format like "i:0#.f|membership|alice@source.com" → strip to alice@source.com for cross-tenant lookup.
        var pipeIdx = sourceKey.LastIndexOf('|');
        return pipeIdx >= 0 && pipeIdx < sourceKey.Length - 1
            ? sourceKey[(pipeIdx + 1)..]
            : sourceKey;
    }
}
