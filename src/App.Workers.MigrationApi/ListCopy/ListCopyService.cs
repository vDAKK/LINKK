using System.Diagnostics;
using LINKK.Domain;
using LINKK.Infrastructure.SharePoint;
using LINKK.Workers.Identity;
using Microsoft.Extensions.Logging;
using PnP.Core.Model.SharePoint;
using PnP.Core.QueryModel;

namespace LINKK.Workers.MigrationApi.ListCopy;

/// <summary>
/// Phase 1.5+ implementation: copies a single list/library between two PnPContexts using
/// direct PnP.Core operations. Maps simple fields by name, resolves User fields against
/// the job's Mapping table (filled by MappingService and editable in the UI), and
/// preserves file versions when the option is set.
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
    private readonly ILogger<ListCopyService> _logger;

    public ListCopyService(IPnPContextProvider contexts, IMappingService mappings, ILogger<ListCopyService> logger)
    {
        _contexts = contexts;
        _mappings = mappings;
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
                f => f.Hidden, f => f.ReadOnlyField, f => f.SchemaXml)).ConfigureAwait(false);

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
            l => l.RootFolder,
            l => l.Fields.QueryProperties(f => f.InternalName, f => f.ReadOnlyField, f => f.Hidden, f => f.FieldTypeKind)).ConfigureAwait(false);

        var fieldPlan = ComputeFieldPlan(sourceList, targetList);
        _logger.LogInformation(
            "Field plan: {Simple} simple, {User} user fields will be copied (skipped: {Skipped}).",
            fieldPlan.SimpleFields.Count, fieldPlan.UserFields.Count, fieldPlan.SkippedComplex.Count);

        var camlQuery = "<View Scope='RecursiveAll'><RowLimit>500</RowLimit></View>";
        await sourceList.LoadItemsByCamlQueryAsync(camlQuery).ConfigureAwait(false);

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
                    await CopyFileItemAsync(job, sourceCtx, targetCtx, targetList, item, fieldPlan, options, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await CopyListItemAsync(job, targetCtx, targetList, item, fieldPlan, cancellationToken).ConfigureAwait(false);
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

        var targetSiteBase = job.Target.SiteUrl.GetLeftPart(UriPartial.Authority);
        var targetUrl = targetSiteBase + targetList.RootFolder.ServerRelativeUrl;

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
        var user = new List<string>();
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
                user.Add(f.InternalName);
            }
            else
            {
                skipped.Add($"{f.InternalName}({f.FieldTypeKind})");
            }
        }

        return new FieldPlan(simple, user, skipped, targetByName);
    }

    private async Task CopyListItemAsync(
        Job job,
        PnP.Core.Services.PnPContext targetCtx,
        IList targetList,
        IListItem sourceItem,
        FieldPlan plan,
        CancellationToken cancellationToken)
    {
        var simpleValues = BuildSimpleValueDictionary(sourceItem, plan);
        var newItem = await targetList.Items.AddAsync(simpleValues).ConfigureAwait(false);
        await ApplyUserFieldsAsync(job, targetCtx, newItem, sourceItem, plan, cancellationToken).ConfigureAwait(false);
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

        // Need the target IField objects to construct user values via PnP factories.
        var targetFieldsByName = plan.TargetFieldsByName;

        bool dirty = false;
        foreach (var fieldName in plan.UserFields)
        {
            var raw = sourceItem[fieldName];
            if (raw is not IFieldUserValue userValue)
            {
                continue;
            }
            var sourceKey = userValue.Principal?.LoginName ?? userValue.LookupValue;
            if (string.IsNullOrEmpty(sourceKey))
            {
                continue;
            }

            var mapping = await _mappings.ResolveAsync(job.Id, MappingType.User, sourceKey, cancellationToken).ConfigureAwait(false);
            if (mapping is null || mapping.Status == MappingStatus.Unresolved || string.IsNullOrEmpty(mapping.TargetKey))
            {
                _logger.LogDebug("User field {Field} value '{Login}' has no resolved mapping — skipping value", fieldName, sourceKey);
                continue;
            }

            if (!targetFieldsByName.TryGetValue(fieldName, out var targetField))
            {
                continue;
            }

            try
            {
                var targetUser = await targetCtx.Web.EnsureUserAsync(mapping.TargetKey).ConfigureAwait(false);
                targetItem[fieldName] = targetItem.NewFieldUserValue(targetField, targetUser.Id);
                dirty = true;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to ensure target user {Login} for mapping", mapping.TargetKey);
            }
        }

        if (dirty)
        {
            await targetItem.UpdateAsync().ConfigureAwait(false);
        }
    }

    private async Task CopyFileItemAsync(
        Job job,
        PnP.Core.Services.PnPContext sourceCtx,
        PnP.Core.Services.PnPContext targetCtx,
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

        // Optionally walk historical versions oldest-first so target file ends with matching count.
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

        // Always upload the current version last (even if versions loop succeeded — ensures latest wins).
        await using var stream = await sourceFile.GetContentAsync(true).ConfigureAwait(false);
        var newFile = await targetList.RootFolder.Files.AddAsync(
            fileLeafRef!,
            stream,
            overwrite: true).ConfigureAwait(false);

        if (plan.SimpleFields.Count > 0 || plan.UserFields.Count > 0)
        {
            try
            {
                await newFile.LoadAsync(f => f.ListItemAllFields).ConfigureAwait(false);
                var newItem = newFile.ListItemAllFields;
                var simpleValues = BuildSimpleValueDictionary(sourceItem, plan);
                bool dirty = false;
                foreach (var (k, v) in simpleValues)
                {
                    newItem[k] = v;
                    dirty = true;
                }
                if (dirty)
                {
                    await newItem.UpdateAsync().ConfigureAwait(false);
                }
                await ApplyUserFieldsAsync(job, targetCtx, newItem, sourceItem, plan, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to apply metadata to {File}", fileLeafRef);
            }
        }
    }

    private static double ParseVersion(string? label) =>
        double.TryParse(label?.Replace(',', '.'), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var v)
            ? v
            : 0d;

    private sealed record FieldPlan(
        IReadOnlyList<string> SimpleFields,
        IReadOnlyList<string> UserFields,
        IReadOnlyList<string> SkippedComplex,
        IReadOnlyDictionary<string, IField> TargetFieldsByName);
}
