using System.Diagnostics;
using LINKK.Application.Jobs;
using LINKK.Domain;
using LINKK.Infrastructure.SharePoint;
using LINKK.Workers.Identity;
using Microsoft.Extensions.Logging;
using PnP.Core.Model.SharePoint;
using PnP.Core.QueryModel;

namespace LINKK.Workers.MigrationApi.ListCopy;

/// <summary>
/// Phase 2+ implementation: copies a single list/library between two PnPContexts using
/// direct PnP.Core operations. Maps simple fields by name, resolves User fields against
/// the job's Mapping table, copies Lookup fields by translating source item IDs through
/// the per-job item-id mapping, and preserves file versions when the option is set.
/// </summary>
public sealed class ListCopyService : IListCopyService
{
    /// <summary>Field types we know how to copy raw without principal/term mapping.</summary>
    private static readonly HashSet<FieldType> SimpleFieldTypes =
    [
        FieldType.Text, FieldType.Note, FieldType.Number, FieldType.Currency,
        FieldType.Boolean, FieldType.DateTime, FieldType.Choice, FieldType.MultiChoice,
        FieldType.URL, FieldType.Counter, FieldType.Integer, FieldType.GridChoice,
        FieldType.AllDayEvent, FieldType.CrossProjectLink, FieldType.Recurrence,
    ];

    private readonly IPnPContextProvider _contexts;
    private readonly IMappingService _mappings;
    private readonly IJobStore _jobStore;
    private readonly TargetSchemaProvisioner _schemaProvisioner;
    private readonly ILogger<ListCopyService> _logger;

    public ListCopyService(
        IPnPContextProvider contexts,
        IMappingService mappings,
        IJobStore jobStore,
        TargetSchemaProvisioner schemaProvisioner,
        ILogger<ListCopyService> logger)
    {
        _contexts = contexts;
        _mappings = mappings;
        _jobStore = jobStore;
        _schemaProvisioner = schemaProvisioner;
        _logger = logger;
    }

    public async Task<ListCopyResult> CopyListAsync(
        Job job,
        Guid sourceListId,
        ListCopyOptions options,
        IProgress<ListCopyProgress>? progress,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var sourceCtx = await _contexts.GetOrCreateAsync(job.Source, cancellationToken).ConfigureAwait(false);
        var targetCtx = await _contexts.GetOrCreateAsync(job.Target, cancellationToken).ConfigureAwait(false);

        progress?.Report(new ListCopyProgress { Phase = "Loading source schema", Processed = 0, Total = 0 });

        var sourceList = await sourceCtx.Web.Lists.GetByIdAsync(
            sourceListId,
            l => l.Title,
            l => l.TemplateType,
            l => l.ItemCount,
            l => l.RootFolder,
            l => l.Fields.QueryProperties(
                f => f.InternalName, f => f.Title, f => f.FieldTypeKind,
                f => f.Hidden, f => f.ReadOnlyField, f => f.SchemaXml,
                f => f.LookupList, f => f.LookupField,
                f => f.AllowMultipleValues, f => f.Choices)).ConfigureAwait(false);

        var targetTitle = options.OverrideTargetTitle ?? sourceList.Title;
        var totalItems = sourceList.ItemCount;
        var isLibrary = sourceList.TemplateType == ListTemplateType.DocumentLibrary;

        progress?.Report(new ListCopyProgress
        {
            Phase = "Creating target list",
            Processed = 0,
            Total = totalItems,
        });

        var targetList = await GetOrCreateTargetListAsync(targetCtx, targetTitle, sourceList.TemplateType, options, cancellationToken).ConfigureAwait(false);
        if (targetList is null)
        {
            return new ListCopyResult
            {
                ItemsCopied = 0,
                ItemsSkipped = totalItems,
                Duration = stopwatch.Elapsed,
            };
        }

        await targetList.LoadAsync(
            l => l.Id,
            l => l.Title,
            l => l.RootFolder,
            l => l.Fields.QueryProperties(f => f.InternalName, f => f.ReadOnlyField, f => f.Hidden, f => f.FieldTypeKind, f => f.AllowMultipleValues)).ConfigureAwait(false);

        // Persist the source-list → target-list id mapping so future lookup-translation works.
        await PersistListIdMappingAsync(job.Id, sourceListId, targetList.Id, cancellationToken).ConfigureAwait(false);

        // Pre-create any missing target field so the FieldPlan picks them up.
        progress?.Report(new ListCopyProgress { Phase = "Provisioning target schema", Processed = 0, Total = totalItems });
        var createdFields = await _schemaProvisioner.EnsureFieldsAsync(job.Id, sourceList, targetList, cancellationToken).ConfigureAwait(false);
        if (createdFields > 0)
        {
            // Reload target list fields after provisioning.
            await targetList.LoadAsync(l => l.Fields.QueryProperties(
                f => f.InternalName, f => f.ReadOnlyField, f => f.Hidden, f => f.FieldTypeKind, f => f.AllowMultipleValues)).ConfigureAwait(false);
            _logger.LogInformation("Pre-created {Count} fields on target list before item copy", createdFields);
        }

        var fieldPlan = ComputeFieldPlan(sourceList, targetList);
        _logger.LogInformation(
            "Field plan: {Simple} simple, {User} user, {Lookup} lookup fields will be copied (skipped: {Skipped}).",
            fieldPlan.SimpleFields.Count, fieldPlan.UserFields.Count, fieldPlan.LookupFields.Count, fieldPlan.SkippedComplex.Count);

        // 5000 = SharePoint's list view threshold; covers most real lists in one shot.
        // True paging (RowLimit Paged='TRUE' + ListItemCollectionPosition cursor) is Phase 5 work.
        var camlQuery = "<View Scope='RecursiveAll'><RowLimit>5000</RowLimit></View>";
        await sourceList.LoadItemsByCamlQueryAsync(camlQuery).ConfigureAwait(false);
        if (sourceList.Items.AsEnumerable().Count() == 5000 && totalItems > 5000)
        {
            _logger.LogWarning(
                "Source list '{Title}' has {Count} items but only the first 5000 will be copied (paging not yet implemented).",
                sourceList.Title, totalItems);
        }

        var errors = new List<string>();
        int copied = 0, failed = 0, skipped = 0, processed = 0;

        foreach (var item in sourceList.Items.AsEnumerable())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (processed >= options.MaxItems)
            {
                break;
            }
            processed++;

            var label = item["FileLeafRef"]?.ToString() ?? item.Title ?? $"Item #{item.Id}";
            try
            {
                if (isLibrary)
                {
                    await CopyFileItemAsync(job, sourceCtx, targetCtx, sourceListId, targetList, item, fieldPlan, options, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await CopyListItemAsync(job, targetCtx, sourceListId, targetList, item, fieldPlan, cancellationToken).ConfigureAwait(false);
                }
                copied++;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                failed++;
                errors.Add($"{label}: {ex.Message}");
                _logger.LogWarning(ex, "Failed to copy item {Label}", label);
            }

            progress?.Report(new ListCopyProgress
            {
                Phase = isLibrary ? "Copying files" : "Copying items",
                Processed = processed,
                Total = totalItems,
                CurrentItem = label,
            });
        }

        // Build a navigable URL hint from the site URL + the target list title.
        // We avoid DefaultViewUrl / RootFolder.ServerRelativeUrl because PnP.Core's
        // collection-expression visitor doesn't cleanly load them — see commit history.
        var siteRoot = job.Target.SiteUrl.GetLeftPart(UriPartial.Path).TrimEnd('/');
        var targetUrl = $"{siteRoot}/{(isLibrary ? "" : "Lists/")}{Uri.EscapeDataString(targetList.Title)}";

        _logger.LogInformation("List copy complete: copied={Copied} failed={Failed} skipped={Skipped} duration={Duration}",
            copied, failed, skipped, stopwatch.Elapsed);

        return new ListCopyResult
        {
            ItemsCopied = copied,
            ItemsSkipped = skipped,
            ItemsFailed = failed,
            Duration = stopwatch.Elapsed,
            Errors = errors,
            TargetListUrl = targetUrl,
        };
    }

    private async Task<IList?> GetOrCreateTargetListAsync(
        PnP.Core.Services.PnPContext targetCtx,
        string title,
        ListTemplateType templateType,
        ListCopyOptions options,
        CancellationToken cancellationToken)
    {
        await targetCtx.Web.LoadAsync(w => w.Lists.QueryProperties(l => l.Title, l => l.Id, l => l.TemplateType)).ConfigureAwait(false);
        var existing = targetCtx.Web.Lists.AsEnumerable()
            .FirstOrDefault(l => string.Equals(l.Title, title, StringComparison.OrdinalIgnoreCase));

        if (existing is not null)
        {
            switch (options.OnConflict)
            {
                case ConflictPolicy.Skip:
                    _logger.LogInformation("Target list '{Title}' already exists; skipping per ConflictPolicy", title);
                    return null;
                case ConflictPolicy.Overwrite:
                    _logger.LogInformation("Target list '{Title}' exists; deleting and recreating per Overwrite policy", title);
                    await existing.DeleteAsync().ConfigureAwait(false);
                    break;
                case ConflictPolicy.Rename:
                    title = $"{title}-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}";
                    break;
                case ConflictPolicy.VersionedMerge:
                    return existing;
            }
        }

        return await targetCtx.Web.Lists.AddAsync(title, templateType).ConfigureAwait(false);
    }

    private FieldPlan ComputeFieldPlan(IList sourceList, IList targetList)
    {
        var targetByName = targetList.Fields.AsEnumerable()
            .Where(f => !f.Hidden && !f.ReadOnlyField)
            .ToDictionary(f => f.InternalName, f => f, StringComparer.OrdinalIgnoreCase);

        var simple = new List<string>();
        var user = new List<UserFieldInfo>();
        var lookup = new List<LookupFieldInfo>();
        var skipped = new List<string>();

        foreach (var f in sourceList.Fields.AsEnumerable())
        {
            if (f.Hidden || f.ReadOnlyField || SystemFields.Skip.Contains(f.InternalName))
            {
                continue;
            }
            if (!targetByName.ContainsKey(f.InternalName))
            {
                continue;
            }

            if (SimpleFieldTypes.Contains(f.FieldTypeKind))
            {
                simple.Add(f.InternalName);
            }
            else if (f.FieldTypeKind == FieldType.User)
            {
                user.Add(new UserFieldInfo(f.InternalName, f.AllowMultipleValues));
            }
            else if (f.FieldTypeKind == FieldType.Lookup)
            {
                if (Guid.TryParse(f.LookupList?.Trim('{', '}'), out var sourceLookupListId))
                {
                    lookup.Add(new LookupFieldInfo(f.InternalName, sourceLookupListId, f.AllowMultipleValues));
                }
                else
                {
                    skipped.Add($"{f.InternalName}(Lookup-no-target)");
                }
            }
            else
            {
                skipped.Add($"{f.InternalName}({f.FieldTypeKind})");
            }
        }

        return new FieldPlan(simple, user, lookup, skipped, targetByName);
    }

    private async Task CopyListItemAsync(
        Job job,
        PnP.Core.Services.PnPContext targetCtx,
        Guid sourceListId,
        IList targetList,
        IListItem sourceItem,
        FieldPlan plan,
        CancellationToken cancellationToken)
    {
        var simpleValues = BuildSimpleValueDictionary(sourceItem, plan);
        var newItem = await targetList.Items.AddAsync(simpleValues).ConfigureAwait(false);
        await PersistItemIdMappingAsync(job.Id, sourceListId, sourceItem.Id, newItem.Id, cancellationToken).ConfigureAwait(false);
        await ApplyUserFieldsAsync(job, targetCtx, newItem, sourceItem, plan, cancellationToken).ConfigureAwait(false);
        await ApplyLookupFieldsAsync(job, newItem, sourceItem, plan, cancellationToken).ConfigureAwait(false);
    }

    private static Dictionary<string, object> BuildSimpleValueDictionary(IListItem sourceItem, FieldPlan plan)
    {
        var values = new Dictionary<string, object>();
        foreach (var fieldName in plan.SimpleFields)
        {
            var raw = sourceItem[fieldName];
            if (raw is null)
            {
                continue;
            }
            values[fieldName] = raw;
        }

        if (!values.ContainsKey("Title") && sourceItem.Title is not null)
        {
            values["Title"] = sourceItem.Title;
        }
        return values;
    }

    private async Task ApplyUserFieldsAsync(
        Job job,
        PnP.Core.Services.PnPContext targetCtx,
        IListItem targetItem,
        IListItem sourceItem,
        FieldPlan plan,
        CancellationToken cancellationToken)
    {
        if (plan.UserFields.Count == 0)
        {
            return;
        }

        var targetFieldsByName = plan.TargetFieldsByName;
        bool dirty = false;
        foreach (var info in plan.UserFields)
        {
            var raw = sourceItem[info.FieldName];
            if (raw is null)
            {
                continue;
            }
            if (!targetFieldsByName.TryGetValue(info.FieldName, out var targetField))
            {
                continue;
            }

            // Collect every source user value (single or multi).
            var userValues = ExtractUserValues(raw);
            if (userValues.Count == 0)
            {
                continue;
            }

            var resolvedTargetIds = new List<int>();
            foreach (var u in userValues)
            {
                var sourceKey = u.Principal?.LoginName ?? u.LookupValue;
                if (string.IsNullOrEmpty(sourceKey))
                {
                    continue;
                }
                var mapping = await _mappings.ResolveAsync(job.Id, MappingType.User, sourceKey, cancellationToken).ConfigureAwait(false);
                if (mapping is null || mapping.Status == MappingStatus.Unresolved || string.IsNullOrEmpty(mapping.TargetKey))
                {
                    _logger.LogDebug("User field {Field} value '{Login}' has no resolved mapping — skipping value", info.FieldName, sourceKey);
                    continue;
                }
                try
                {
                    var targetUser = await targetCtx.Web.EnsureUserAsync(mapping.TargetKey).ConfigureAwait(false);
                    resolvedTargetIds.Add(targetUser.Id);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to ensure target user {Login} for mapping", mapping.TargetKey);
                }
            }

            if (resolvedTargetIds.Count == 0)
            {
                continue;
            }

            try
            {
                if (info.AllowMultiple)
                {
                    var coll = targetItem.NewFieldValueCollection(targetField);
                    foreach (var id in resolvedTargetIds)
                    {
                        coll.Values.Add(targetItem.NewFieldUserValue(targetField, id));
                    }
                    targetItem[info.FieldName] = coll;
                }
                else
                {
                    targetItem[info.FieldName] = targetItem.NewFieldUserValue(targetField, resolvedTargetIds[0]);
                }
                dirty = true;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to set user field {Field}", info.FieldName);
            }
        }

        if (dirty)
        {
            await targetItem.UpdateAsync().ConfigureAwait(false);
        }
    }

    private static List<IFieldUserValue> ExtractUserValues(object raw)
    {
        var result = new List<IFieldUserValue>();
        switch (raw)
        {
            case IFieldUserValue single:
                result.Add(single);
                break;
            case IFieldValueCollection collection:
                foreach (var v in collection.Values)
                {
                    if (v is IFieldUserValue u)
                    {
                        result.Add(u);
                    }
                }
                break;
            case System.Collections.IEnumerable enumerable when raw is not string:
                foreach (var v in enumerable)
                {
                    if (v is IFieldUserValue u)
                    {
                        result.Add(u);
                    }
                }
                break;
        }
        return result;
    }

    private async Task ApplyLookupFieldsAsync(
        Job job,
        IListItem targetItem,
        IListItem sourceItem,
        FieldPlan plan,
        CancellationToken cancellationToken)
    {
        if (plan.LookupFields.Count == 0)
        {
            return;
        }

        var targetFieldsByName = plan.TargetFieldsByName;
        bool dirty = false;

        foreach (var info in plan.LookupFields)
        {
            var raw = sourceItem[info.FieldName];
            if (raw is null)
            {
                continue;
            }
            if (!targetFieldsByName.TryGetValue(info.FieldName, out var targetField))
            {
                continue;
            }

            var lookupValues = ExtractLookupValues(raw);
            if (lookupValues.Count == 0)
            {
                continue;
            }

            var resolvedTargetIds = new List<int>();
            foreach (var lv in lookupValues)
            {
                if (lv.LookupId <= 0)
                {
                    continue;
                }
                var sourceKey = $"{info.SourceLookupListId:D}:{lv.LookupId}";
                var mapping = await _mappings.ResolveAsync(job.Id, MappingType.ItemId, sourceKey, cancellationToken).ConfigureAwait(false);
                if (mapping is null || mapping.Status == MappingStatus.Unresolved || string.IsNullOrEmpty(mapping.TargetKey))
                {
                    _logger.LogDebug(
                        "Lookup field {Field} value (sourceItemId={SrcId}) has no resolved mapping — referenced list may not have been copied yet.",
                        info.FieldName, lv.LookupId);
                    continue;
                }
                if (int.TryParse(mapping.TargetKey, out var targetItemId))
                {
                    resolvedTargetIds.Add(targetItemId);
                }
            }

            if (resolvedTargetIds.Count == 0)
            {
                continue;
            }

            try
            {
                if (info.AllowMultiple)
                {
                    var coll = targetItem.NewFieldValueCollection(targetField);
                    foreach (var id in resolvedTargetIds)
                    {
                        coll.Values.Add(targetItem.NewFieldLookupValue(targetField, id));
                    }
                    targetItem[info.FieldName] = coll;
                }
                else
                {
                    targetItem[info.FieldName] = targetItem.NewFieldLookupValue(targetField, resolvedTargetIds[0]);
                }
                dirty = true;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to apply lookup value on field {Field}", info.FieldName);
            }
        }

        if (dirty)
        {
            await targetItem.UpdateAsync().ConfigureAwait(false);
        }
    }

    private static List<IFieldLookupValue> ExtractLookupValues(object raw)
    {
        var result = new List<IFieldLookupValue>();
        switch (raw)
        {
            case IFieldLookupValue single:
                result.Add(single);
                break;
            case IFieldValueCollection collection:
                foreach (var v in collection.Values)
                {
                    if (v is IFieldLookupValue lv)
                    {
                        result.Add(lv);
                    }
                }
                break;
            case System.Collections.IEnumerable enumerable when raw is not string:
                foreach (var v in enumerable)
                {
                    if (v is IFieldLookupValue lv)
                    {
                        result.Add(lv);
                    }
                }
                break;
        }
        return result;
    }

    private async Task CopyFileItemAsync(
        Job job,
        PnP.Core.Services.PnPContext sourceCtx,
        PnP.Core.Services.PnPContext targetCtx,
        Guid sourceListId,
        IList targetList,
        IListItem sourceItem,
        FieldPlan plan,
        ListCopyOptions options,
        CancellationToken cancellationToken)
    {
        var fileServerRelativeUrl = sourceItem["FileRef"]?.ToString();
        if (string.IsNullOrEmpty(fileServerRelativeUrl))
        {
            return;
        }
        var fileLeafRef = sourceItem["FileLeafRef"]?.ToString() ?? Path.GetFileName(fileServerRelativeUrl);

        if (string.Equals(sourceItem["FSObjType"]?.ToString(), "1", StringComparison.Ordinal))
        {
            await targetList.RootFolder.AddFolderAsync(fileLeafRef!).ConfigureAwait(false);
            return;
        }

        var sourceFile = await sourceCtx.Web.GetFileByServerRelativeUrlAsync(fileServerRelativeUrl).ConfigureAwait(false);

        if (options.PreserveVersions)
        {
            try
            {
                await sourceFile.LoadAsync(f => f.Versions).ConfigureAwait(false);
                var ordered = sourceFile.Versions.AsEnumerable()
                    .OrderBy(v => ParseVersion(v.VersionLabel))
                    .ToList();
                foreach (var version in ordered)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await using var versionStream = await version.GetContentAsync().ConfigureAwait(false);
                    await targetList.RootFolder.Files.AddAsync(fileLeafRef!, versionStream, overwrite: true).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not walk versions for {File} — falling back to current version only", fileLeafRef);
            }
        }

        await using var stream = await sourceFile.GetContentAsync(true).ConfigureAwait(false);
        var newFile = await targetList.RootFolder.Files.AddAsync(
            fileLeafRef!,
            stream,
            overwrite: true).ConfigureAwait(false);

        try
        {
            await newFile.LoadAsync(f => f.ListItemAllFields).ConfigureAwait(false);
            var newItem = newFile.ListItemAllFields;
            await PersistItemIdMappingAsync(job.Id, sourceListId, sourceItem.Id, newItem.Id, cancellationToken).ConfigureAwait(false);

            if (plan.SimpleFields.Count > 0)
            {
                var simpleValues = BuildSimpleValueDictionary(sourceItem, plan);
                if (simpleValues.Count > 0)
                {
                    foreach (var (k, v) in simpleValues)
                    {
                        newItem[k] = v;
                    }
                    await newItem.UpdateAsync().ConfigureAwait(false);
                }
            }
            await ApplyUserFieldsAsync(job, targetCtx, newItem, sourceItem, plan, cancellationToken).ConfigureAwait(false);
            await ApplyLookupFieldsAsync(job, newItem, sourceItem, plan, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to apply metadata to {File}", fileLeafRef);
        }
    }

    private async Task PersistItemIdMappingAsync(
        Guid jobId,
        Guid sourceListId,
        int sourceItemId,
        int targetItemId,
        CancellationToken cancellationToken)
    {
        var sourceKey = $"{sourceListId:D}:{sourceItemId}";
        await _jobStore.SaveMappingAsync(new Mapping
        {
            Id = Guid.NewGuid(),
            JobId = jobId,
            Type = MappingType.ItemId,
            SourceKey = sourceKey,
            TargetKey = targetItemId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            Status = MappingStatus.Resolved,
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task PersistListIdMappingAsync(Guid jobId, Guid sourceListId, Guid targetListId, CancellationToken cancellationToken)
    {
        await _jobStore.SaveMappingAsync(new Mapping
        {
            Id = Guid.NewGuid(),
            JobId = jobId,
            Type = MappingType.ListId,
            SourceKey = sourceListId.ToString("D"),
            TargetKey = targetListId.ToString("D"),
            Status = MappingStatus.Resolved,
        }, cancellationToken).ConfigureAwait(false);
    }

    private static double ParseVersion(string? label) =>
        double.TryParse(label?.Replace(',', '.'), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var v)
            ? v
            : 0d;

    private sealed record UserFieldInfo(string FieldName, bool AllowMultiple);
    private sealed record LookupFieldInfo(string FieldName, Guid SourceLookupListId, bool AllowMultiple);

    private sealed record FieldPlan(
        IReadOnlyList<string> SimpleFields,
        IReadOnlyList<UserFieldInfo> UserFields,
        IReadOnlyList<LookupFieldInfo> LookupFields,
        IReadOnlyList<string> SkippedComplex,
        IReadOnlyDictionary<string, IField> TargetFieldsByName);
}
