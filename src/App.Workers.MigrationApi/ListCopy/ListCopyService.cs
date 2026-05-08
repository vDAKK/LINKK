using System.Diagnostics;
using LINKK.Domain;
using LINKK.Infrastructure.SharePoint;
using Microsoft.Extensions.Logging;
using PnP.Core.Model.SharePoint;
using PnP.Core.QueryModel;

namespace LINKK.Workers.MigrationApi.ListCopy;

/// <summary>
/// Phase 1 implementation: copies a single list/library between two PnPContexts using
/// direct PnP.Core operations (no Migration API yet — that's Phase 3 for scale). Good
/// enough to validate the end-to-end flow on small lists.
/// </summary>
public sealed class ListCopyService : IListCopyService
{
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

        var sourceList = await sourceCtx.Web.Lists.GetByIdAsync(
            sourceListId,
            l => l.Title,
            l => l.TemplateType,
            l => l.ItemCount,
            l => l.RootFolder).ConfigureAwait(false);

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
            // Skip due to conflict policy.
            return new ListCopyResult
            {
                ItemsCopied = 0,
                ItemsSkipped = totalItems,
                Duration = stopwatch.Elapsed,
            };
        }

        await targetList.LoadAsync(l => l.RootFolder).ConfigureAwait(false);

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
                    await CopyFileItemAsync(sourceCtx, targetList, item, options, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await CopyListItemAsync(targetList, item, options, cancellationToken).ConfigureAwait(false);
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

    private static async Task CopyListItemAsync(
        IList targetList,
        IListItem sourceItem,
        ListCopyOptions options,
        CancellationToken cancellationToken)
    {
        var values = new Dictionary<string, object>();
        if (sourceItem.Title is not null)
        {
            values["Title"] = sourceItem.Title;
        }

        await targetList.Items.AddAsync(values).ConfigureAwait(false);
    }

    private async Task CopyFileItemAsync(
        PnP.Core.Services.PnPContext sourceCtx,
        IList targetList,
        IListItem sourceItem,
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

        await targetList.RootFolder.Files.AddAsync(fileLeafRef!, stream, overwrite: options.OnConflict == ConflictPolicy.Overwrite).ConfigureAwait(false);
    }
}
