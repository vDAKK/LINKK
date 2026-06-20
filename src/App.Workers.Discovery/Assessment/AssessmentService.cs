using System.Diagnostics;
using LINKK.Domain;
using LINKK.Infrastructure.SharePoint;
using Microsoft.Extensions.Logging;
using PnP.Core;
using PnP.Core.Model.SharePoint;
using PnP.Core.QueryModel;

namespace LINKK.Workers.Discovery.Assessment;

public sealed class AssessmentService : IAssessmentService
{
    /// <summary>SharePoint hard limit for a single file (250 GB).</summary>
    private const long FileSizeHardLimitBytes = 250L * 1024 * 1024 * 1024;
    /// <summary>SharePoint warns above 100 MB; we surface the same threshold.</summary>
    private const long FileSizeWarnThresholdBytes = 100L * 1024 * 1024;
    /// <summary>List view threshold — paging required above this.</summary>
    private const int ListViewThreshold = 5000;
    /// <summary>
    /// Field types we still don't migrate. Calculated is no longer in this list:
    /// the schema provisioner replays the source SchemaXml (Formula + FieldRefs),
    /// and the items loop never writes to ReadOnly columns, so SP recomputes the
    /// value from the migrated source columns on its own.
    /// </summary>
    private static readonly HashSet<FieldType> UnsupportedFieldTypes =
    [
        FieldType.Computed,
    ];

    private static readonly HashSet<string> SuspiciousFileNameChars =
    [
        "#", "%", "&", "{", "}", "<", ">", "*", "?", "/", "\\", "|", "\"", "..",
    ];

    /// <summary>
    /// SharePoint internal helper columns we never warn about. These are typed as
    /// Computed/Calculated by SP itself but aren't user data — flagging them as
    /// "Unsupported field type" on every list scan is pure noise.
    /// </summary>
    private static readonly HashSet<string> InternalSystemFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "ContentType", "ContentTypeId",
        "Edit", "Type", "DocIcon",
        "LinkTitle", "LinkTitleNoMenu", "LinkTitle2",
        "LinkFilename", "LinkFilenameNoMenu", "LinkFilename2",
        "FileLeafRef", "FileRef", "FileDirRef", "FSObjType", "ServerUrl",
        "EncodedAbsUrl", "BaseName", "FileSizeDisplay", "File_x0020_Type",
        "HTML_x0020_File_x0020_Type", "MetaInfo", "ProgId", "ScopeId", "PermMask",
        "ItemChildCount", "FolderChildCount",
        "SelectTitle", "SelectFilename", "Combine", "RepairDocument", "ShowRepairView",
        "Author", "Editor", "AppAuthor", "AppEditor",
        "Created", "Modified",
        "WorkflowVersion", "InstanceID", "WorkflowInstanceID", "Order",
    };

    private readonly IPnPContextProvider _contexts;
    private readonly ILogger<AssessmentService> _logger;

    public AssessmentService(IPnPContextProvider contexts, ILogger<AssessmentService> logger)
    {
        _contexts = contexts;
        _logger = logger;
    }

    public async Task<AssessmentReport> ScanAsync(
        TenantConnection source,
        IReadOnlyCollection<Guid> sourceListIds,
        IProgress<AssessmentProgress>? progress,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var ctx = await _contexts.GetOrCreateAsync(source, cancellationToken).ConfigureAwait(false);

        var findings = new List<AssessmentFinding>();
        int itemsScanned = 0;
        long totalBytes = 0L;
        bool sizeSampled = false;
        int listIndex = 0;

        foreach (var listId in sourceListIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            listIndex++;

            IList list;
            try
            {
                list = await ctx.Web.Lists.GetByIdAsync(
                    listId,
                    l => l.Title,
                    l => l.TemplateType,
                    l => l.ItemCount,
                    l => l.HasUniqueRoleAssignments,
                    l => l.Hidden,
                    l => l.DefaultNewFormUrl,
                    l => l.Fields.QueryProperties(
                        f => f.InternalName, f => f.Title, f => f.FieldTypeKind, f => f.TypeAsString,
                        f => f.Hidden, f => f.LookupList, f => f.AllowMultipleValues)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                findings.Add(new AssessmentFinding
                {
                    Severity = AssessmentSeverity.Error,
                    Category = AssessmentCategory.Schema,
                    ListTitle = listId.ToString(),
                    Title = "List not accessible",
                    Detail = ex.Message,
                });
                continue;
            }

            progress?.Report(new AssessmentProgress
            {
                CurrentList = list.Title,
                CurrentIndex = listIndex,
                TotalLists = sourceListIds.Count,
            });

            ScanListMetadata(list, findings);
            ScanListFields(list, sourceListIds, findings);

            // Track whether the volumétrie sample is partial for this list.
            if (list.ItemCount > ListViewThreshold)
            {
                sizeSampled = true;
            }

            // Sample items (cap at 5000 to keep assessment fast).
            try
            {
                // Include HasUniqueRoleAssignments so ScanListItems can count
                // items with broken permission inheritance without extra round-trips.
                // IListItem implements ISecurableObject; the cast is needed because
                // HasUniqueRoleAssignments is declared on ISecurableObject, not IListItem directly.
                await list.LoadItemsByCamlQueryAsync(
                    "<View Scope='RecursiveAll'><RowLimit>5000</RowLimit></View>",
                    i => ((ISecurableObject)i).HasUniqueRoleAssignments).ConfigureAwait(false);
                var (scanned, listBytes) = ScanListItems(list, findings);
                itemsScanned += scanned;
                totalBytes += listBytes;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not scan items of list {Title}", list.Title);
                findings.Add(new AssessmentFinding
                {
                    Severity = AssessmentSeverity.Warning,
                    Category = AssessmentCategory.Content,
                    ListTitle = list.Title,
                    Title = "Item scan failed",
                    Detail = ex.Message,
                    Hint = "Some warnings may not be reported for this list.",
                });
            }
        }

        var report = new AssessmentReport
        {
            Findings = findings,
            ListsScanned = sourceListIds.Count,
            ItemsScanned = itemsScanned,
            Duration = stopwatch.Elapsed,
            TotalBytes = totalBytes,
            SizeSampled = sizeSampled,
        };

        _logger.LogInformation(
            "Assessment complete: lists={Lists} items={Items} info={Info} warning={Warn} error={Err} in {Duration:g}",
            report.ListsScanned, report.ItemsScanned,
            report.CountBySeverity(AssessmentSeverity.Info),
            report.CountBySeverity(AssessmentSeverity.Warning),
            report.CountBySeverity(AssessmentSeverity.Error),
            report.Duration);

        return report;
    }

    private static void ScanListMetadata(IList list, List<AssessmentFinding> findings)
    {
        if (list.Hidden)
        {
            findings.Add(new AssessmentFinding
            {
                Severity = AssessmentSeverity.Info,
                Category = AssessmentCategory.Schema,
                ListTitle = list.Title,
                Title = "Hidden list",
                Detail = "This list is hidden from the SharePoint UI.",
                Hint = "Migration is technically possible — the target list will also be hidden.",
            });
        }

        if (list.ItemCount > ListViewThreshold)
        {
            // Paging IS implemented (CAML <RowLimit Paged='TRUE'> + position cursor),
            // so the migration handles 5k+ lists. We still surface this as Info so
            // the user knows the run will take meaningfully longer + may hit
            // throttling on big lists.
            findings.Add(new AssessmentFinding
            {
                Severity = AssessmentSeverity.Info,
                Category = AssessmentCategory.Performance,
                ListTitle = list.Title,
                Title = $"Liste volumineuse ({list.ItemCount} items)",
                Detail = "La pagination CAML est en place (1000 items / page), donc tous les items seront migrés. Compte un temps long et garde un œil sur d'éventuels 429 (throttling) — le gouverneur les gère mais ralentit le run en conséquence.",
                Hint = "Pour les très grosses listes (>50k), envisage d'archiver d'abord ou de migrer en plusieurs runs avec MaxItems pour valider par tranches.",
            });
        }

        if (list.HasUniqueRoleAssignments)
        {
            findings.Add(new AssessmentFinding
            {
                Severity = AssessmentSeverity.Info,
                Category = AssessmentCategory.Permissions,
                ListTitle = list.Title,
                Title = "List has unique permissions",
                Detail = "The list breaks inheritance from the site. Enable 'Copier permissions liste' on the migration tab to bring those role assignments across.",
            });
        }

        // Custom form detection: Power Apps customization changes DefaultNewFormUrl
        // from the standard relative path (/Lists/<name>/NewForm.aspx) to an absolute
        // PowerApps URL. A non-empty URL containing "/PowerApps/" or pointing away from
        // the canonical SP form path is treated as a customized form signal.
        // Note: JSON column / field formatting does NOT change DefaultNewFormUrl, so
        // this heuristic only catches Power Apps forms — pure JSON formatting is not
        // detected here and will not trigger this finding.
        var formUrl = list.DefaultNewFormUrl;
        var formCustomized = !string.IsNullOrEmpty(formUrl)
            && formUrl.Contains("/PowerApps/", StringComparison.OrdinalIgnoreCase);
        var form = AssessmentChecks.CustomForm(list.Title, formCustomized);
        if (form is not null)
        {
            findings.Add(form);
        }
    }

    private static void ScanListFields(IList list, IReadOnlyCollection<Guid> selection, List<AssessmentFinding> findings)
    {
        foreach (var f in list.Fields.AsEnumerable())
        {
            if (f.Hidden)
            {
                continue;
            }
            // Skip SharePoint internal computed/system fields (LinkTitle, Edit, DocIcon,
            // _IsRecord, ContentType, ...). Their FieldTypeKind is Computed/Calculated
            // but they aren't user data — flagging them as "Unsupported" is just noise.
            if (IsInternalSystemField(f))
            {
                continue;
            }
            if (UnsupportedFieldTypes.Contains(f.FieldTypeKind))
            {
                findings.Add(new AssessmentFinding
                {
                    Severity = AssessmentSeverity.Warning,
                    Category = AssessmentCategory.Compatibility,
                    ListTitle = list.Title,
                    Title = $"Unsupported field type: {f.FieldTypeKind}",
                    Detail = $"Field '{f.Title}' ({f.InternalName}) of type {f.FieldTypeKind} will not be migrated by LINKK in this version.",
                    Hint = f.FieldTypeKind == FieldType.Calculated
                        ? "Calculated fields require formula re-evaluation against the target schema."
                        : "Term-store / geo / computed fields need dedicated mapping infrastructure (planned).",
                });
            }

            // Geolocation check: PnP.Core 1.15.0's FieldType enum does not include a
            // Geolocation member (SP type ID 31 is absent). Detection uses TypeAsString
            // which returns "Geolocation" for this column type.
            var geo = AssessmentChecks.GeolocationField(list.Title, f.Title, f.InternalName, f.TypeAsString);
            if (geo is not null)
            {
                findings.Add(geo);
            }

            if (f.FieldTypeKind == FieldType.Lookup && !string.IsNullOrEmpty(f.LookupList))
            {
                if (Guid.TryParse(f.LookupList.Trim('{', '}'), out var depId) && !selection.Contains(depId))
                {
                    findings.Add(new AssessmentFinding
                    {
                        Severity = AssessmentSeverity.Warning,
                        Category = AssessmentCategory.Schema,
                        ListTitle = list.Title,
                        Title = "Lookup target list not in selection",
                        Detail = $"Field '{f.Title}' looks up to list {depId} which is not in the migration selection.",
                        Hint = "Add the dependency list to the selection so its items get migrated first.",
                    });
                }
            }
        }
    }

    /// <summary>
    /// True for SharePoint built-in helper columns the user never authored: LinkTitle,
    /// LinkTitleNoMenu, Edit, DocIcon, ContentType, ContentTypeId, plus anything starting
    /// with an underscore (the SP convention for system fields). These are correctly typed
    /// as Computed/Calculated/etc. by SharePoint but they aren't user data and aren't
    /// migratable — surfacing them as warnings just buries the real findings.
    /// </summary>
    private static bool IsInternalSystemField(IField f)
    {
        var name = f.InternalName;
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }
        if (name.StartsWith('_'))
        {
            return true;
        }
        if (InternalSystemFields.Contains(name))
        {
            return true;
        }
        // ReadOnly + Computed with no user payload — almost certainly an SP-managed display column.
        return f.ReadOnlyField && f.FieldTypeKind == FieldType.Computed;
    }

    private static (int ItemsScanned, long ListBytes) ScanListItems(IList list, List<AssessmentFinding> findings)
    {
        int itemsScanned = 0;
        long listBytes = 0L;
        var isLibrary = list.TemplateType == ListTemplateType.DocumentLibrary;
        int largeFileCount = 0;
        int suspiciousNameCount = 0;
        int hardLimitBreaches = 0;
        int uniquePermCount = 0;

        foreach (var item in list.Items.AsEnumerable())
        {
            itemsScanned++;

            // Item-level unique permissions: IListItem implements ISecurableObject.
            // HasUniqueRoleAssignments is included in the CAML load when items are
            // fetched with the HasUniqueRoleAssignments selector (see ScanAsync).
            // We use a defensive pattern in case the property is not loaded for an
            // item (e.g. folders that SP returns but didn't load the property for).
            if (item is ISecurableObject securable)
            {
                try
                {
                    if (securable.HasUniqueRoleAssignments)
                    {
                        uniquePermCount++;
                    }
                }
                catch (ClientException)
                {
                    // Property not loaded for this item — skip silently.
                }
            }

            if (!isLibrary)
            {
                continue;
            }

            var fileLeafRef = item["FileLeafRef"]?.ToString();
            if (!string.IsNullOrEmpty(fileLeafRef))
            {
                if (SuspiciousFileNameChars.Any(c => fileLeafRef.Contains(c, StringComparison.Ordinal)))
                {
                    suspiciousNameCount++;
                }
            }

            if (item["File_x0020_Size"] is string fsStr && long.TryParse(fsStr, out var size))
            {
                listBytes += size;
                if (size >= FileSizeHardLimitBytes)
                {
                    hardLimitBreaches++;
                }
                else if (size >= FileSizeWarnThresholdBytes)
                {
                    largeFileCount++;
                }
            }
        }

        // Item unique permissions finding.
        var perm = AssessmentChecks.UniquePermissions(
            list.Title, uniquePermCount, (int)list.ItemCount, ListViewThreshold);
        if (perm is not null)
        {
            findings.Add(perm);
        }

        if (largeFileCount > 0)
        {
            findings.Add(new AssessmentFinding
            {
                Severity = AssessmentSeverity.Info,
                Category = AssessmentCategory.Performance,
                ListTitle = list.Title,
                Title = $"{largeFileCount} large file(s) (>100 MB)",
                Detail = "Large files take significantly longer to copy and may fail mid-stream on flaky networks.",
                Hint = "Plan a longer migration window; consider Migration API for bulk transfers (Phase 5).",
            });
        }

        if (hardLimitBreaches > 0)
        {
            findings.Add(new AssessmentFinding
            {
                Severity = AssessmentSeverity.Error,
                Category = AssessmentCategory.Content,
                ListTitle = list.Title,
                Title = $"{hardLimitBreaches} file(s) exceed the 250 GB SP limit",
                Detail = "These files cannot be uploaded to SharePoint Online via any API.",
                Hint = "Move them out of SharePoint or split them before migrating.",
            });
        }

        if (suspiciousNameCount > 0)
        {
            findings.Add(new AssessmentFinding
            {
                Severity = AssessmentSeverity.Warning,
                Category = AssessmentCategory.Compatibility,
                ListTitle = list.Title,
                Title = $"{suspiciousNameCount} file(s) with reserved characters in name",
                Detail = "SharePoint Online forbids characters like # % & { } < > * ? / \\ | \" in file names; uploads will fail.",
                Hint = "Sanitize names before migration (rename or use a mapping rule).",
            });
        }

        return (itemsScanned, listBytes);
    }
}
