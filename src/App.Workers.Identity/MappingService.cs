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
    private readonly IIdentityResolver _resolver;
    private readonly ILogger<MappingService> _logger;

    public MappingService(IJobStore jobStore, IPnPContextProvider contexts, IIdentityResolver resolver, ILogger<MappingService> logger)
    {
        _jobStore = jobStore;
        _contexts = contexts;
        _resolver = resolver;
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

        // Pre-load source SiteUsers so we can resolve IFieldUserValue.LookupId →
        // LoginName ourselves. Touching IFieldUserValue.Principal directly throws
        // "Property Principal was not yet loaded" — same issue we already fixed in
        // ListCopyService. Resolve through the cached collection by Id instead.
        try
        {
            await sourceCtx.Web.LoadAsync(w => w.SiteUsers.QueryProperties(
                u => u.Id, u => u.LoginName, u => u.Mail, u => u.Title)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to pre-load source SiteUsers; principal scan will fall back to display names.");
        }

        await list.LoadItemsByCamlQueryAsync("<View Scope='RecursiveAll'><RowLimit>5000</RowLimit></View>").ConfigureAwait(false);

        var unique = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in list.Items.AsEnumerable())
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var fieldName in userFields)
            {
                var raw = item[fieldName];
                ExtractPrincipals(raw, unique, sourceCtx);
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

    private static void ExtractPrincipals(object? value, IDictionary<string, string> into, PnP.Core.Services.PnPContext sourceCtx)
    {
        if (value is null)
        {
            return;
        }

        switch (value)
        {
            case IFieldUserValue u:
                AddUser(u, into, sourceCtx);
                break;
            case IFieldValueCollection collection:
                foreach (var v in collection.Values)
                {
                    if (v is IFieldUserValue uu)
                    {
                        AddUser(uu, into, sourceCtx);
                    }
                }
                break;
            case System.Collections.IEnumerable enumerable when value is not string:
                foreach (var v in enumerable)
                {
                    if (v is IFieldUserValue uu)
                    {
                        AddUser(uu, into, sourceCtx);
                    }
                }
                break;
        }
    }

    private static void AddUser(IFieldUserValue u, IDictionary<string, string> into, PnP.Core.Services.PnPContext sourceCtx)
    {
        // PnP.Core 1.15 throws "property X was not yet loaded" on bare access to
        // LookupId / LookupValue / Principal for IFieldUserValue instances coming
        // from CAML-loaded items. Wrap each read so a single un-hydrated entry
        // doesn't blow up the whole pre-scan.
        int lookupId = TryRead(() => u.LookupId, 0);
        string? lookupValue = TryRead(() => u.LookupValue, null);

        string? key = null;
        if (lookupId > 0)
        {
            try
            {
                var su = sourceCtx.Web.SiteUsers.AsEnumerable().FirstOrDefault(x => x.Id == lookupId);
                if (su is not null)
                {
                    key = !string.IsNullOrEmpty(su.LoginName) ? su.LoginName : su.Mail;
                }
            }
            catch
            {
                // Fall through to LookupValue below.
            }
        }
        key ??= lookupValue;
        if (string.IsNullOrEmpty(key))
        {
            return;
        }
        into[key] = lookupValue ?? key;
    }

    private static T TryRead<T>(Func<T> get, T fallback)
    {
        try { return get(); } catch { return fallback; }
    }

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
}
