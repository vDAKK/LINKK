using System.Diagnostics;
using LINKK.Application.Jobs;
using LINKK.Application.Throttling;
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
    private readonly IThrottlingGovernor _throttling;
    private readonly ILogger<ListCopyService> _logger;

    public ListCopyService(
        IPnPContextProvider contexts,
        IMappingService mappings,
        IJobStore jobStore,
        TargetSchemaProvisioner schemaProvisioner,
        IThrottlingGovernor throttling,
        ILogger<ListCopyService> logger)
    {
        _contexts = contexts;
        _mappings = mappings;
        _jobStore = jobStore;
        _schemaProvisioner = schemaProvisioner;
        _throttling = throttling;
        _logger = logger;
    }

    public async Task<ListCopyResult> CopyListAsync(
        Job job,
        Guid sourceListId,
        ListCopyOptions options,
        IProgress<ListCopyProgress>? progress,
        CancellationToken cancellationToken)
    {
        // Outer safety net. The FORMS-style PnP.Core 1.15 enum-deserialization
        // bug fires from many internal load paths we don't directly call (schema
        // provisioner, content-type linker, item iteration, …); wrapping every
        // one would be tedious AND would still leak via async LoadAsync chains
        // we don't see. The pragmatic answer: wrap the entire copy body so ANY
        // unhandled exception becomes a per-list error result, and the rest of
        // the multi-list pipeline keeps going.
        var stopwatch = Stopwatch.StartNew();
        try
        {
            return await CopyListInternalAsync(job, sourceListId, options, progress, stopwatch, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "List copy failed for {Id}", sourceListId);
            return new ListCopyResult
            {
                ItemsCopied = 0,
                ItemsFailed = 0,
                ItemsSkipped = 0,
                Duration = stopwatch.Elapsed,
                Errors = [$"[{ex.GetType().Name}] {ex.Message}"],
            };
        }
    }

    private async Task<ListCopyResult> CopyListInternalAsync(
        Job job,
        Guid sourceListId,
        ListCopyOptions options,
        IProgress<ListCopyProgress>? progress,
        Stopwatch stopwatch,
        CancellationToken cancellationToken)
    {
        var sourceCtx = await _contexts.GetOrCreateAsync(job.Source, cancellationToken).ConfigureAwait(false);
        var targetCtx = await _contexts.GetOrCreateAsync(job.Target, cancellationToken).ConfigureAwait(false);

        progress?.Report(new ListCopyProgress { Phase = "Loading source schema", Processed = 0, Total = 0 });

        // Staged load. PnP.Core 1.15 throws "Requested value 'FORMS' was not
        // found" on certain lists (an enum-deserialization bug somewhere in
        // its SP REST mapping — Enum.Parse(...) can't match the JSON value
        // to the target enum). The bug is triggered by GetByIdAsync EVEN when
        // selecting just Title — PnP.Core seems to deserialise the full
        // response regardless of the $select clause we sent.
        //
        // Workaround: use the same load path that DiscoveryService uses
        // successfully — Web.LoadAsync(w => w.Lists.QueryProperties(...)) on
        // the LIST COLLECTION with minimal primitive properties — then
        // iterate the in-memory collection to find our target list. From
        // there, we LoadAsync each extra batch of properties separately, so
        // a single offending enum property degrades gracefully instead of
        // taking the whole list copy to FATAL.
        //
        // Stages:
        //   1. Web.Lists.QueryProperties(Id, Title) → AsEnumerable lookup.
        //      Proven-working path (matches DiscoveryService).
        //   2. List metadata via LoadAsync — best-effort; on enum-deser
        //      failure we fall back to defaults (TemplateType = GenericList,
        //      ItemCount = 0, versioning toggles unset). The list still
        //      copies with potentially-imperfect metadata fidelity.
        //   3. Fields via LoadAsync — best-effort; if these don't load the
        //      schema replay can't run, but we still create the target list.

        // Stage 1: try a fresh minimal load. If it throws (PnP.Core 1.15's
        // FORMS enum-deserialization bug fires on the Web.Lists JSON response
        // before our $select clause is honoured), we fall back to whatever
        // Discovery already cached on this shared PnPContext.
        try
        {
            await sourceCtx.Web.LoadAsync(w => w.Lists.QueryProperties(
                l => l.Id, l => l.Title)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex,
                "Web.Lists fresh load failed in CopyListAsync — falling back to the Discovery-cached collection.");
        }

        // FirstOrDefault on an unloaded collection can also throw "property
        // not yet loaded" — wrap the search itself so a failed fresh load
        // followed by an empty cache produces a clean 'list-not-found'
        // result rather than yet another stack trace in the journal.
        IList? sourceList;
        try
        {
            sourceList = sourceCtx.Web.Lists.AsEnumerable()
                .FirstOrDefault(l => SafeProp(() => l.Id, Guid.Empty) == sourceListId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Could not enumerate the Web.Lists cache to locate {Id}.", sourceListId);
            sourceList = null;
        }

        if (sourceList is null)
        {
            _logger.LogError("Source list {Id} not found in Web.Lists collection — list copy aborted.", sourceListId);
            return new ListCopyResult
            {
                ItemsCopied = 0,
                ItemsSkipped = 0,
                Duration = stopwatch.Elapsed,
                Errors = [$"Liste source {sourceListId} introuvable (probable bug PnP.Core 1.15 sur la désérialisation JSON — voir le journal de Discovery)."],
            };
        }

        bool listMetadataLoaded = true;
        try
        {
            await sourceList.LoadAsync(
                l => l.Description,
                l => l.TemplateType,
                l => l.ItemCount,
                l => l.RootFolder,
                l => l.EnableVersioning,
                l => l.EnableMinorVersions,
                l => l.ContentTypesEnabled,
                l => l.EnableModeration,
                l => l.EnableAttachments,
                l => l.EnableFolderCreation,
                l => l.NoCrawl).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            listMetadataLoaded = false;
            _logger.LogWarning(ex,
                "List metadata load failed for '{Title}' — proceeding with defaults (likely PnP.Core enum-deserialization bug)",
                SafeProp(() => sourceList.Title, "?"));
        }

        try
        {
            await sourceList.LoadAsync(
                l => l.Fields.QueryProperties(
                    f => f.InternalName, f => f.Title, f => f.FieldTypeKind,
                    f => f.Hidden, f => f.ReadOnlyField, f => f.SchemaXml,
                    f => f.LookupList, f => f.LookupField,
                    f => f.AllowMultipleValues, f => f.Choices,
                    f => f.CustomFormatter, f => f.AutoIndexed,
                    f => f.Indexed, f => f.Group, f => f.Description)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex,
                "Fields load failed for '{Title}' — schema replay will be skipped",
                SafeProp(() => sourceList.Title, "?"));
        }

        var sourceTitle = SafeProp(() => sourceList.Title, "(unknown)");
        var targetTitle = options.OverrideTargetTitle ?? sourceTitle;
        var totalItems = SafeProp(() => sourceList.ItemCount, 0);
        var sourceTemplateType = SafeProp(() => sourceList.TemplateType, ListTemplateType.GenericList);
        var isLibrary = sourceTemplateType == ListTemplateType.DocumentLibrary;
        if (!listMetadataLoaded)
        {
            _logger.LogInformation("List '{Title}' falling back to default metadata: TemplateType={Tpl}, ItemCount={Items}",
                sourceTitle, sourceTemplateType, totalItems);
        }

        progress?.Report(new ListCopyProgress
        {
            Phase = "Creating target list",
            Processed = 0,
            Total = totalItems,
        });

        var prep = await GetOrCreateTargetListAsync(targetCtx, targetTitle, sourceTemplateType, options, cancellationToken).ConfigureAwait(false);
        if (prep.List is null)
        {
            return new ListCopyResult
            {
                ItemsCopied = 0,
                ItemsSkipped = totalItems,
                Duration = stopwatch.Elapsed,
            };
        }
        var targetList = prep.List;

        // Wrap the target-list load: the target tenant may host its own list
        // that triggers the PnP.Core 1.15 FORMS bug (a "Form Templates" library
        // is enough), and we don't want a target-side enum failure to abort
        // the copy of an unrelated source list. On failure we keep the
        // partially-loaded targetList reference and rely on SafeProp/TryAssign
        // for the rest of the flow.
        try
        {
            await targetList.LoadAsync(
                l => l.Id,
                l => l.Title,
                l => l.RootFolder,
                l => l.Fields.QueryProperties(
                    f => f.InternalName, f => f.ReadOnlyField, f => f.Hidden,
                    f => f.FieldTypeKind, f => f.AllowMultipleValues,
                    f => f.CustomFormatter, f => f.AutoIndexed,
                    f => f.Indexed, f => f.Group, f => f.Description)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex,
                "Target-list load failed for '{Title}' — proceeding with what's already cached on the target context.",
                SafeProp(() => targetList.Title, "?"));
        }

        // ALWAYS persist the source→target ListId mapping — even when the target list
        // already existed and we're skipping its content. Dependent lists' Lookup
        // columns need this mapping at schema-provisioning time to know which target
        // list their LookupListId should point at.
        await PersistListIdMappingAsync(job.Id, sourceListId, targetList.Id, cancellationToken).ConfigureAwait(false);

        // Skip-content path: list pre-existed + Skip policy. We persisted the mapping
        // above so dependent lists can resolve, but we don't touch content/schema/views.
        if (prep.SkipContent)
        {
            return BuildResult(0, 0, totalItems, stopwatch.Elapsed, [], BuildTargetUrl(job, isLibrary, targetList.Title));
        }

        // Copy list-level metadata (description, versioning settings, attachments,
        // moderation, content-types-enabled). 1:1 fidelity at the list shell level.
        progress?.Report(new ListCopyProgress { Phase = "Applying list metadata", Processed = 0, Total = totalItems });
        await ApplyListMetadataAsync(sourceList, targetList, cancellationToken).ConfigureAwait(false);

        // Pre-create any missing target field so the FieldPlan picks them up.
        progress?.Report(new ListCopyProgress { Phase = "Provisioning target schema", Processed = 0, Total = totalItems });
        var schemaResult = await _schemaProvisioner.EnsureFieldsAsync(job.Id, sourceList, targetList, cancellationToken).ConfigureAwait(false);
        if (schemaResult.Created > 0)
        {
            // Reload target list fields after provisioning.
            await targetList.LoadAsync(l => l.Fields.QueryProperties(
                f => f.InternalName, f => f.ReadOnlyField, f => f.Hidden,
                f => f.FieldTypeKind, f => f.AllowMultipleValues,
                f => f.CustomFormatter, f => f.AutoIndexed,
                f => f.Indexed, f => f.Group, f => f.Description)).ConfigureAwait(false);
            _logger.LogInformation("Pre-created {Count} fields on target list before item copy", schemaResult.Created);
        }

        // Bind any custom content types the source list uses (and that already exist
        // at the web level on target — copied earlier by SiteSchemaCopyService).
        // OOB CTs (Item / Document / Folder / Page) are skipped — SP creates the
        // matching defaults on every list automatically. Isolated try/catch: a CT
        // deserialization error here must NOT abort the whole list copy.
        progress?.Report(new ListCopyProgress { Phase = "Linking content types", Processed = 0, Total = totalItems });
        try
        {
            await LinkListContentTypesAsync(sourceList, targetList, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Content-type binding failed for list {Title} — continuing with default CTs.", SafeProp(() => sourceList.Title, "?"));
        }

        var fieldPlan = ComputeFieldPlan(sourceList, targetList);
        _logger.LogInformation(
            "Field plan: {Simple} simple, {User} user, {Lookup} lookup fields will be copied (skipped: {Skipped}).",
            fieldPlan.SimpleFields.Count, fieldPlan.UserFields.Count, fieldPlan.LookupFields.Count, fieldPlan.SkippedComplex.Count);

        // Replay column-level JSON formatters (CustomFormatter) from source → target
        // for every field that exists on both sides. This restores conditional row
        // formatting, color thresholds, icon decorations, etc.
        progress?.Report(new ListCopyProgress { Phase = "Copying column formatters", Processed = 0, Total = totalItems });
        int formattersCopied = 0;
        try
        {
            formattersCopied = await CopyColumnFormattersAsync(sourceList, targetList, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Column formatter copy failed for {Title} — continuing without formatters.", SafeProp(() => sourceList.Title, "?"));
        }

        // Replay views (excluding hidden + personal). Each view carries its CAML
        // query, view fields, RowLimit, Paged flag, and CustomFormatter (header /
        // footer / row JSON). Default view flag is honored.
        progress?.Report(new ListCopyProgress { Phase = "Copying views", Processed = 0, Total = totalItems });
        int viewsCopied = 0;
        try
        {
            viewsCopied = await CopyViewsAsync(sourceList, targetList, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "View copy failed for {Title} — continuing without view replay.", SafeProp(() => sourceList.Title, "?"));
        }

        // Detect a PowerApps-customized form on the source list. We can't auto-port
        // the canvas app cross-tenant — that needs the Power Platform / Dataverse
        // export-import API — but we surface a clear actionable warning so the user
        // can re-customize forms on target.
        var powerAppsWarning = DetectPowerAppsCustomization(sourceList);

        var errors = new List<string>();
        int copied = 0, failed = 0, skipped = 0, processed = 0;

        if (!options.CopyItems)
        {
            _logger.LogInformation("CopyItems=false — schema-only migration; skipping {Total} source items.", totalItems);
            progress?.Report(new ListCopyProgress
            {
                Phase = "Schema-only — items skipped",
                Processed = 0,
                Total = 0,
            });
            return BuildResult(copied, failed, totalItems, stopwatch.Elapsed, errors, BuildTargetUrl(job, isLibrary, targetList.Title),
                viewsCopied: viewsCopied, formattersCopied: formattersCopied, powerAppsNote: powerAppsWarning,
                fieldsCreated: schemaResult.Created, fieldsSkipped: schemaResult.Skipped, fieldsFailed: schemaResult.Failed);
        }

        // Pre-load source SiteUsers so we can resolve IFieldUserValue.LookupId →
        // LoginName ourselves. Touching IFieldUserValue.Principal directly throws
        // "Property Principal was not yet loaded" — PnP.Core 1.13 doesn't hydrate
        // that nested entity for items returned via LoadItemsByCamlQueryAsync.
        if (fieldPlan.UserFields.Count > 0)
        {
            try
            {
                await sourceCtx.Web.LoadAsync(w => w.SiteUsers.QueryProperties(
                    u => u.Id, u => u.LoginName, u => u.Mail, u => u.Title)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to pre-load source SiteUsers; user fields will fall back to display name.");
            }
        }

        var tenantKey = job.Target.SiteUrl.Host;

        // ===== PAGED ITEMS COPY =====
        // SharePoint caps a single non-paged CAML response at 5000 rows (the list-view
        // threshold). For lists above that, we issue successive paged calls using
        // <RowLimit Paged='TRUE'> and propagate the position cursor in CamlQueryOptions.
        // The cursor is exposed via PnP.Core's CamlQueryOptions.PagingInfo round-trip:
        // it's set on the next request, and updated by PnP after each call.
        // Page size 1000 — small enough to keep memory bounded and progress UI responsive,
        // large enough to amortize the per-page round-trip cost.
        const int pageSize = 1000;
        string? pagingInfo = null;
        bool stopOuter = false;

        do
        {
            cancellationToken.ThrowIfCancellationRequested();

            var camlXml = $@"<View Scope='RecursiveAll'><RowLimit Paged='TRUE'>{pageSize}</RowLimit></View>";

            try
            {
                var queryOptions = new CamlQueryOptions
                {
                    ViewXml = camlXml,
                    PagingInfo = pagingInfo,
                };
                await sourceList.LoadItemsByCamlQueryAsync(queryOptions).ConfigureAwait(false);
                // PnP.Core 1.15 writes the next page cursor back into the same options
                // object (PagingInfo, renamed from ListItemCollectionPosition in 1.13)
                // when there's more data to fetch — null or empty when we've reached
                // the last page.
                pagingInfo = queryOptions.PagingInfo;
            }
            catch (Exception ex)
            {
                // If paged CAML isn't supported (older PnP.Core, oddly-templated list,
                // or the cursor became invalid), fall back to a single non-paged shot
                // so the user at least gets the first 5000 items.
                _logger.LogWarning(ex,
                    "Paged CAML failed on '{Title}' — falling back to single 5000-item shot.",
                    SafeProp(() => sourceList.Title, "?"));
                await sourceList.LoadItemsByCamlQueryAsync(
                    "<View Scope='RecursiveAll'><RowLimit>5000</RowLimit></View>").ConfigureAwait(false);
                pagingInfo = null;
            }

            int pageCount = 0;
            foreach (var item in sourceList.Items.AsEnumerable())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (processed >= options.MaxItems)
                {
                    stopOuter = true;
                    break;
                }
                pageCount++;
                processed++;

                // Per-tenant rate limiting before each item.
                await _throttling.WaitForSlotAsync(tenantKey, cancellationToken).ConfigureAwait(false);

                var label = TryGetItemString(item, isLibrary ? "FileLeafRef" : null)
                    ?? item.Title
                    ?? $"Item #{item.Id}";
                try
                {
                    if (isLibrary)
                    {
                        await CopyFileItemAsync(job, sourceCtx, targetCtx, sourceListId, targetList, item, fieldPlan, options, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        await CopyListItemAsync(job, sourceCtx, targetCtx, sourceListId, targetList, item, fieldPlan, options, cancellationToken).ConfigureAwait(false);
                    }
                    copied++;
                    _throttling.NotifySuccess(tenantKey);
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
                    if (LooksLikeThrottling(ex))
                    {
                        _throttling.NotifyThrottled(tenantKey, TimeSpan.FromSeconds(30));
                        _logger.LogWarning("Throttling detected on {Tenant} — slowing the bucket for 30s.", tenantKey);
                    }
                }

                progress?.Report(new ListCopyProgress
                {
                    Phase = isLibrary ? "Copying files" : "Copying items",
                    Processed = processed,
                    Total = totalItems,
                    CurrentItem = label,
                });
            }

            // Defensive stop conditions: empty page (PnP returned 0 rows but didn't clear
            // the cursor — would loop forever) OR partial page (less than pageSize rows
            // = we're past the last page even if PnP still hands us a cursor).
            if (pageCount == 0 || pageCount < pageSize)
            {
                pagingInfo = null;
            }
        }
        while (!stopOuter && !string.IsNullOrEmpty(pagingInfo));

        _logger.LogInformation("List copy complete: copied={Copied} failed={Failed} skipped={Skipped} duration={Duration}",
            copied, failed, skipped, stopwatch.Elapsed);

        return BuildResult(copied, failed, skipped, stopwatch.Elapsed, errors, BuildTargetUrl(job, isLibrary, targetList.Title),
            viewsCopied: viewsCopied, formattersCopied: formattersCopied, powerAppsNote: powerAppsWarning,
            fieldsCreated: schemaResult.Created, fieldsSkipped: schemaResult.Skipped, fieldsFailed: schemaResult.Failed);
    }

    private static string BuildTargetUrl(Job job, bool isLibrary, string targetTitle)
    {
        // Build a navigable URL hint from the site URL + the target list title.
        // We avoid DefaultViewUrl / RootFolder.ServerRelativeUrl because PnP.Core's
        // collection-expression visitor doesn't cleanly load them — see commit history.
        var siteRoot = job.Target.SiteUrl.GetLeftPart(UriPartial.Path).TrimEnd('/');
        return $"{siteRoot}/{(isLibrary ? "" : "Lists/")}{Uri.EscapeDataString(targetTitle)}";
    }

    private static ListCopyResult BuildResult(
        int copied, int failed, int skipped, TimeSpan duration, IReadOnlyList<string> errors, string targetUrl,
        int viewsCopied = 0, int formattersCopied = 0, string? powerAppsNote = null,
        int fieldsCreated = 0, int fieldsSkipped = 0, int fieldsFailed = 0) =>
        new()
        {
            ItemsCopied = copied,
            ItemsSkipped = skipped,
            ItemsFailed = failed,
            ViewsCopied = viewsCopied,
            ColumnFormattersCopied = formattersCopied,
            FieldsCreated = fieldsCreated,
            FieldsSkipped = fieldsSkipped,
            FieldsFailed = fieldsFailed,
            PowerAppsNote = powerAppsNote,
            Duration = duration,
            Errors = errors,
            TargetListUrl = targetUrl,
        };

    /// <summary>
    /// Result of a target-list lookup/creation attempt.
    /// <list type="bullet">
    /// <item><c>List</c> = the target list reference (existing or freshly created), or null if creation failed.</item>
    /// <item><c>SkipContent</c> = true when the list already existed and the conflict policy
    ///   says don't touch its content. The caller still gets the list reference so it can
    ///   persist the source→target ListId mapping (= dependent lists' Lookup columns can
    ///   resolve), and it can run schema/extras steps idempotently if it wants.</item>
    /// </list>
    /// </summary>
    private sealed record TargetListPrep(IList? List, bool SkipContent);

    private async Task<TargetListPrep> GetOrCreateTargetListAsync(
        PnP.Core.Services.PnPContext targetCtx,
        string title,
        ListTemplateType templateType,
        ListCopyOptions options,
        CancellationToken cancellationToken)
    {
        // Same pattern as the source side: wrap the target Web.Lists load and
        // drop TemplateType (an enum) — the target tenant may host its own
        // list that triggers the PnP.Core 1.15 FORMS deserialization bug
        // (e.g. a "Form Templates" library), which would abort the WHOLE
        // copy of an unrelated source list. We only need Title + Id here to
        // detect a name clash, so the enum-typed TemplateType is dead weight.
        try
        {
            await targetCtx.Web.LoadAsync(w => w.Lists.QueryProperties(l => l.Title, l => l.Id)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Target Web.Lists load failed — falling back to the cached collection for clash detection.");
        }

        IList? existing = null;
        try
        {
            existing = targetCtx.Web.Lists.AsEnumerable()
                .FirstOrDefault(l => string.Equals(SafeProp(() => l.Title, ""), title, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not enumerate target lists for clash detection — assuming no existing list with title '{Title}'.", title);
        }

        if (existing is not null)
        {
            switch (options.OnConflict)
            {
                case ConflictPolicy.Skip:
                    // Skip CONTENT but still return the existing list so the caller can
                    // persist the ListId mapping. Without that, dependent lists' Lookup
                    // columns wouldn't be able to resolve to the existing target list.
                    _logger.LogInformation("Target list '{Title}' already exists; reusing for mapping, skipping content per Skip policy", title);
                    return new TargetListPrep(existing, SkipContent: true);
                case ConflictPolicy.Overwrite:
                    _logger.LogInformation("Target list '{Title}' exists; deleting and recreating per Overwrite policy", title);
                    await existing.DeleteAsync().ConfigureAwait(false);
                    break;
                case ConflictPolicy.Rename:
                    title = $"{title}-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}";
                    break;
                case ConflictPolicy.VersionedMerge:
                    return new TargetListPrep(existing, SkipContent: false);
            }
        }

        var created = await targetCtx.Web.Lists.AddAsync(title, templateType).ConfigureAwait(false);
        return new TargetListPrep(created, SkipContent: false);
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
        PnP.Core.Services.PnPContext sourceCtx,
        PnP.Core.Services.PnPContext targetCtx,
        Guid sourceListId,
        IList targetList,
        IListItem sourceItem,
        FieldPlan plan,
        ListCopyOptions options,
        CancellationToken cancellationToken)
    {
        // Item creation must succeed for the row to count as copied; if it does, the
        // row exists on target. Subsequent enrichment steps (user / lookup / history)
        // are best-effort — a missing principal mapping or a flaky PnP property load
        // shouldn't roll back an otherwise valid item.
        var simpleValues = BuildSimpleValueDictionary(sourceItem, plan);
        var newItem = await AddItemWithFallbackAsync(targetList, simpleValues, cancellationToken).ConfigureAwait(false);
        await PersistItemIdMappingAsync(job.Id, sourceListId, sourceItem.Id, newItem.Id, cancellationToken).ConfigureAwait(false);

        try
        {
            await ApplyUserFieldsAsync(job, sourceCtx, targetCtx, newItem, sourceItem, plan, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "User-field enrichment failed for item {Id} on list {List}; item kept.", newItem.Id, targetList.Title);
        }

        try
        {
            await ApplyLookupFieldsAsync(job, newItem, sourceItem, plan, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Lookup-field enrichment failed for item {Id} on list {List}; item kept.", newItem.Id, targetList.Title);
        }

        if (options.PreserveAuthorEditor)
        {
            try
            {
                await PreserveAuthorAndDatesAsync(job, sourceCtx, targetCtx, targetList, newItem, sourceItem, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Author/Editor/Created/Modified preservation failed for item {Id}; item kept with target defaults.", newItem.Id);
            }
        }
    }

    /// <summary>
    /// Wraps <c>IListItemCollection.AddAsync(Dictionary)</c> with a fallback for PnP.Core
    /// 1.13's per-list "Property AutoIndexed was not yet loaded" error, which fires from
    /// internal field-metadata validation inside <c>AddAsync</c> even after we explicitly
    /// QueryProperties the property. The fallback creates an empty item first, then
    /// assigns each value through the item indexer (which uses a different code path that
    /// doesn't hit the same validation), then UpdateAsyncs. Per-field assignment is
    /// itself defensive: a single problem field is skipped instead of aborting the row.
    /// </summary>
    private async Task<IListItem> AddItemWithFallbackAsync(IList targetList, Dictionary<string, object> values, CancellationToken cancellationToken)
    {
        try
        {
            return await targetList.Items.AddAsync(values).ConfigureAwait(false);
        }
        catch (Exception ex) when (
            (ex.Message?.Contains("not yet loaded", StringComparison.OrdinalIgnoreCase) ?? false))
        {
            _logger.LogDebug(ex,
                "AddAsync(values) failed with 'not yet loaded' on list {Title} — falling back to empty Add + indexer Update.",
                SafeProp(() => targetList.Title, "?"));

            // Title is required for plain lists — seed it from the values dict if present
            // so the empty-Add doesn't create an item with no Title at all.
            var seed = values.TryGetValue("Title", out var t) && t is not null
                ? new Dictionary<string, object> { ["Title"] = t }
                : new Dictionary<string, object>();
            var newItem = await targetList.Items.AddAsync(seed).ConfigureAwait(false);

            bool dirty = false;
            foreach (var (k, v) in values)
            {
                if (k == "Title" && seed.ContainsKey("Title"))
                {
                    continue;
                }
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    newItem[k] = v;
                    dirty = true;
                }
                catch (Exception fieldEx)
                {
                    _logger.LogDebug(fieldEx, "Skipping field {Field} on fallback path", k);
                }
            }
            if (dirty)
            {
                try
                {
                    await newItem.UpdateAsync().ConfigureAwait(false);
                }
                catch (Exception updEx)
                {
                    _logger.LogWarning(updEx, "Fallback UpdateAsync failed — item kept with whatever values landed.");
                }
            }
            return newItem;
        }
    }

    private static Dictionary<string, object> BuildSimpleValueDictionary(IListItem sourceItem, FieldPlan plan)
    {
        var values = new Dictionary<string, object>();
        foreach (var fieldName in plan.SimpleFields)
        {
            var raw = TryGetItemValue(sourceItem, fieldName);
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

    /// <summary>
    /// PnP.Core's IListItem indexer throws "Property X does not exist in this entity"
    /// when a field is absent from the item's loaded values (typical for type-specific
    /// fields like FileLeafRef on a non-library list, or any field the CAML view didn't
    /// hydrate). Read defensively so a missing field doesn't blow up the whole copy.
    /// </summary>
    private static object? TryGetItemValue(IListItem item, string fieldName)
    {
        try
        {
            return item[fieldName];
        }
        catch (Exception ex) when (
            (ex.Message?.Contains("does not exist in this entity", StringComparison.OrdinalIgnoreCase) ?? false)
            || (ex.Message?.Contains("not yet loaded", StringComparison.OrdinalIgnoreCase) ?? false))
        {
            return null;
        }
    }

    private static string? TryGetItemString(IListItem item, string? fieldName) =>
        string.IsNullOrEmpty(fieldName) ? null : TryGetItemValue(item, fieldName)?.ToString();

    /// <summary>
    /// Resolve a source-side <see cref="IFieldUserValue"/> to a stable identity key
    /// (LoginName or Mail) without touching <c>u.Principal</c>. PnP.Core 1.13 fails
    /// to hydrate the nested <c>Principal</c> entity for items returned via CAML
    /// queries, so we look the user up via the pre-loaded source SiteUsers
    /// collection by its <see cref="IFieldUserValue.LookupId"/> instead.
    /// </summary>
    private static string? ResolveSourcePrincipalKey(PnP.Core.Services.PnPContext sourceCtx, IFieldUserValue u)
    {
        // PnP.Core 1.15 throws "property X was not yet loaded" on bare access to
        // LookupId / LookupValue for IFieldUserValue instances from CAML-loaded
        // items. Read each defensively so one un-hydrated row doesn't fail the
        // whole field copy.
        int lookupId = SafeProp(() => u.LookupId, 0);
        if (lookupId > 0)
        {
            try
            {
                var su = sourceCtx.Web.SiteUsers.AsEnumerable().FirstOrDefault(x => x.Id == lookupId);
                if (su is not null)
                {
                    return !string.IsNullOrEmpty(su.LoginName) ? su.LoginName : su.Mail;
                }
            }
            catch
            {
                // Fall through to display-name fallback below.
            }
        }
        var fallback = SafeProp(() => u.LookupValue, "");
        return string.IsNullOrEmpty(fallback) ? null : fallback;
    }

    private async Task ApplyUserFieldsAsync(
        Job job,
        PnP.Core.Services.PnPContext sourceCtx,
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
            var raw = TryGetItemValue(sourceItem, info.FieldName);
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
                var sourceKey = ResolveSourcePrincipalKey(sourceCtx, u);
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
            var raw = TryGetItemValue(sourceItem, info.FieldName);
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

    /// <summary>
    /// Replay list-level metadata (description, versioning, attachments, moderation,
    /// content-types-enabled flag, folder creation, search-crawl flag) from source to
    /// target. Single <c>UpdateAsync</c> at the end to flush all property changes.
    /// Best-effort: a non-loadable source property falls back to a sensible default
    /// instead of aborting the whole step.
    /// </summary>
    private async Task ApplyListMetadataAsync(IList sourceList, IList targetList, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var changes = new List<string>();
        try
        {
            var srcDescription = SafeProp(() => sourceList.Description, "");
            if (!string.Equals(SafeProp(() => targetList.Description, ""), srcDescription, StringComparison.Ordinal))
            {
                targetList.Description = srcDescription;
                changes.Add("description");
            }
        }
        catch (Exception ex) { _logger.LogDebug(ex, "skip description"); }

        TryAssign(() => sourceList.EnableVersioning, v => targetList.EnableVersioning = v, "versioning", changes);
        TryAssign(() => sourceList.EnableMinorVersions, v => targetList.EnableMinorVersions = v, "minor-versions", changes);
        // MajorVersionLimit / MinorVersionLimit aren't exposed by IList in PnP.Core
        // 1.13 — the target list keeps SP's default cap (500 / 0). If we ever need
        // 1:1 fidelity on the cap value, it would have to go through a raw REST call.
        TryAssign(() => sourceList.ContentTypesEnabled, v => targetList.ContentTypesEnabled = v, "content-types-enabled", changes);
        TryAssign(() => sourceList.EnableModeration, v => targetList.EnableModeration = v, "moderation", changes);
        TryAssign(() => sourceList.EnableAttachments, v => targetList.EnableAttachments = v, "attachments", changes);
        TryAssign(() => sourceList.EnableFolderCreation, v => targetList.EnableFolderCreation = v, "folder-creation", changes);
        TryAssign(() => sourceList.NoCrawl, v => targetList.NoCrawl = v, "no-crawl", changes);

        if (changes.Count > 0)
        {
            try
            {
                await targetList.UpdateAsync().ConfigureAwait(false);
                _logger.LogInformation("List metadata applied: {Changes}", string.Join(", ", changes));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to flush list metadata changes — target list keeps its defaults.");
            }
        }
    }

    /// <summary>
    /// Full hierarchical IDs of root OOB content types. If the source CT id matches
    /// EXACTLY one of these, skip — the target list already has that one. Custom
    /// children (e.g., 0x010012345...) are NOT skipped here.
    /// </summary>
    private static readonly HashSet<string> OobRootContentTypeIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "0x01",         // Item
        "0x0101",       // Document
        "0x0120",       // Folder
        "0x010108",     // Wiki Page
        "0x010109",     // Web Part Page
    };

    /// <summary>
    /// Reads the source list's content types and binds matching custom CTs onto
    /// the target list via <c>AddAvailableContentTypeAsync</c>. The target site
    /// must already have these CTs in its web-level gallery (handled by
    /// <see cref="SiteSchema.SiteSchemaCopyService.CopySiteContentTypesAsync"/>).
    /// </summary>
    private async Task LinkListContentTypesAsync(IList sourceList, IList targetList, CancellationToken cancellationToken)
    {
        // Load source AND target list ContentTypes here (not in the main GetByIdAsync)
        // so a deserialization failure on a tenant-specific CT — PnP.Core 1.13 trips
        // on values like "FORMS" — can be caught and skipped without aborting the
        // entire list copy.
        try
        {
            await sourceList.LoadAsync(l => l.ContentTypes.QueryProperties(c => c.Id, c => c.Name, c => c.Group)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not load source list content types — skipping CT binding for list {Title}.", SafeProp(() => sourceList.Title, "?"));
            return;
        }
        try
        {
            await targetList.LoadAsync(l => l.ContentTypes.QueryProperties(c => c.Id, c => c.Name)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not load target list content types — skipping CT binding.");
            return;
        }

        var existingTargetCtIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in targetList.ContentTypes.AsEnumerable())
        {
            var id = SafeProp(() => t.Id ?? "", "");
            if (!string.IsNullOrEmpty(id))
            {
                existingTargetCtIds.Add(id);
            }
        }

        int linked = 0;
        foreach (var sct in sourceList.ContentTypes.AsEnumerable())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var ctId = SafeProp(() => sct.Id ?? "", "");
            if (string.IsNullOrEmpty(ctId))
            {
                continue;
            }
            if (OobRootContentTypeIds.Contains(ctId))
            {
                // The target list already has its OOB defaults; binding the same id
                // again would be a no-op or a SP rejection.
                continue;
            }
            if (existingTargetCtIds.Contains(ctId))
            {
                continue;
            }
            try
            {
                await targetList.ContentTypes.AddAvailableContentTypeAsync(ctId).ConfigureAwait(false);
                linked++;
                _logger.LogInformation("Linked content type {Id} ({Name}) to target list {List}",
                    ctId, SafeProp(() => sct.Name, ""), SafeProp(() => targetList.Title, ""));
            }
            catch (Exception ex)
            {
                // Promote to Warning + collect for surfacing in the result so the user
                // sees in the journal that a CT binding failed, instead of having to
                // open the file logs after a silent failure.
                _logger.LogWarning(ex,
                    "Could not link CT {Id} ({Name}) to list {List} — typically means the web-level CT exists but in a state that can't be added (different parent ID, or the SP REST endpoint refused the add).",
                    ctId, SafeProp(() => sct.Name, ""), SafeProp(() => targetList.Title, ""));
            }
        }
        if (linked > 0)
        {
            _logger.LogInformation("Bound {Count} custom content type(s) to list '{Title}'", linked, SafeProp(() => targetList.Title, ""));
        }
    }

    private static void TryAssign(Func<bool> source, Action<bool> targetSetter, string label, List<string> changes)
    {
        try
        {
            var v = source();
            targetSetter(v);
            changes.Add(label);
        }
        catch
        {
            // Property not loaded on source; skip silently — we can't compare without it.
        }
    }

    /// <summary>
    /// Re-apply the source item's Author / Editor / Created / Modified to the freshly
    /// created target item using <c>UpdateOverwriteVersionAsync</c> so SP doesn't
    /// auto-stamp them with the migration runner's identity / current time.
    ///
    /// Author / Editor are resolved through the per-job user mapping (same path as
    /// regular User fields). If a principal has no mapping, that side is left at the
    /// SP-default (= the runner) — better than leaving the item unmodified.
    /// </summary>
    private async Task PreserveAuthorAndDatesAsync(
        Job job,
        PnP.Core.Services.PnPContext sourceCtx,
        PnP.Core.Services.PnPContext targetCtx,
        IList targetList,
        IListItem targetItem,
        IListItem sourceItem,
        CancellationToken cancellationToken)
    {
        bool dirty = false;

        // Authoring dates — copy verbatim if present.
        var srcCreated = TryGetItemValue(sourceItem, "Created");
        if (srcCreated is not null)
        {
            targetItem["Created"] = srcCreated;
            dirty = true;
        }
        var srcModified = TryGetItemValue(sourceItem, "Modified");
        if (srcModified is not null)
        {
            targetItem["Modified"] = srcModified;
            dirty = true;
        }

        // Author / Editor — resolve source principal → mapped target user,
        // then build a IFieldUserValue against the target list's field instance.
        var targetFieldsByName = targetList.Fields.AsEnumerable()
            .Select(f => (Field: f, Name: SafeProp(() => f.InternalName, "")))
            .Where(t => !string.IsNullOrEmpty(t.Name))
            .ToDictionary(t => t.Name, t => t.Field, StringComparer.OrdinalIgnoreCase);

        if (await TryResolveTargetUserIdAsync(job, sourceCtx, targetCtx, sourceItem, "Author", cancellationToken).ConfigureAwait(false) is { } authorTargetId
            && targetFieldsByName.TryGetValue("Author", out var authorField))
        {
            targetItem["Author"] = targetItem.NewFieldUserValue(authorField, authorTargetId);
            dirty = true;
        }
        if (await TryResolveTargetUserIdAsync(job, sourceCtx, targetCtx, sourceItem, "Editor", cancellationToken).ConfigureAwait(false) is { } editorTargetId
            && targetFieldsByName.TryGetValue("Editor", out var editorField))
        {
            targetItem["Editor"] = targetItem.NewFieldUserValue(editorField, editorTargetId);
            dirty = true;
        }

        if (dirty)
        {
            // UpdateOverwriteVersion: bypasses version increment AND lets the
            // server accept Author / Editor / Created / Modified writes that
            // are normally read-only.
            await targetItem.UpdateOverwriteVersionAsync().ConfigureAwait(false);
        }
    }

    private async Task<int?> TryResolveTargetUserIdAsync(
        Job job,
        PnP.Core.Services.PnPContext sourceCtx,
        PnP.Core.Services.PnPContext targetCtx,
        IListItem sourceItem,
        string fieldName,
        CancellationToken cancellationToken)
    {
        if (TryGetItemValue(sourceItem, fieldName) is not IFieldUserValue u)
        {
            return null;
        }
        var sourceKey = ResolveSourcePrincipalKey(sourceCtx, u);
        if (string.IsNullOrEmpty(sourceKey))
        {
            return null;
        }
        var mapping = await _mappings.ResolveAsync(job.Id, MappingType.User, sourceKey, cancellationToken).ConfigureAwait(false);
        if (mapping is null || mapping.Status == MappingStatus.Unresolved || string.IsNullOrEmpty(mapping.TargetKey))
        {
            return null;
        }
        try
        {
            var targetUser = await targetCtx.Web.EnsureUserAsync(mapping.TargetKey).ConfigureAwait(false);
            return targetUser.Id;
        }
        catch
        {
            return null;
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

        // Compute the path inside the library so subfolders are recreated on target
        // instead of every file being dumped at the library root.
        // FileRef format: /sites/SITE/LIBRARY/[SubFolder/...]/Leaf
        // For folders the leaf IS the folder itself; for files the leaf is the filename.
        var libRelative = ExtractLibraryRelativePath(fileServerRelativeUrl, job.Source.SiteUrl);

        if (string.Equals(sourceItem["FSObjType"]?.ToString(), "1", StringComparison.Ordinal))
        {
            // Folder item: recreate full path under target root (idempotent — existing
            // intermediate folders are reused, missing ones are created).
            await EnsureTargetFolderAsync(targetList.RootFolder, libRelative, cancellationToken).ConfigureAwait(false);
            return;
        }

        // For a file, separate parent path from the leaf so we can ensure the
        // parent folder hierarchy before uploading the file content.
        var parentRel = libRelative.Length > fileLeafRef!.Length
            ? libRelative[..^(fileLeafRef.Length + 1)] // strip "/leaf"
            : "";
        var targetParent = await EnsureTargetFolderAsync(targetList.RootFolder, parentRel, cancellationToken).ConfigureAwait(false);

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
                    await targetParent.Files.AddAsync(fileLeafRef!, versionStream, overwrite: true).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not walk versions for {File} — falling back to current version only", fileLeafRef);
            }
        }

        await using var stream = await sourceFile.GetContentAsync(true).ConfigureAwait(false);
        var newFile = await targetParent.Files.AddAsync(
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
            try
            {
                await ApplyUserFieldsAsync(job, sourceCtx, targetCtx, newItem, sourceItem, plan, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "User-field enrichment failed for {File}; file kept.", fileLeafRef);
            }
            try
            {
                await ApplyLookupFieldsAsync(job, newItem, sourceItem, plan, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Lookup-field enrichment failed for {File}; file kept.", fileLeafRef);
            }
            if (options.PreserveAuthorEditor)
            {
                try
                {
                    await PreserveAuthorAndDatesAsync(job, sourceCtx, targetCtx, targetList, newItem, sourceItem, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Author/Editor/Created/Modified preservation failed for {File}; file kept with target defaults.", fileLeafRef);
                }
            }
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

    /// <summary>
    /// Convert a SharePoint file/folder server-relative URL into a path relative to its
    /// containing library's root, so we can recreate the same hierarchy on target.
    ///
    /// FileRef format: <c>/sites/SITE/LibraryUrlName/[SubFolder/...]/Leaf</c>. We strip
    /// the site path (taken from the source connection) and the first segment after it
    /// (the library URL name — may differ from the list Title for special libraries
    /// like "Documents partagés" / "Shared Documents"). What remains is the path inside
    /// the library: <c>SubFolder/Leaf</c> or simply <c>Leaf</c> for items at the root.
    /// </summary>
    private static string ExtractLibraryRelativePath(string fileRef, Uri sourceSiteUrl)
    {
        if (string.IsNullOrEmpty(fileRef))
        {
            return "";
        }
        var sitePath = sourceSiteUrl.AbsolutePath.TrimEnd('/');
        var work = fileRef;
        if (sitePath.Length > 0 && work.StartsWith(sitePath, StringComparison.OrdinalIgnoreCase))
        {
            work = work[sitePath.Length..];
        }
        work = work.TrimStart('/');
        var firstSlash = work.IndexOf('/');
        if (firstSlash < 0)
        {
            // FileRef points directly at the library root with no leaf — unusual; keep as-is.
            return "";
        }
        return work[(firstSlash + 1)..];
    }

    /// <summary>
    /// Walk a forward-slash path and ensure each folder segment exists on target,
    /// creating missing ones. Returns the deepest folder. Empty / null path returns
    /// the root unchanged.
    /// </summary>
    private async Task<IFolder> EnsureTargetFolderAsync(IFolder root, string? relativePath, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return root;
        }
        var segments = relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var current = root;
        foreach (var segment in segments)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await current.LoadAsync(f => f.Folders.QueryProperties(sf => sf.Name)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to load subfolders under {Folder}; assuming none and creating {Segment}",
                    SafeProp(() => current.Name, "?"), segment);
            }
            IFolder? existing = null;
            try
            {
                existing = current.Folders.AsEnumerable()
                    .FirstOrDefault(f => string.Equals(SafeProp(() => f.Name, ""), segment, StringComparison.OrdinalIgnoreCase));
            }
            catch
            {
                existing = null;
            }
            if (existing is not null)
            {
                current = existing;
                continue;
            }
            try
            {
                current = await current.Folders.AddAsync(segment).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to create folder segment '{Segment}' on target; falling back to current root for downstream files.", segment);
                return current;
            }
        }
        return current;
    }

    /// <summary>
    /// Replays each source field's CustomFormatter (column-level JSON formatter) onto
    /// the matching target field. CustomFormatter isn't part of SchemaXml — SP stores
    /// it as a separate property — so the SchemaXml replay path can't carry it.
    /// </summary>
    private async Task<int> CopyColumnFormattersAsync(IList sourceList, IList targetList, CancellationToken cancellationToken)
    {
        var targetByName = targetList.Fields.AsEnumerable()
            .Select(f => (Field: f, Name: SafeProp(() => f.InternalName, "")))
            .Where(t => !string.IsNullOrEmpty(t.Name))
            .ToDictionary(t => t.Name, t => t.Field, StringComparer.OrdinalIgnoreCase);

        int copied = 0;
        foreach (var sf in sourceList.Fields.AsEnumerable())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = SafeProp(() => sf.InternalName, "");
            if (string.IsNullOrEmpty(name) || SafeProp(() => sf.Hidden, false))
            {
                continue;
            }
            var formatter = SafeProp(() => sf.CustomFormatter, "");
            if (string.IsNullOrEmpty(formatter))
            {
                continue;
            }
            if (!targetByName.TryGetValue(name, out var tf))
            {
                continue;
            }
            try
            {
                tf.CustomFormatter = formatter;
                await tf.UpdateAsync().ConfigureAwait(false);
                copied++;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to apply column formatter on {Field}", name);
            }
        }
        if (copied > 0)
        {
            _logger.LogInformation("Column formatters copied: {Count}", copied);
        }
        return copied;
    }

    /// <summary>
    /// Replays non-personal, non-hidden views from source to target. Each view brings
    /// its CAML query, view fields list, RowLimit, Paged flag, default-view marker,
    /// and CustomFormatter (header / footer / row JSON formatting).
    /// </summary>
    private async Task<int> CopyViewsAsync(IList sourceList, IList targetList, CancellationToken cancellationToken)
    {
        try
        {
            // Reload target views with the FULL property set we'll need to update
            // (not just Title/CustomFormatter). On the first pass the target list
            // has its auto-created "All Items" view; we need to overwrite its
            // ViewFields/Query/RowLimit/Paged/CustomFormatter to match source.
            await sourceList.LoadAsync(l => l.Views.QueryProperties(
                v => v.Id, v => v.Title, v => v.Hidden, v => v.PersonalView, v => v.DefaultView,
                v => v.ViewQuery, v => v.RowLimit, v => v.Paged,
                v => v.ViewFields, v => v.CustomFormatter)).ConfigureAwait(false);
            await targetList.LoadAsync(l => l.Views.QueryProperties(
                v => v.Id, v => v.Title, v => v.Hidden, v => v.DefaultView,
                v => v.ViewQuery, v => v.RowLimit, v => v.Paged,
                v => v.ViewFields, v => v.CustomFormatter)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load views for copy; skipping view replay.");
            return 0;
        }

        int created = 0, updated = 0;
        foreach (var sv in sourceList.Views.AsEnumerable())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (SafeProp(() => sv.Hidden, false) || SafeProp(() => sv.PersonalView, false))
            {
                continue;
            }
            var title = SafeProp(() => sv.Title, "");
            if (string.IsNullOrEmpty(title))
            {
                continue;
            }

            var viewFields = ExtractViewFields(sv);
            var query = SafeProp(() => sv.ViewQuery, "");
            // ViewOptions.RowLimit is int?; IView.RowLimit is uint. Read raw, convert on use.
            int? rowLimit = 30;
            try { rowLimit = Convert.ToInt32(sv.RowLimit); }
            catch { /* keep default */ }
            var paged = SafeProp(() => sv.Paged, true);
            var setDefault = SafeProp(() => sv.DefaultView, false);
            var formatter = SafeProp(() => sv.CustomFormatter, "");

            try
            {
                var existing = targetList.Views.AsEnumerable()
                    .FirstOrDefault(t => string.Equals(SafeProp(() => t.Title, ""), title, StringComparison.OrdinalIgnoreCase));

                IView newView;
                if (existing is null)
                {
                    newView = await targetList.Views.AddAsync(new ViewOptions
                    {
                        Title = title,
                        Query = query,
                        RowLimit = rowLimit,
                        Paged = paged,
                        SetAsDefaultView = setDefault,
                        ViewFields = viewFields,
                    }).ConfigureAwait(false);
                    created++;
                }
                else
                {
                    newView = existing;
                    updated++;
                }

                // Overwrite EVERY view-level property even on existing views, so the
                // default "All Items" view created with the list gets the source's
                // CAML query / column list / row limit / paging / formatting. Before
                // this we only updated CustomFormatter and the rest stayed at SP
                // defaults — that's why the target views looked wrong.
                bool dirty = false;

                if (!string.Equals(SafeProp(() => newView.ViewQuery, ""), query, StringComparison.Ordinal))
                {
                    try { newView.ViewQuery = query; dirty = true; }
                    catch (Exception ex) { _logger.LogDebug(ex, "Could not set ViewQuery on '{Title}'", title); }
                }
                try
                {
                    var currentRowLimit = newView.RowLimit;
                    if (rowLimit is { } rl && currentRowLimit != rl)
                    {
                        newView.RowLimit = rl;
                        dirty = true;
                    }
                }
                catch (Exception ex) { _logger.LogDebug(ex, "Could not set RowLimit on '{Title}'", title); }
                try
                {
                    if (newView.Paged != paged)
                    {
                        newView.Paged = paged;
                        dirty = true;
                    }
                }
                catch (Exception ex) { _logger.LogDebug(ex, "Could not set Paged on '{Title}'", title); }

                // ViewFields: clear-and-replay. Compare current vs source first so
                // a re-run on a list whose views are already aligned doesn't
                // gratuitously thrash IViewFieldCollection (which can be slow).
                var currentFields = ExtractViewFields(newView);
                if (!viewFields.SequenceEqual(currentFields, StringComparer.OrdinalIgnoreCase))
                {
                    try
                    {
                        await ReplayViewFieldsAsync(newView, viewFields, cancellationToken).ConfigureAwait(false);
                        dirty = true;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to update ViewFields on '{Title}' — view kept with previous columns.", title);
                    }
                }

                // CustomFormatter (header/footer/row JSON formatting).
                if (!string.IsNullOrEmpty(formatter) && !string.Equals(SafeProp(() => newView.CustomFormatter, ""), formatter, StringComparison.Ordinal))
                {
                    newView.CustomFormatter = formatter;
                    dirty = true;
                }

                // Default-view flip: if source says this view is the default and
                // target doesn't already, set it. SP demotes the previous default
                // automatically when another is set.
                if (setDefault && !SafeProp(() => newView.DefaultView, false))
                {
                    try { newView.DefaultView = true; dirty = true; }
                    catch (Exception ex) { _logger.LogDebug(ex, "Could not set DefaultView on '{Title}'", title); }
                }

                if (dirty)
                {
                    await newView.UpdateAsync().ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to copy view '{Title}' on list {List}", title, SafeProp(() => sourceList.Title, "?"));
            }
        }

        var total = created + updated;
        if (total > 0)
        {
            _logger.LogInformation("Views replayed: created={Created} updated={Updated}", created, updated);
        }
        return total;
    }

    /// <summary>
    /// Replay the column list of a view: remove every current field, then add the
    /// source fields back in order. We use the per-element AddViewFieldAsync API
    /// because there's no atomic "set whole list" call — the only alternative is
    /// to recreate the view from scratch, which loses its server-managed Id.
    /// </summary>
    private static async Task ReplayViewFieldsAsync(IView view, string[] desiredFields, CancellationToken cancellationToken)
    {
        // Snapshot the current fields then remove them. Iterating the live
        // IViewFieldCollection while mutating risks "collection was modified".
        var current = ExtractViewFields(view);
        foreach (var f in current)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                // PnP.Core 1.15: Add/RemoveViewFieldAsync moved from IViewFieldCollection up to IView itself.
                await view.RemoveViewFieldAsync(f).ConfigureAwait(false);
            }
            catch
            {
                // best-effort; if removal fails we'll get a duplicate add below which
                // PnP/SP usually no-ops, leaving the existing field in place.
            }
        }
        foreach (var f in desiredFields)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(f))
            {
                continue;
            }
            try
            {
                await view.AddViewFieldAsync(f).ConfigureAwait(false);
            }
            catch
            {
                // Already present, or field doesn't exist on target list — skip.
            }
        }
    }

    private static string[] ExtractViewFields(IView v)
    {
        // PnP.Core 1.15: IViewFieldCollection exposes Items (List<string>) directly.
        // Returns empty if ViewFields wasn't loaded; the caller treats that as
        // "create the view with the default field set".
        var list = new List<string>();
        try
        {
            foreach (var f in v.ViewFields.Items)
            {
                if (!string.IsNullOrEmpty(f))
                {
                    list.Add(f);
                }
            }
        }
        catch
        {
        }
        return list.ToArray();
    }

    /// <summary>
    /// Detect whether the source list has a customized form (PowerApps "Customize forms"
    /// on the modern UI). SharePoint Online serves the customization through the same
    /// /Lists/X/EditForm.aspx URL, so URL inspection alone doesn't tell us — and the
    /// list's <c>FormCustomizer</c> client-side properties aren't cleanly exposed by
    /// PnP.Core 1.13.
    ///
    /// Full duplication of a canvas app cross-tenant would require the Power Platform
    /// admin / Dataverse API (Microsoft.PowerApps.Administration.PowerShell or the
    /// /providers/Microsoft.PowerApps REST endpoints), with admin-tenant credentials
    /// for the Power Platform Connectors — out of scope of the SharePoint REST surface
    /// LINKK currently uses.
    ///
    /// For now we emit a short manual-step note that surfaces in the migration result
    /// so the user can re-customize the target list's forms by hand. Auto-detection
    /// and auto-port land in Phase 6.
    /// </summary>
    private static string? DetectPowerAppsCustomization(IList sourceList) =>
        "Si la liste source utilise un formulaire personnalisé (Power Apps « Personnaliser les formulaires ») ou une app canvas associée, " +
        "ouvre la liste cible → Intégrer → Power Apps → Personnaliser les formulaires, et recopie la logique de l'app source. " +
        "L'auto-duplication d'un canvas app nécessite l'API Power Platform (planifié Phase 6).";

    private static T SafeProp<T>(Func<T> getter, T fallback)
    {
        try { return getter(); }
        catch (Exception ex) when (
            (ex.Message?.Contains("not yet loaded", StringComparison.OrdinalIgnoreCase) ?? false)
            || string.Equals(ex.GetType().Name, "ClientException", StringComparison.Ordinal))
        {
            return fallback;
        }
    }

    /// <summary>
    /// Heuristic check on a thrown exception: does it look like a SharePoint
    /// throttling response? PnP.Core wraps the HTTP response inside a ClientException
    /// whose message tends to mention status 429 or the Retry-After header. We don't
    /// attempt to parse the actual Retry-After value — the governor's exponential
    /// pause is conservative enough.
    /// </summary>
    private static bool LooksLikeThrottling(Exception ex)
    {
        var msg = ex.Message ?? "";
        return msg.Contains("429", StringComparison.Ordinal)
            || msg.Contains("Too Many Requests", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("throttle", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("Retry-After", StringComparison.OrdinalIgnoreCase);
    }

    private sealed record UserFieldInfo(string FieldName, bool AllowMultiple);
    private sealed record LookupFieldInfo(string FieldName, Guid SourceLookupListId, bool AllowMultiple);

    private sealed record FieldPlan(
        IReadOnlyList<string> SimpleFields,
        IReadOnlyList<UserFieldInfo> UserFields,
        IReadOnlyList<LookupFieldInfo> LookupFields,
        IReadOnlyList<string> SkippedComplex,
        IReadOnlyDictionary<string, IField> TargetFieldsByName);
}
