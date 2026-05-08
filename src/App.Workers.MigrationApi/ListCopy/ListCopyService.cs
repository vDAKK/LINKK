using System.Diagnostics;
using LINKK.Domain;
using LINKK.Infrastructure.SharePoint;
using Microsoft.Extensions.Logging;
using PnP.Core.Model.SharePoint;
using PnP.Core.QueryModel;

namespace LINKK.Workers.MigrationApi.ListCopy;

/// <summary>
/// Phase 1 implementation: copies a single list/library between two PnPContexts using
/// direct PnP.Core operations (no Migration API yet — that's Phase 3 for scale).
/// Maps all simple writable fields (text, note, number, boolean, datetime, choice, URL).
/// Complex types (Lookup, User, Taxonomy) are skipped with a warning — they need
/// principal/term mapping which lands in Phase 2.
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
    private readonly ILogger<ListCopyService> _logger;

    public ListCopyService(IPnPContextProvider contexts, ILogger<ListCopyService> logger)
    {
        _contexts = contexts;
        _logger = logger;
    }

    public async Task<ListCopyResult> CopyListAsync(
        TenantConnection source,
        Guid sourceListId,
        TenantConnection target,
        ListCopyOptions options,
        IProgress<ListCopyProgress>? progress,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var sourceCtx = await _contexts.GetOrCreateAsync(source, cancellationToken).ConfigureAwait(false);
        var targetCtx = await _contexts.GetOrCreateAsync(target, cancellationToken).ConfigureAwait(false);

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
            l => l.Fields.QueryProperties(f => f.InternalName, f => f.ReadOnlyField, f => f.Hidden)).ConfigureAwait(false);

        var commonWritableFields = ComputeCommonFields(sourceList, targetList);
        if (commonWritableFields.Count == 0)
        {
            _logger.LogWarning("No common writable fields between source and target list — only Title (if present) will be copied.");
        }
        else
        {
            _logger.LogInformation("{Count} common writable fields will be copied: {Fields}",
                commonWritableFields.Count, string.Join(", ", commonWritableFields.Take(20)));
        }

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
                    await CopyFileItemAsync(sourceCtx, targetList, item, commonWritableFields, options, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await CopyListItemAsync(targetList, item, commonWritableFields, cancellationToken).ConfigureAwait(false);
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

        var targetSiteBase = target.SiteUrl.GetLeftPart(UriPartial.Authority);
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

    /// <summary>
    /// Returns the InternalName of every writable, non-system, simple-typed field that
    /// exists on BOTH the source and the target list. Fields present only on source are
    /// silently dropped (the user can pre-create them on the target if needed).
    /// </summary>
    private List<string> ComputeCommonFields(IList sourceList, IList targetList)
    {
        var targetWritable = targetList.Fields.AsEnumerable()
            .Where(f => !f.Hidden && !f.ReadOnlyField)
            .Select(f => f.InternalName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return sourceList.Fields.AsEnumerable()
            .Where(f => !f.Hidden && !f.ReadOnlyField)
            .Where(f => !SystemFields.Skip.Contains(f.InternalName))
            .Where(f => SimpleFieldTypes.Contains(f.FieldTypeKind))
            .Select(f => f.InternalName)
            .Where(name => targetWritable.Contains(name))
            .ToList();
    }

    private async Task CopyListItemAsync(
        IList targetList,
        IListItem sourceItem,
        IReadOnlyCollection<string> commonFields,
        CancellationToken cancellationToken)
    {
        var values = new Dictionary<string, object>();
        foreach (var fieldName in commonFields)
        {
            var raw = sourceItem[fieldName];
            if (raw is null)
            {
                continue;
            }
            values[fieldName] = raw;
        }

        // Always carry Title even if it wasn't in commonFields (e.g. brand new target list).
        if (!values.ContainsKey("Title") && sourceItem.Title is not null)
        {
            values["Title"] = sourceItem.Title;
        }

        if (values.Count == 0)
        {
            return;
        }

        await targetList.Items.AddAsync(values).ConfigureAwait(false);
    }

    private async Task CopyFileItemAsync(
        PnP.Core.Services.PnPContext sourceCtx,
        IList targetList,
        IListItem sourceItem,
        IReadOnlyCollection<string> commonFields,
        ListCopyOptions options,
        CancellationToken cancellationToken)
    {
        var fileServerRelativeUrl = sourceItem["FileRef"]?.ToString();
        if (string.IsNullOrEmpty(fileServerRelativeUrl))
        {
            return;
        }
        var fileLeafRef = sourceItem["FileLeafRef"]?.ToString() ?? Path.GetFileName(fileServerRelativeUrl);

        // Folder placeholder items in document libraries — create folder, no content.
        if (string.Equals(sourceItem["FSObjType"]?.ToString(), "1", StringComparison.Ordinal))
        {
            await targetList.RootFolder.AddFolderAsync(fileLeafRef!).ConfigureAwait(false);
            return;
        }

        var sourceFile = await sourceCtx.Web.GetFileByServerRelativeUrlAsync(fileServerRelativeUrl).ConfigureAwait(false);
        await using var stream = await sourceFile.GetContentAsync(true).ConfigureAwait(false);

        var newFile = await targetList.RootFolder.Files.AddAsync(
            fileLeafRef!,
            stream,
            overwrite: options.OnConflict == ConflictPolicy.Overwrite).ConfigureAwait(false);

        // Apply non-file metadata (text/number/etc.) on the new file's list item.
        if (commonFields.Count > 0)
        {
            try
            {
                await newFile.LoadAsync(f => f.ListItemAllFields).ConfigureAwait(false);
                var newItem = newFile.ListItemAllFields;
                bool dirty = false;
                foreach (var fieldName in commonFields)
                {
                    var raw = sourceItem[fieldName];
                    if (raw is null)
                    {
                        continue;
                    }
                    newItem[fieldName] = raw;
                    dirty = true;
                }
                if (dirty)
                {
                    await newItem.UpdateAsync().ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to apply metadata to {File}", fileLeafRef);
            }
        }
    }
}
