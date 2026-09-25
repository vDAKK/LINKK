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
    private readonly System.Net.Http.IHttpClientFactory _httpFactory;
    private readonly ILogger<ListCopyService> _logger;

    public ListCopyService(
        IPnPContextProvider contexts,
        IMappingService mappings,
        IJobStore jobStore,
        TargetSchemaProvisioner schemaProvisioner,
        IThrottlingGovernor throttling,
        System.Net.Http.IHttpClientFactory httpFactory,
        ILogger<ListCopyService> logger)
    {
        _contexts = contexts;
        _mappings = mappings;
        _jobStore = jobStore;
        _schemaProvisioner = schemaProvisioner;
        _throttling = throttling;
        _httpFactory = httpFactory;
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
        ListCopyResult result;
        try
        {
            result = await CopyListInternalAsync(job, sourceListId, options, progress, stopwatch, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "List copy failed for {Id}", sourceListId);
            // Include the topmost LINKK frame AND the topmost PnP.Core frame
            // in the surfaced error so we can pinpoint which of our calls
            // tripped which PnP.Core path. Without these, "FORMS not found"
            // gives no hint about whether it was schema provisioning, item
            // iteration, view replay, etc.
            var linkkFrame = ex.StackTrace?.Split('\n')
                .Select(s => s.Trim())
                .FirstOrDefault(s => s.StartsWith("at LINKK", StringComparison.Ordinal))
                ?? "(no LINKK frame)";
            var pnpFrame = ex.StackTrace?.Split('\n')
                .Select(s => s.Trim())
                .FirstOrDefault(s => s.StartsWith("at PnP.Core", StringComparison.Ordinal))
                ?? "";
            var detail = string.IsNullOrEmpty(pnpFrame) ? linkkFrame : $"{linkkFrame}  ↳ {pnpFrame}";
            // Reset both contexts before the next list copy — exception
            // path almost always leaves PnP.Core's caches in a poisoned
            // state where Web.Lists.AsEnumerable() throws, breaking every
            // subsequent list lookup.
            try { await _contexts.ResetAsync(job.Source).ConfigureAwait(false); } catch { }
            try { await _contexts.ResetAsync(job.Target).ConfigureAwait(false); } catch { }
            return new ListCopyResult
            {
                ItemsCopied = 0,
                ItemsFailed = 0,
                ItemsSkipped = 0,
                Duration = stopwatch.Elapsed,
                Errors = [$"[{ex.GetType().Name}] {ex.Message}  @ {detail}"],
            };
        }

        // ALWAYS reset the source context after each list copy. Even
        // "successful" copies can leave the cache poisoned — for
        // example Materials' views load fires the FORMS bug and
        // returns OK after the raw-REST fallback, but the underlying
        // PnP.Core cache is now in a state where subsequent list
        // lookups (Web.Lists.AsEnumerable for Employee) throw and
        // return cache size -1. The auth provider is kept separately
        // so this is essentially free — no re-auth, no popup.
        try { await _contexts.ResetAsync(job.Source).ConfigureAwait(false); } catch { }
        return result;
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

        // Stage 1: cache-first lookup. Discovery has already populated
        // sourceCtx.Web.Lists at startup (and earlier list copies have
        // refreshed it). Hitting the cache directly avoids re-triggering
        // PnP.Core 1.15's FORMS enum-deserialization bug on subsequent
        // lists in the run — every Web.LoadAsync here re-deserialises the
        // SAME JSON response that broke the first load, even though we
        // only need Id+Title which would never trip the bug on their own.
        // Only fall back to a fresh LoadAsync when the cache is genuinely
        // empty (e.g. CopyListAsync called before Discovery).
        IList? sourceList = null;
        try
        {
            sourceList = sourceCtx.Web.Lists.AsEnumerable()
                .FirstOrDefault(l => SafeProp(() => l.Id, Guid.Empty) == sourceListId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Web.Lists cache lookup threw — will try a fresh load.");
        }

        if (sourceList is null)
        {
            // Fallback 1: refresh the Web.Lists collection. Sometimes the
            // in-memory cache empties between list copies (PnP.Core seems to
            // invalidate it under specific failure paths).
            try
            {
                await sourceCtx.Web.LoadAsync(w => w.Lists.QueryProperties(
                    l => l.Id, l => l.Title)).ConfigureAwait(false);
                sourceList = sourceCtx.Web.Lists.AsEnumerable()
                    .FirstOrDefault(l => SafeProp(() => l.Id, Guid.Empty) == sourceListId);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Web.Lists refresh failed for {Id}.", sourceListId);
            }
        }

        if (sourceList is null)
        {
            // Fallback 2: GetByIdAsync, the original FORMS-prone path. Last
            // resort — if both the cache and the collection refresh failed,
            // a per-list direct lookup might still return the IList. Any
            // FORMS exception here is caught by the outer CopyListAsync
            // wrapper, so this is a safe attempt.
            try
            {
                sourceList = await sourceCtx.Web.Lists.GetByIdAsync(sourceListId, l => l.Title).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "GetByIdAsync fallback failed for {Id}.", sourceListId);
            }
        }

        if (sourceList is null)
        {
            // Surface the cache size so the user/diagnoser can tell whether
            // Discovery genuinely never loaded this list or whether the
            // cache has gone stale. Useful for the recurring "introuvable"
            // pattern that doesn't match any obvious cause.
            int cacheSize = -1;
            try { cacheSize = sourceCtx.Web.Lists.AsEnumerable().Count(); } catch { }
            _logger.LogError("Source list {Id} not found. Cache size: {Cache}.", sourceListId, cacheSize);
            return new ListCopyResult
            {
                ItemsCopied = 0,
                ItemsSkipped = 0,
                Duration = stopwatch.Elapsed,
                Errors = [$"Liste source {sourceListId} introuvable (cache: {cacheSize} liste(s)). Probable bug PnP.Core 1.15 sur la désérialisation JSON."],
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

        // ItemsOnly mode: don't provision a new list — open the user's
        // chosen target list by ID and skip every schema/view/CT/format
        // pass below. The user has already picked which existing list
        // on target receives the items.
        TargetListPrep prep;
        if (options.Mode == ListCopyMode.ItemsOnly)
        {
            if (options.TargetListId is null || options.TargetListId.Value == Guid.Empty)
            {
                _logger.LogError("ItemsOnly mode requires options.TargetListId — none provided.");
                return new ListCopyResult
                {
                    ItemsCopied = 0,
                    ItemsSkipped = totalItems,
                    Duration = stopwatch.Elapsed,
                    Errors = ["Mode 'Items uniquement' nécessite une liste cible (TargetListId manquant)."],
                };
            }
            try
            {
                var existingTarget = await targetCtx.Web.Lists.GetByIdAsync(options.TargetListId.Value).ConfigureAwait(false);
                prep = new TargetListPrep(existingTarget, SkipContent: false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "ItemsOnly mode: target list {TargetId} not found on target site.", options.TargetListId.Value);
                return new ListCopyResult
                {
                    ItemsCopied = 0,
                    ItemsSkipped = totalItems,
                    Duration = stopwatch.Elapsed,
                    Errors = [$"Liste cible {options.TargetListId.Value:D} introuvable sur le site cible."],
                };
            }
        }
        else
        {
            prep = await GetOrCreateTargetListAsync(targetCtx, targetTitle, sourceTemplateType, options, cancellationToken).ConfigureAwait(false);
        }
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
            // Bootstrap source→target ItemId mappings by matching item Titles.
            // Without this, dependent lists' Lookup fields land empty when
            // the lookup-source list pre-existed on target (Skip policy
            // means no item-create = no PersistItemIdMapping). ShareGate-
            // equivalent of "match existing items by Title" — first match
            // wins on duplicate Titles. Best-effort: any failure here just
            // means dependent Lookups can't resolve, copy still proceeds.
            try
            {
                await BootstrapItemIdMappingByTitleAsync(
                    job, sourceCtx, targetCtx, sourceListId, targetList.Id, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex,
                    "ItemId mapping bootstrap failed for skipped list '{Title}' — dependent Lookups may land empty.",
                    SafeProp(() => targetList.Title, "?"));
            }
            return BuildResult(0, 0, totalItems, stopwatch.Elapsed, [], BuildTargetUrl(job, isLibrary, targetList.Title));
        }

        // Schema / CT / metadata phases are skipped in ItemsOnly mode —
        // user has chosen an existing target list and explicitly wants
        // only items to flow. The fieldPlan still has to be computed
        // because the items copy needs source→target field mapping.
        var schemaResult = new TargetSchemaProvisioner.SchemaProvisioningResult(0, 0, 0);
        if (options.Mode == ListCopyMode.StructureAndContent)
        {
            // Copy list-level metadata (description, versioning settings, attachments,
            // moderation, content-types-enabled). 1:1 fidelity at the list shell level.
            progress?.Report(new ListCopyProgress { Phase = "Applying list metadata", Processed = 0, Total = totalItems });
            await ApplyListMetadataAsync(sourceList, targetList, cancellationToken).ConfigureAwait(false);

            // Pre-create any missing target field so the FieldPlan picks them up.
            progress?.Report(new ListCopyProgress { Phase = "Provisioning target schema", Processed = 0, Total = totalItems });
            schemaResult = await _schemaProvisioner.EnsureFieldsAsync(job.Id, sourceList, targetList, cancellationToken).ConfigureAwait(false);
            if (schemaResult.Created > 0)
            {
                // Reload target list fields after provisioning. Title is
                // included so ComputeFieldPlan can fall back to title-based
                // matching when source and target end up with different
                // internal names (a SP REST CreateFieldAsXml quirk that
                // sometimes URL-encodes the display name even when the
                // SchemaXml specifies an explicit Name attribute, e.g.
                // source "StartDateTime" → target "Start_x0020_date").
                await targetList.LoadAsync(l => l.Fields.QueryProperties(
                    f => f.InternalName, f => f.Title, f => f.ReadOnlyField, f => f.Hidden,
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
        }
        else
        {
            _logger.LogInformation("ItemsOnly mode for '{Title}': skipping metadata / schema / CT phases.",
                SafeProp(() => sourceList.Title, "?"));
        }

        var fieldPlan = ComputeFieldPlan(sourceList, targetList);
        _logger.LogInformation(
            "Field plan: {Simple} simple, {User} user, {Lookup} lookup fields will be copied (skipped: {Skipped}).",
            fieldPlan.SimpleFields.Count, fieldPlan.UserFields.Count, fieldPlan.LookupFields.Count, fieldPlan.SkippedComplex.Count);

        // CAML <ViewFields> assembled from the field plan. Without this PnP.Core
        // returns only the source list's DEFAULT view columns; any custom Choice
        // / DateTime / Lookup that's not in AllItems comes back un-hydrated and
        // item[fieldName] throws "Property X does not exist in this entity".
        // Our defensive null catch then drops the value, SP applies the column
        // default — that's exactly the regression where every Choice column on
        // target showed the default value instead of the source value.
        var itemsViewFieldsXml = BuildItemsViewFieldsXml(fieldPlan, isLibrary);

        // Column formatters + view replay only run in StructureAndContent
        // mode. ItemsOnly leaves the existing target list's formatters and
        // views exactly as the user has them.
        int formattersCopied = 0, viewsCopied = 0;
        if (options.Mode == ListCopyMode.StructureAndContent)
        {
            // Replay column-level JSON formatters (CustomFormatter) from source → target
            // for every field that exists on both sides. This restores conditional row
            // formatting, color thresholds, icon decorations, etc.
            progress?.Report(new ListCopyProgress { Phase = "Copying column formatters", Processed = 0, Total = totalItems });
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
            try
            {
                viewsCopied = await CopyViewsAsync(sourceList, targetList, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "View copy failed for {Title} — continuing without view replay.", SafeProp(() => sourceList.Title, "?"));
            }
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

        // ===== ITEMS COPY =====
        // For LISTS (non-library), we use raw SP REST as the PRIMARY path —
        // not a fallback. PnP.Core 1.15's per-field deserialiser walks each
        // field's TYPE METADATA (notably the ListExperience enum on the
        // parent list) when reading Choice / DateTime / Lookup / User
        // values via the IListItem indexer; that metadata access reliably
        // triggers the recurring "Requested value 'FORMS' was not found"
        // bug. Symptoms in the wild: the row lands on target with Title
        // populated and every other column empty (or, for Choice, the
        // column default applied because the field was silently dropped
        // from the POST). Reading items via raw REST returns plain JSON
        // we control end-to-end, sidestepping every per-field deser bug.
        //
        // LIBRARIES still use the PnP.Core path because file content needs
        // chunked upload via IFile.GetContentAsync + Files.AddAsync — that
        // doesn't fit a tabular REST projection.
        if (!isLibrary)
        {
            var rest = await CopyListItemsViaRawRestAsync(
                job, sourceCtx, targetCtx, sourceList, targetList,
                sourceListId, fieldPlan, options, totalItems,
                progress, tenantKey, cancellationToken).ConfigureAwait(false);
            copied = rest.Copied;
            failed = rest.Failed;
            skipped = rest.Skipped;
            processed = rest.Copied + rest.Failed + rest.Skipped;
            if (rest.Errors.Count > 0)
            {
                errors.AddRange(rest.Errors);
            }
            _logger.LogInformation("List copy complete (REST primary): copied={Copied} failed={Failed} skipped={Skipped} duration={Duration}",
                copied, failed, skipped, stopwatch.Elapsed);
            return BuildResult(copied, failed, skipped, stopwatch.Elapsed, errors, BuildTargetUrl(job, isLibrary, targetList.Title),
                viewsCopied: viewsCopied, formattersCopied: formattersCopied, powerAppsNote: powerAppsWarning,
                fieldsCreated: schemaResult.Created, fieldsSkipped: schemaResult.Skipped, fieldsFailed: schemaResult.Failed);
        }

        // ===== PAGED ITEMS COPY (libraries only — see note above) =====
        // SharePoint caps a single non-paged CAML response at 5000 rows (the list-view
        // threshold). For libraries above that, we issue successive paged calls using
        // <RowLimit Paged='TRUE'> and propagate the position cursor in CamlQueryOptions.
        // The cursor is exposed via PnP.Core's CamlQueryOptions.PagingInfo round-trip:
        // it's set on the next request, and updated by PnP after each call.
        const int pageSize = 1000;
        string? pagingInfo = null;
        bool stopOuter = false;

        do
        {
            cancellationToken.ThrowIfCancellationRequested();

            var camlXml = $@"<View Scope='RecursiveAll'>{itemsViewFieldsXml}<RowLimit Paged='TRUE'>{pageSize}</RowLimit></View>";

            bool itemsLoaded = false;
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
                itemsLoaded = true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // If paged CAML isn't supported (older PnP.Core, oddly-templated list,
                // or the cursor became invalid), fall back to a single non-paged shot
                // so the user at least gets the first 5000 items.
                _logger.LogWarning(ex,
                    "Paged CAML failed on '{Title}' — falling back to single 5000-item shot.",
                    SafeProp(() => sourceList.Title, "?"));
                try
                {
                    await sourceList.LoadItemsByCamlQueryAsync(
                        $"<View Scope='RecursiveAll'>{itemsViewFieldsXml}<RowLimit>5000</RowLimit></View>").ConfigureAwait(false);
                    pagingInfo = null;
                    itemsLoaded = true;
                }
                catch (Exception ex2) when (ex2 is not OperationCanceledException)
                {
                    // Library path: file-content streaming has no raw-REST
                    // equivalent (would need chunked upload, range parsing,
                    // version walk). Surface the error and stop — schema is
                    // already on target, content stays empty.
                    _logger.LogWarning(ex2,
                        "Both paged and non-paged CAML loads failed for library '{Title}' — files cannot be copied without PnP.Core.",
                        SafeProp(() => sourceList.Title, "?"));
                    errors.Add($"Items non chargeables ({ex2.GetType().Name}: {ex2.Message}) — la liste cible est créée mais sans contenu.");
                    stopOuter = true;
                    break;
                }
            }
            if (!itemsLoaded)
            {
                stopOuter = true;
                break;
            }

            int pageCount = 0;
            // Manual enumerator iteration with TWO catch layers because
            // PnP.Core 1.15's enum-deser bug can fire at multiple points:
            //   1. Obtaining the enumerator (Items.AsEnumerable().GetEnumerator)
            //      — the COLLECTION's materialiser runs there.
            //   2. Each MoveNext / Current — per-item lazy deser.
            // If layer 1 throws we have to abort the page entirely (we can't
            // recover the enumerator). If layer 2 throws we skip just the
            // offending item.
            IEnumerator<IListItem>? itemIter = null;
            try
            {
                itemIter = sourceList.Items.AsEnumerable().GetEnumerator();
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                // Library path: enumeration failure on the source files
                // collection. No raw-REST fallback for file content; record
                // the error and stop.
                _logger.LogWarning(ex, "Could not obtain file enumerator for library '{Title}' — content stays empty.",
                    SafeProp(() => sourceList.Title, "?"));
                errors.Add($"Items non énumérables ({ex.GetType().Name}: {ex.Message}) — la liste cible est créée mais sans contenu.");
                stopOuter = true;
                break;
            }
            using var _iterDisposer = itemIter;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (processed >= options.MaxItems)
                {
                    stopOuter = true;
                    break;
                }

                IListItem? item;
                try
                {
                    if (!itemIter.MoveNext()) break;
                    item = itemIter.Current;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    failed++;
                    errors.Add($"(item non désérialisable) : {ex.Message}");
                    _logger.LogWarning(ex, "Item enumeration failed mid-page (likely PnP.Core 1.15 enum-deser bug) — skipping this item and continuing.");
                    // Try to advance past the broken item. If MoveNext keeps
                    // throwing the SAME way for every subsequent item, give
                    // up on this page and let the outer paging loop decide.
                    try { if (!itemIter.MoveNext()) break; } catch { break; }
                    continue;
                }
                if (item is null) continue;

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

        // Diagnostic: dump source AND target field names so we can see
        // why a field that exists in both UIs ends up missing from the
        // FieldPlan (Hidden, ReadOnly, not-on-target, etc.).
        try
        {
            var sourceNames = sourceList.Fields.AsEnumerable()
                .Select(f => $"{SafeProp(() => f.InternalName, "?")}({SafeProp(() => f.FieldTypeKind, FieldType.Invalid)},h={SafeProp(() => f.Hidden, false)},ro={SafeProp(() => f.ReadOnlyField, false)})")
                .ToList();
            _logger.LogInformation("Source fields on '{List}': {Names}",
                SafeProp(() => sourceList.Title, "?"), string.Join(",", sourceNames));
            _logger.LogInformation("Target fields on '{List}' (after non-Hidden/non-RO filter): {Names}",
                SafeProp(() => targetList.Title, "?"), string.Join(",", targetByName.Keys));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Field-name diagnostic dump failed.");
        }

        // Index target fields by Title too, so source fields whose
        // InternalName mismatches target's (CreateFieldAsXml DisplayName-
        // encoding quirk) can still be paired by their friendly name.
        var targetByTitle = new Dictionary<string, IField>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in targetList.Fields.AsEnumerable())
        {
            if (SafeProp(() => f.Hidden, false) || SafeProp(() => f.ReadOnlyField, false)) continue;
            var t = SafeProp(() => f.Title, "");
            if (!string.IsNullOrEmpty(t) && !targetByTitle.ContainsKey(t)) targetByTitle[t] = f;
        }

        var simple = new List<string>();
        var user = new List<UserFieldInfo>();
        var lookup = new List<LookupFieldInfo>();
        var skipped = new List<string>();
        var sourceToTarget = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // Track which target field names are already claimed so a Title-
        // fallback match doesn't overwrite a direct InternalName match.
        // Without this, a source list with both "Category" (direct) AND
        // "Category0" (Title="Category") would map BOTH to target's
        // Category field, and the second source field's null/empty
        // value would clobber the first one's real value at write time.
        var usedTargetNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // First pass: direct InternalName matches (highest priority — the
        // source field IS the target field).
        var sourceFields = sourceList.Fields.AsEnumerable().ToList();
        var unmatched = new List<IField>();
        foreach (var f in sourceFields)
        {
            if (f.Hidden || f.ReadOnlyField || SystemFields.Skip.Contains(f.InternalName))
            {
                continue;
            }
            if (targetByName.ContainsKey(f.InternalName))
            {
                sourceToTarget[f.InternalName] = f.InternalName;
                usedTargetNames.Add(f.InternalName);
                AddToFieldPlan(f, f.InternalName, simple, user, lookup, skipped);
            }
            else
            {
                unmatched.Add(f);
            }
        }

        // Second pass: Title-based fallback for source fields that
        // didn't match by InternalName, but ONLY if the candidate
        // target field hasn't already been claimed in pass 1.
        foreach (var f in unmatched)
        {
            var srcTitle = SafeProp(() => f.Title, "");
            if (string.IsNullOrEmpty(srcTitle)) continue;
            if (!targetByTitle.TryGetValue(srcTitle, out var tFld)) continue;
            var tName = SafeProp(() => tFld.InternalName, "");
            if (string.IsNullOrEmpty(tName)) continue;
            if (usedTargetNames.Contains(tName))
            {
                _logger.LogDebug(
                    "Skipping Title fallback for source '{Src}' — target '{Tgt}' already claimed by another source field.",
                    f.InternalName, tName);
                continue;
            }
            sourceToTarget[f.InternalName] = tName;
            usedTargetNames.Add(tName);
            _logger.LogInformation(
                "Field name mismatch resolved by Title: source '{Src}' → target '{Tgt}' (Title='{Title}')",
                f.InternalName, tName, srcTitle);
            AddToFieldPlan(f, tName, simple, user, lookup, skipped);
        }

        return new FieldPlan(simple, user, lookup, skipped, targetByName, sourceToTarget);
    }

    /// <summary>
    /// Per-field-type bucketing helper used by ComputeFieldPlan's
    /// two-pass mapping. Centralised so the InternalName-direct and
    /// Title-fallback passes apply identical type rules.
    /// </summary>
    private static void AddToFieldPlan(
        IField f, string targetName,
        List<string> simple, List<UserFieldInfo> user,
        List<LookupFieldInfo> lookup, List<string> skipped)
    {
        // targetName is unused inside the helper — the caller already
        // wrote it into the source→target dictionary. Bucketing is by
        // source InternalName and FieldTypeKind only.
        _ = targetName;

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

    /// <summary>
    /// Build a CAML &lt;ViewFields&gt; block listing every field the copy
    /// pipeline will need to read on each item. Without this block, SP/PnP
    /// only hydrates the source list's DEFAULT view columns, which omits
    /// custom Choice/DateTime columns that the user added but never put in
    /// AllItems — those then come through the indexer as "not in entity"
    /// and our defensive null catch drops the value, leaving the target
    /// column blank (or, worse, populated with SP's column default).
    /// </summary>
    private static string BuildItemsViewFieldsXml(FieldPlan plan, bool isLibrary)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "ID", "Title", "ContentTypeId",
            // Author/Editor/Created/Modified are also read in the copy pass
            // (PreserveAuthorEditor + history) — request them up front so
            // we don't pay a second round-trip.
            "Author", "Editor", "Created", "Modified",
        };
        if (isLibrary)
        {
            names.Add("FileLeafRef");
            names.Add("FileRef");
            names.Add("FileDirRef");
            names.Add("FileSystemObjectType");
        }
        foreach (var f in plan.SimpleFields) names.Add(f);
        foreach (var u in plan.UserFields) names.Add(u.FieldName);
        foreach (var l in plan.LookupFields) names.Add(l.FieldName);

        var sb = new System.Text.StringBuilder();
        sb.Append("<ViewFields>");
        foreach (var name in names)
        {
            // System.Security.SecurityElement.Escape would over-escape — these
            // are SP InternalNames which by convention are [A-Za-z0-9_].
            sb.Append("<FieldRef Name='").Append(name).Append("' />");
        }
        sb.Append("</ViewFields>");
        return sb.ToString();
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
    /// Wraps <c>IListItemCollection.AddAsync(Dictionary)</c>. PnP.Core 1.15's
    /// JSON serialiser inside <c>BuildUpdateApiCallAsync</c> walks each field's
    /// metadata (notably <c>Field.AutoIndexed</c>) for any value passed in the
    /// dictionary — even when we explicitly QueryProperties those fields, the
    /// internal cache flags them "not yet loaded" the first time the new
    /// target list is touched. Result: AddAsync(valuesDict) throws on every
    /// row except those that contain only "Title".
    /// We fall back to the SharePoint REST endpoint
    /// <c>AddValidateUpdateItemUsingPath</c> directly, which is the same
    /// API PnP.Core uses internally but without the dict-side serialisation
    /// that crashes. Field values are stringified per SP REST conventions.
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
                "AddAsync(values) failed with 'not yet loaded' on list {Title} — falling back to direct AddValidateUpdateItemUsingPath REST call.",
                SafeProp(() => targetList.Title, "?"));
            return await AddItemViaValidateUpdateAsync(targetList, values, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Direct call to SharePoint's <c>AddValidateUpdateItemUsingPath</c> REST
    /// endpoint, bypassing PnP.Core's dictionary-add JSON serialisation which
    /// trips on the recurring "Property AutoIndexed was not yet loaded" bug.
    /// Sends every field value at once so the resulting item has a complete
    /// shape (vs the empty-Add+indexer fallback which only persists Title).
    /// </summary>
    /// <summary>
    /// CSOM-based item creation — the canonical ShareGate-equivalent
    /// pattern. Uses Microsoft.SharePoint.Client (CSOM) with typed field
    /// values and <c>SystemUpdate(false)</c> for audit-metadata
    /// preservation in a single round-trip:
    ///   • Simple fields are typed (DateTime, bool, int, string[], …)
    ///     so SP accepts them at face value — no string→type coercion
    ///     guesswork like the AddValidateUpdate REST surface required.
    ///   • User fields use <see cref="Microsoft.SharePoint.Client.FieldUserValue"/>
    ///     with the target LookupId resolved through EnsureUser.
    ///   • Lookup fields use <see cref="Microsoft.SharePoint.Client.FieldLookupValue"/>.
    ///   • Author / Editor / Created / Modified are committed via
    ///     <c>SystemUpdate(false)</c> — same call ShareGate makes,
    ///     bypasses the read-only enforcement on those four columns
    ///     AND skips the version increment, so target audit metadata
    ///     mirrors source exactly.
    /// Authentication piggybacks the PnP.Core MSAL session — no extra
    /// interactive sign-in popup.
    /// </summary>
    private async Task<int> AddItemViaCsomAsync(
        PnP.Core.Services.PnPContext targetCtx,
        IList targetList,
        FieldPlan fieldPlan,
        Dictionary<string, System.Text.Json.JsonElement> simpleJsonValues,
        Dictionary<string, List<string>> userClaimsByField,
        Dictionary<string, List<int>> lookupIdsByField,
        int? sourceAuthorId,
        int? sourceEditorId,
        string? sourceCreated,
        string? sourceModified,
        Dictionary<int, string> sourceUserMap,
        Job job,
        CancellationToken cancellationToken)
    {
        var accessToken = await targetCtx.AuthenticationProvider.GetAccessTokenAsync(targetCtx.Uri).ConfigureAwait(false);

        // Build the CSOM ClientContext authenticated with our existing
        // bearer. ExecutingWebRequest fires for each ExecuteQuery so the
        // header is reapplied on every batch — no need to refresh.
        using var clientContext = new Microsoft.SharePoint.Client.ClientContext(targetCtx.Uri.ToString());
        clientContext.ExecutingWebRequest += (_, e) =>
        {
            e.WebRequestExecutor.RequestHeaders["Authorization"] = "Bearer " + accessToken;
        };

        var targetListId = SafeProp(() => targetList.Id, Guid.Empty);

        // Resolve Author / Editor target claims first so we know which
        // users to EnsureUser alongside the User-field claims.
        string? authorTargetClaims = null, editorTargetClaims = null;
        if (sourceAuthorId is { } aid && sourceUserMap.TryGetValue(aid, out var srcAuthor))
        {
            var m = await _mappings.ResolveAsync(job.Id, MappingType.User, srcAuthor, cancellationToken).ConfigureAwait(false);
            if (m is { Status: not MappingStatus.Unresolved } && !string.IsNullOrEmpty(m.TargetKey))
                authorTargetClaims = ToUserClaims(m.TargetKey);
        }
        if (sourceEditorId is { } eid && sourceUserMap.TryGetValue(eid, out var srcEditor))
        {
            var m = await _mappings.ResolveAsync(job.Id, MappingType.User, srcEditor, cancellationToken).ConfigureAwait(false);
            if (m is { Status: not MappingStatus.Unresolved } && !string.IsNullOrEmpty(m.TargetKey))
                editorTargetClaims = ToUserClaims(m.TargetKey);
        }

        // === BATCH 1: Pre-resolve all the users we'll need =================
        // We do this BEFORE AddItem because EnsureUser returns a User whose
        // .Id is only known after a server round-trip — we need those IDs
        // to construct the FieldUserValue instances we'll assign in batch 2.
        var allClaims = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in userClaimsByField.Values.SelectMany(l => l)) allClaims.Add(c);
        if (!string.IsNullOrEmpty(authorTargetClaims)) allClaims.Add(authorTargetClaims!);
        if (!string.IsNullOrEmpty(editorTargetClaims)) allClaims.Add(editorTargetClaims!);

        var ensuredUsers = new Dictionary<string, Microsoft.SharePoint.Client.User>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in allClaims)
        {
            var u = clientContext.Web.EnsureUser(c);
            clientContext.Load(u, x => x.Id);
            ensuredUsers[c] = u;
        }
        if (ensuredUsers.Count > 0)
        {
            await Task.Run(() => clientContext.ExecuteQuery(), cancellationToken).ConfigureAwait(false);
        }

        // === BATCH 2: AddItem + ALL field sets + Update + ExecuteQuery =====
        // CRITICAL: every field assignment after AddItem MUST be followed
        // by Update()/UpdateOverwriteVersion() in the SAME batch, otherwise
        // the queued field updates are silently dropped. Splitting the
        // simple-field assignments across two ExecuteQuery calls (with the
        // user pre-resolution between them) was the bug that left dates /
        // choices empty on every "successfully created" item.
        var csomList = clientContext.Web.Lists.GetById(targetListId);
        var newItem = csomList.AddItem(new Microsoft.SharePoint.Client.ListItemCreationInformation());

        // Simple fields — typed values: DateTime / string / bool / int /
        // string[] (multi-choice). ConvertJsonToCsomFieldValue handles the
        // JSON→.NET coercion.
        var fieldDiagnostic = new System.Text.StringBuilder();
        foreach (var (fieldName, jsonValue) in simpleJsonValues)
        {
            var typed = ConvertJsonToCsomFieldValue(jsonValue);
            // Translate source InternalName → target InternalName for the
            // CreateFieldAsXml-quirk case. Falls back to the source name
            // unchanged when there's no mapping (most fields).
            var targetFieldName = fieldPlan.SourceToTargetName.TryGetValue(fieldName, out var mapped)
                ? mapped : fieldName;
            // Write the value even when it's null — CSOM null clears the
            // field, which is exactly what we need to override SP's
            // column default-on-create. Skipping the assignment leaves
            // the column at its <Default>...</Default> SchemaXml value
            // (e.g. Color=#008094) instead of mirroring source's empty.
            fieldDiagnostic.Append(fieldName).Append('=').Append(typed?.GetType().Name ?? "null").Append(' ');
            try { newItem[targetFieldName] = typed; }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not set CSOM field {Field} (target name {TName}, type {Type})",
                    fieldName, targetFieldName, typed?.GetType().Name ?? "null");
            }
        }
        _logger.LogInformation("CSOM AddItem on '{List}': simpleFields={Fields} userFields={UF} lookupFields={LF} preserveAudit={Audit}",
            SafeProp(() => targetList.Title, "?"),
            fieldDiagnostic.ToString().TrimEnd(),
            string.Join(",", userClaimsByField.Keys),
            string.Join(",", lookupIdsByField.Keys),
            sourceAuthorId is not null || sourceEditorId is not null
                || !string.IsNullOrEmpty(sourceCreated) || !string.IsNullOrEmpty(sourceModified));

        // User fields — resolved IDs from batch 1.
        foreach (var uf in fieldPlan.UserFields)
        {
            if (!userClaimsByField.TryGetValue(uf.FieldName, out var claimsList) || claimsList.Count == 0) continue;
            var ids = claimsList
                .Where(ensuredUsers.ContainsKey)
                .Select(c => ensuredUsers[c].Id)
                .ToArray();
            if (ids.Length == 0) continue;
            var ufTargetName = fieldPlan.SourceToTargetName.TryGetValue(uf.FieldName, out var ufm) ? ufm : uf.FieldName;
            try
            {
                if (uf.AllowMultiple)
                {
                    newItem[ufTargetName] = ids.Select(i => new Microsoft.SharePoint.Client.FieldUserValue { LookupId = i }).ToArray();
                }
                else
                {
                    newItem[ufTargetName] = new Microsoft.SharePoint.Client.FieldUserValue { LookupId = ids[0] };
                }
            }
            catch (Exception ex) { _logger.LogDebug(ex, "Could not set CSOM user field {Field}", ufTargetName); }
        }

        // Lookup fields.
        foreach (var lf in fieldPlan.LookupFields)
        {
            if (!lookupIdsByField.TryGetValue(lf.FieldName, out var ids) || ids.Count == 0) continue;
            var lfTargetName = fieldPlan.SourceToTargetName.TryGetValue(lf.FieldName, out var lfm) ? lfm : lf.FieldName;
            try
            {
                if (lf.AllowMultiple)
                {
                    newItem[lfTargetName] = ids.Select(i => new Microsoft.SharePoint.Client.FieldLookupValue { LookupId = i }).ToArray();
                }
                else
                {
                    newItem[lfTargetName] = new Microsoft.SharePoint.Client.FieldLookupValue { LookupId = ids[0] };
                }
            }
            catch (Exception ex) { _logger.LogDebug(ex, "Could not set CSOM lookup field {Field}", lfTargetName); }
        }

        // Audit metadata.
        bool preserveAudit = sourceAuthorId is not null
                          || sourceEditorId is not null
                          || !string.IsNullOrEmpty(sourceCreated)
                          || !string.IsNullOrEmpty(sourceModified);

        if (preserveAudit)
        {
            if (!string.IsNullOrEmpty(authorTargetClaims) && ensuredUsers.TryGetValue(authorTargetClaims!, out var authUser))
            {
                try { newItem["Author"] = new Microsoft.SharePoint.Client.FieldUserValue { LookupId = authUser.Id }; }
                catch (Exception ex) { _logger.LogDebug(ex, "Could not set Author."); }
            }
            if (!string.IsNullOrEmpty(editorTargetClaims) && ensuredUsers.TryGetValue(editorTargetClaims!, out var editUser))
            {
                try { newItem["Editor"] = new Microsoft.SharePoint.Client.FieldUserValue { LookupId = editUser.Id }; }
                catch (Exception ex) { _logger.LogDebug(ex, "Could not set Editor."); }
            }
            if (DateTime.TryParse(sourceCreated, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var createdDt))
            {
                try { newItem["Created"] = createdDt; }
                catch (Exception ex) { _logger.LogDebug(ex, "Could not set Created."); }
            }
            if (DateTime.TryParse(sourceModified, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var modifiedDt))
            {
                try { newItem["Modified"] = modifiedDt; }
                catch (Exception ex) { _logger.LogDebug(ex, "Could not set Modified."); }
            }

            // UpdateOverwriteVersion — CSOM equivalent of ShareGate's
            // SystemUpdate(false). Accepts writes to the four
            // normally-read-only audit columns AND skips version bump.
            newItem.UpdateOverwriteVersion();
        }
        else
        {
            newItem.Update();
        }

        clientContext.Load(newItem, i => i.Id);

        try
        {
            await Task.Run(() => clientContext.ExecuteQuery(), cancellationToken).ConfigureAwait(false);
        }
        catch (Microsoft.SharePoint.Client.ServerException csomEx)
        {
            // Pull every diagnostic property — Type / Code / Trace alone
            // didn't disambiguate the Materials failure (just generic
            // SPException E_FAIL). ServerStackTrace and ServerErrorValue
            // sometimes carry the real cause (specific field, validation
            // rule, etc.). We also dump the field names we tried to set
            // so the next failure tells us *which column* SP choked on.
            _logger.LogWarning(
                "CSOM AddItem failed on list {List}: {Message} | TypeName={Type} Code={Code} Trace={Trace} | SimpleFields=[{Simple}] UserFields=[{User}] LookupFields=[{Lookup}] | ServerStack={Stack}",
                SafeProp(() => targetList.Title, "?"),
                csomEx.Message,
                csomEx.ServerErrorTypeName,
                csomEx.ServerErrorCode,
                csomEx.ServerErrorTraceCorrelationId,
                string.Join(",", simpleJsonValues.Keys),
                string.Join(",", userClaimsByField.Keys),
                string.Join(",", lookupIdsByField.Keys),
                csomEx.ServerStackTrace);

            // Title-only retry to distinguish per-field vs list-level failure.
            using (var retryContext = new Microsoft.SharePoint.Client.ClientContext(targetCtx.Uri.ToString()))
            {
                retryContext.ExecutingWebRequest += (_, e) =>
                {
                    e.WebRequestExecutor.RequestHeaders["Authorization"] = "Bearer " + accessToken;
                };
                var retryList = retryContext.Web.Lists.GetById(targetListId);
                var retryItem = retryList.AddItem(new Microsoft.SharePoint.Client.ListItemCreationInformation());
                if (simpleJsonValues.TryGetValue("Title", out var titleEl)
                    && titleEl.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    retryItem["Title"] = titleEl.GetString();
                }
                retryItem.Update();
                retryContext.Load(retryItem, i => i.Id);
                try
                {
                    await Task.Run(() => retryContext.ExecuteQuery(), cancellationToken).ConfigureAwait(false);
                    _logger.LogWarning(
                        "Title-only retry succeeded on '{List}' (Id={Id}) — original failure was per-field (one of {Simple} {User} {Lookup}).",
                        SafeProp(() => targetList.Title, "?"), retryItem.Id,
                        string.Join(",", simpleJsonValues.Keys.Where(k => !string.Equals(k, "Title", StringComparison.OrdinalIgnoreCase))),
                        string.Join(",", userClaimsByField.Keys),
                        string.Join(",", lookupIdsByField.Keys));
                    return retryItem.Id;
                }
                catch (Microsoft.SharePoint.Client.ServerException retryEx)
                {
                    _logger.LogWarning(
                        "Title-only CSOM retry ALSO failed on '{List}': {Msg} — falling back to PnP.Core.",
                        SafeProp(() => targetList.Title, "?"), retryEx.Message);
                }
            }

            // Last-resort fallback: PnP.Core's typed Add. CSOM and PnP.Core
            // use different SDK code paths; when one's "Cannot complete
            // this action" comes from a CSOM-internal validator, the other
            // can sometimes go through. We pass the values dict already
            // typed by ConvertJsonToCsomFieldValue — PnP.Core accepts the
            // same .NET types for typed columns.
            try
            {
                var pnpDict = new Dictionary<string, object>();
                pnpDict["Title"] = simpleJsonValues.TryGetValue("Title", out var tEl)
                    && tEl.ValueKind == System.Text.Json.JsonValueKind.String
                    ? (object)(tEl.GetString() ?? "")
                    : "(untitled)";
                foreach (var (k, v) in simpleJsonValues)
                {
                    if (string.Equals(k, "Title", StringComparison.OrdinalIgnoreCase)) continue;
                    var typed = ConvertJsonToCsomFieldValue(v);
                    if (typed is not null) pnpDict[k] = typed;
                }
                var added = await targetList.Items.AddAsync(pnpDict).ConfigureAwait(false);
                if (added is not null && added.Id > 0)
                {
                    _logger.LogWarning(
                        "PnP.Core fallback Add succeeded on '{List}' Id={Id} after CSOM failed.",
                        SafeProp(() => targetList.Title, "?"), added.Id);
                    return added.Id;
                }
            }
            catch (Exception pnpEx)
            {
                _logger.LogWarning(pnpEx, "PnP.Core fallback Add ALSO failed on '{List}'.", SafeProp(() => targetList.Title, "?"));
            }

            throw;
        }

        // Post-create read-back diagnostic: load the item with all its
        // field values so we can verify what actually landed server-side.
        // This is a SEPARATE batch — Load(item, i => i.FieldValues) is
        // not a valid CSOM expression; we have to do a full Load instead.
        try
        {
            clientContext.Load(newItem);
            await Task.Run(() => clientContext.ExecuteQuery(), cancellationToken).ConfigureAwait(false);

            var landedFields = new System.Text.StringBuilder();
            foreach (var fieldName in simpleJsonValues.Keys
                .Concat(userClaimsByField.Keys)
                .Concat(lookupIdsByField.Keys))
            {
                // Translate to TARGET InternalName before looking up the
                // field value — server stores values under the target's
                // internal name (which may differ from source's, e.g.
                // StartDateTime → Start_x0020_date).
                var targetName = fieldPlan.SourceToTargetName.TryGetValue(fieldName, out var mapped) ? mapped : fieldName;
                if (newItem.FieldValues.TryGetValue(targetName, out var v))
                {
                    landedFields.Append(targetName).Append('=')
                        .Append(v?.ToString() ?? "<null>").Append(' ');
                }
            }
            _logger.LogInformation("CSOM AddItem committed on '{List}' Id={Id}. Server values: {Values}",
                SafeProp(() => targetList.Title, "?"), newItem.Id, landedFields.ToString().TrimEnd());
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not read back committed field values.");
        }

        return newItem.Id;
    }

    /// <summary>
    /// Convert a JSON value (from the source-list raw REST GET) into a
    /// .NET-typed value CSOM can write directly to the corresponding
    /// SharePoint field. Strings that look like ISO-8601 dates parse to
    /// DateTime; arrays of strings become string[] (for multi-choice);
    /// JSON booleans / numbers map to bool / int / long / double.
    /// </summary>
    private static object? ConvertJsonToCsomFieldValue(System.Text.Json.JsonElement el)
    {
        switch (el.ValueKind)
        {
            case System.Text.Json.JsonValueKind.String:
                var s = el.GetString();
                if (string.IsNullOrEmpty(s)) return null;
                // ISO-8601 date detection: leading "yyyy-MM-dd[T...]". Try
                // multiple parse strategies — RoundtripKind requires a
                // timezone marker (Z or +hh:mm) which SP REST may or may
                // not include depending on the field's "DateOnly" vs
                // "DateTime" Format setting. Fall through to invariant
                // general parse for the bare-no-TZ form.
                if (s.Length >= 10 && s[4] == '-' && s[7] == '-')
                {
                    if (DateTime.TryParse(s, System.Globalization.CultureInfo.InvariantCulture,
                            System.Globalization.DateTimeStyles.RoundtripKind, out var dt1))
                    {
                        return dt1;
                    }
                    if (DateTime.TryParse(s, System.Globalization.CultureInfo.InvariantCulture,
                            System.Globalization.DateTimeStyles.None, out var dt2))
                    {
                        return dt2;
                    }
                }
                return s;
            case System.Text.Json.JsonValueKind.Number:
                if (el.TryGetInt32(out var i)) return i;
                if (el.TryGetInt64(out var l)) return l;
                return el.GetDouble();
            case System.Text.Json.JsonValueKind.True: return true;
            case System.Text.Json.JsonValueKind.False: return false;
            case System.Text.Json.JsonValueKind.Array:
                // Multi-choice (or any string array) → string[]. SP's
                // CSOM field setter accepts string[] for MultiChoice.
                var arr = new List<string>();
                foreach (var v in el.EnumerateArray())
                {
                    if (v.ValueKind == System.Text.Json.JsonValueKind.String)
                        arr.Add(v.GetString() ?? "");
                }
                return arr.Count > 0 ? arr.ToArray() : null;
            case System.Text.Json.JsonValueKind.Object:
                // Verbose-mode multi-value envelope: { __metadata, results: [...] }.
                // Pull the inner array — string[] for multi-choice.
                if (el.TryGetProperty("results", out var results)
                    && results.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    var arr2 = new List<string>();
                    foreach (var v in results.EnumerateArray())
                    {
                        if (v.ValueKind == System.Text.Json.JsonValueKind.String)
                            arr2.Add(v.GetString() ?? "");
                    }
                    return arr2.Count > 0 ? arr2.ToArray() : null;
                }
                return null;
            default:
                return null;
        }
    }

    private async Task<IListItem> AddItemViaValidateUpdateAsync(IList targetList, Dictionary<string, object> values, CancellationToken cancellationToken)
    {
        // Filter once and reuse for both code paths below.
        var cleanValues = values
            .Where(kvp => kvp.Value is not null)
            .Where(kvp => !SystemFieldsBlacklist.Contains(kvp.Key))
            .Where(kvp => !IsODataAnnotation(kvp.Key))
            .ToDictionary(kvp => kvp.Key, kvp => kvp.Value);

        // PRIMARY: PnP.Core IListItemCollection.AddAsync(dict). Internally
        // posts to /Items with a typed entity body — much simpler than
        // AddValidateUpdateItemUsingPath, no FolderPath / formValues quirks.
        // The historical "AutoIndexed not yet loaded" bug fired on SOURCE
        // lists touched by FORMS; target lists we provisioned ourselves are
        // typically clean, so this path succeeds for the common case.
        try
        {
            var added = await targetList.Items.AddAsync(cleanValues).ConfigureAwait(false);
            if (added is not null && added.Id > 0)
            {
                return added;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception primaryEx)
        {
            _logger.LogDebug(primaryEx, "PnP Items.AddAsync failed on '{Title}' — falling back to raw REST AddValidateUpdateItemUsingPath.",
                SafeProp(() => targetList.Title, "?"));
        }

        // FALLBACK: raw REST AddValidateUpdateItemUsingPath. Used when
        // PnP.Core's typed-entity Add hits a deser bug on the target list
        // (rare on fresh lists, common when the target has copied custom
        // CTs that exposed PnP.Core to FORMS during the dict serialisation).
        var formValues = cleanValues
            .Select(kvp => new { FieldName = kvp.Key, FieldValue = StringifyForRest(kvp.Value) })
            .ToList();

        var listId = SafeProp(() => targetList.Id, Guid.Empty);
        var ctx = targetList.PnPContext;

        // V4 modern body shape: flat formValues array, no FolderPath,
        // no __metadata wrappers. SP defaults to the list root folder
        // when FolderPath is absent. The journey to this shape is
        // documented in the issue log; in short, every other variant
        // we tried produced a worse error.
        var body = new
        {
            bNewDocumentUpdate = false,
            listItemCreateInfo = new { UnderlyingObjectType = 0 },
            formValues,
        };
        var json = System.Text.Json.JsonSerializer.Serialize(body);

        var apiUrl = $"{ctx.Uri.GetLeftPart(UriPartial.Path).TrimEnd('/')}/_api/Web/Lists(guid'{listId:D}')/AddValidateUpdateItemUsingPath";

        using var http = _httpFactory.CreateClient("LinkkRest");
        using var req = new HttpRequestMessage(HttpMethod.Post, apiUrl);
        // V4 modern (no odata.metadata parameter, no odata=verbose). SP's
        // request parser on this endpoint expects formValues as a FLAT
        // array — explicitly: { "formValues": [ {FieldName, FieldValue}, … ] }.
        // The V3 wrapper { results: […] } trips OData with "StartArray was
        // expected" because the parser still uses V4 array deserialisation
        // even when Accept asks for verbose.
        req.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Add("OData-Version", "");
        req.Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");

        // Use AuthenticateRequestAsync (the same call PnP.Core uses internally)
        // — it adds the bearer token from the cached MSAL session WITHOUT
        // re-prompting. Manual GetAccessTokenAsync(uri) with a stripped URL
        // can miss the cache and trigger interactive auth — that's what made
        // the user see a re-login popup mid-migration on the previous attempt.
        await ctx.AuthenticationProvider.AuthenticateRequestAsync(ctx.Uri, req).ConfigureAwait(false);

        using var resp = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
        var responseBody = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            // Log the exact JSON we sent so we can see why SP rejected it.
            // "Cannot complete this action" is SP's catch-all for malformed
            // listItemCreateInfo / FolderPath / form values; only the body
            // tells us which.
            _logger.LogWarning(
                "AddValidateUpdateItemUsingPath POST failed. URL={Url}. Body={Body}. Response={Response}",
                apiUrl, json, responseBody);
            throw new InvalidOperationException(
                $"AddValidateUpdateItemUsingPath returned {(int)resp.StatusCode}: {responseBody}");
        }

        // Response shape: { value: [ { ErrorMessage, FieldName, FieldValue, HasException, ItemId } ] }
        // We need ItemId from any entry (all entries share the same item id).
        int newItemId = ExtractItemIdFromValidateUpdateResponse(responseBody);
        if (newItemId <= 0)
        {
            throw new InvalidOperationException(
                $"AddValidateUpdateItemUsingPath did not return a valid ItemId. Response: {responseBody}");
        }

        // Per-field validation errors: SP returns 200 OK even when individual
        // fields failed validation (HasException=true). The item lands with
        // those columns blank. Surface each failure as a debug log so we can
        // diagnose date/choice/lookup formatting regressions row-by-row
        // without aborting the whole row.
        LogFieldValidationFailures(responseBody, SafeProp(() => targetList.Title, "?"), newItemId);

        // Re-fetch via PnP.Core so the caller gets an IListItem — the user-
        // and lookup-field patches downstream need the typed reference.
        var item = await targetList.Items.GetByIdAsync(newItemId).ConfigureAwait(false);
        return item;
    }

    /// <summary>
    /// Walks the AddValidateUpdateItemUsingPath response for entries with
    /// HasException=true and logs them. SP returns these as field-level
    /// failures alongside the successful ItemId allocation, so the row
    /// is created but the offending column is empty. Diagnostic only —
    /// the caller does not roll back on these.
    /// </summary>
    private void LogFieldValidationFailures(string responseJson, string listTitle, int itemId)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(responseJson);
            CollectFieldFailures(doc.RootElement, listTitle, itemId);
        }
        catch
        {
            // Diagnostic path only; never let logging itself break the copy.
        }
    }

    private void CollectFieldFailures(System.Text.Json.JsonElement el, string listTitle, int itemId)
    {
        switch (el.ValueKind)
        {
            case System.Text.Json.JsonValueKind.Object:
                bool hasExc = false;
                string? fieldName = null;
                string? fieldValue = null;
                string? errorMsg = null;
                bool isFieldEntry = false;
                foreach (var p in el.EnumerateObject())
                {
                    switch (p.Name)
                    {
                        case "HasException":
                            isFieldEntry = true;
                            if (p.Value.ValueKind == System.Text.Json.JsonValueKind.True) hasExc = true;
                            break;
                        case "FieldName":
                            isFieldEntry = true;
                            fieldName = p.Value.GetString();
                            break;
                        case "FieldValue":
                            fieldValue = p.Value.ValueKind == System.Text.Json.JsonValueKind.String ? p.Value.GetString() : p.Value.ToString();
                            break;
                        case "ErrorMessage":
                            errorMsg = p.Value.ValueKind == System.Text.Json.JsonValueKind.String ? p.Value.GetString() : null;
                            break;
                        default:
                            CollectFieldFailures(p.Value, listTitle, itemId);
                            break;
                    }
                }
                if (isFieldEntry && hasExc)
                {
                    _logger.LogWarning(
                        "AddValidateUpdate field rejected on list {List} item {Id}: {Field}='{Value}' — {Error}",
                        listTitle, itemId, fieldName, fieldValue, errorMsg);
                }
                break;
            case System.Text.Json.JsonValueKind.Array:
                foreach (var c in el.EnumerateArray())
                {
                    CollectFieldFailures(c, listTitle, itemId);
                }
                break;
        }
    }

    /// <summary>
    /// Primary items-copy path for non-library lists. Reads source items
    /// via raw SP REST and POSTs each one through
    /// AddValidateUpdateItemUsingPath. Bypasses PnP.Core's per-field
    /// deserialiser entirely — that deser walks each field's TYPE METADATA
    /// (notably the parent list's <c>ListExperience</c> enum) on indexer
    /// access, which reliably triggers the recurring "FORMS" bug for
    /// Choice / DateTime / Lookup / User columns. Symptoms when the PnP
    /// path was primary: rows landed on target with Title only, every
    /// other column empty (or, for Choice, the column DEFAULT applied
    /// because the field was silently dropped).
    /// User / Lookup remap is integrated: source LookupIds come back from
    /// SP REST in the <c>FieldNameId</c> companion property (single) or
    /// <c>FieldNameId.results</c> (multi), get resolved through the
    /// <see cref="MappingService"/> + a pre-loaded SiteUsers cache, and
    /// are sent in the same POST as form values.
    /// </summary>
    private async Task<RestItemCopyResult> CopyListItemsViaRawRestAsync(
        Job job,
        PnP.Core.Services.PnPContext sourceCtx,
        PnP.Core.Services.PnPContext targetCtx,
        IList sourceList,
        IList targetList,
        Guid sourceListId,
        FieldPlan fieldPlan,
        ListCopyOptions options,
        int totalItems,
        IProgress<ListCopyProgress>? progress,
        string tenantKey,
        CancellationToken cancellationToken)
    {
        var errors = new List<string>();

        // Build a (LookupId → LoginName/Mail) map for source SiteUsers so we
        // can translate User field LookupIds across tenants. Try PnP.Core
        // first (already cached when fieldPlan.UserFields > 0 from the outer
        // call); fall back to raw REST if the bulk SiteUsers load was hit
        // by FORMS too.
        var sourceUserMap = await BuildSourceUserMapAsync(sourceCtx, cancellationToken).ConfigureAwait(false);

        var ctx = sourceCtx;
        var apiBase = $"{ctx.Uri.GetLeftPart(UriPartial.Path).TrimEnd('/')}/_api/Web/Lists(guid'{sourceListId:D}')/Items";

        // Build $select. Always include ID + Title + ContentTypeId + author/
        // editor/dates (used by PreserveAuthorEditor downstream). For each
        // SimpleField add the field name itself. For User/Lookup add the
        // companion "Id" property (SP convention: AssignedTo → AssignedToId).
        // Multi-value User/Lookup return as { results: [int, …] } for the
        // *Id property without needing $expand.
        var selectCols = new List<string>
        {
            "Id", "Title", "ContentTypeId",
        };
        // Always pull author / editor / dates — we use them after the
        // item is created to preserve original audit metadata via
        // UpdateOverwriteVersionAsync (the REST equivalent of SystemUpdate).
        // They're filtered from the AddValidateUpdate form values via
        // SystemFieldsBlacklist; collecting them here is for the
        // post-create SystemUpdate-style pass below.
        if (options.PreserveAuthorEditor)
        {
            selectCols.Add("AuthorId");
            selectCols.Add("EditorId");
            selectCols.Add("Created");
            selectCols.Add("Modified");
        }
        foreach (var f in fieldPlan.SimpleFields)
        {
            if (!selectCols.Contains(f, StringComparer.OrdinalIgnoreCase))
                selectCols.Add(f);
        }
        var userIdPropByField = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var u in fieldPlan.UserFields)
        {
            var idProp = u.FieldName.EndsWith("Id", StringComparison.Ordinal) ? u.FieldName : u.FieldName + "Id";
            userIdPropByField[u.FieldName] = idProp;
            if (!selectCols.Contains(idProp, StringComparer.OrdinalIgnoreCase))
                selectCols.Add(idProp);
        }
        var lookupIdPropByField = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var l in fieldPlan.LookupFields)
        {
            var idProp = l.FieldName.EndsWith("Id", StringComparison.Ordinal) ? l.FieldName : l.FieldName + "Id";
            lookupIdPropByField[l.FieldName] = idProp;
            if (!selectCols.Contains(idProp, StringComparer.OrdinalIgnoreCase))
                selectCols.Add(idProp);
        }
        var selectClause = string.Join(",", selectCols);

        // Skip policy at the ITEM level: pre-load target items (Id+Title)
        // so we can match incoming source items by Title and either skip them
        // (Skip policy) or know which target row to overwrite (Overwrite).
        // Without this the copy loop AddItems unconditionally and produces
        // duplicates on every re-run. Only paid when the policy actually
        // needs it — neither Rename nor VersionedMerge benefit from this map.
        Dictionary<string, int>? targetByTitle = null;
        if (options.OnConflict == ConflictPolicy.Skip || options.OnConflict == ConflictPolicy.Overwrite)
        {
            try
            {
                targetByTitle = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (var t in await ReadIdTitlePagesAsync(targetCtx, targetList.Id, cancellationToken).ConfigureAwait(false))
                {
                    var key = (t.Title ?? string.Empty).Trim();
                    if (key.Length == 0) continue;
                    // First match wins on duplicate target Titles — pre-existing
                    // duplicates are out of scope for this pass.
                    targetByTitle.TryAdd(key, t.Id);
                }
                _logger.LogInformation(
                    "Pre-loaded {Count} target items by Title for {Policy} policy on '{List}'.",
                    targetByTitle.Count, options.OnConflict, SafeProp(() => targetList.Title, "?"));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Could not pre-load target items for conflict detection — proceeding without item-level skip/overwrite.");
                targetByTitle = null;
            }
        }

        int copied = 0, failed = 0, skipped = 0;
        // Page via $top + the OData @odata.nextLink the server hands back.
        // Default $top=1000 stays well under the 5000-row list-view threshold
        // and gives the progress UI something to update on every hop.
        // Build the OData query. Standard $top + $select for the simple
        // case. Two ItemsOnly extras:
        //   • options.ItemIds → restrict to a comma-OR-list of source IDs
        //     (advanced item picker selection).
        //   • options.ItemFilterCaml → wrapped via /Items?$filter=… for
        //     simple text filter input. NOTE: SP REST $filter is more
        //     restricted than CAML; we accept an OData filter expression
        //     through the same field for the MVP. CAML <Where> support
        //     would require RenderListDataAsStream which is heavier.
        var queryExtras = new List<string> { "$top=1000", $"$select={Uri.EscapeDataString(selectClause).Replace("%2C", ",", StringComparison.Ordinal)}" };
        if (options.ItemIds is { Count: > 0 })
        {
            // OData $filter: (Id eq 1 or Id eq 5 or Id eq 12)
            var idClause = "(" + string.Join(" or ", options.ItemIds.Select(id => $"Id eq {id}")) + ")";
            queryExtras.Add($"$filter={Uri.EscapeDataString(idClause)}");
            _logger.LogInformation("ItemsOnly with explicit IDs ({Count}): only those rows will be copied.", options.ItemIds.Count);
        }
        else if (!string.IsNullOrWhiteSpace(options.ItemFilterCaml))
        {
            queryExtras.Add($"$filter={Uri.EscapeDataString(options.ItemFilterCaml!)}");
            _logger.LogInformation("ItemsOnly with filter '{Filter}'.", options.ItemFilterCaml);
        }
        string nextUrl = $"{apiBase}?{string.Join("&", queryExtras)}";
        int safetyHops = 200;

        while (!string.IsNullOrEmpty(nextUrl) && safetyHops-- > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string body;
            using (var http = _httpFactory.CreateClient("LinkkRest"))
            using (var req = new HttpRequestMessage(HttpMethod.Get, nextUrl))
            {
                req.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
                req.Headers.Add("OData-Version", "");
                await ctx.AuthenticationProvider.AuthenticateRequestAsync(ctx.Uri, req).ConfigureAwait(false);
                using var resp = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
                body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    errors.Add($"REST GET items {(int)resp.StatusCode}: {Truncate(body, 300)}");
                    break;
                }
            }

            using var doc = System.Text.Json.JsonDocument.Parse(body);
            System.Text.Json.JsonElement valueArr;
            bool foundArr = false;
            if (doc.RootElement.TryGetProperty("value", out var vEl) && vEl.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                valueArr = vEl;
                foundArr = true;
            }
            else if (doc.RootElement.TryGetProperty("d", out var dEl)
                     && dEl.TryGetProperty("results", out var rEl)
                     && rEl.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                valueArr = rEl;
                foundArr = true;
            }
            else
            {
                valueArr = default;
            }
            if (!foundArr)
            {
                errors.Add("REST GET items: réponse sans tableau d'items.");
                break;
            }

            bool dumpedFirstItem = false;
            foreach (var itemEl in valueArr.EnumerateArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (copied + failed >= options.MaxItems)
                {
                    nextUrl = "";
                    break;
                }

                // One-shot diagnostic per page: dump raw source-JSON keys
                // so we can see EXACTLY which fields SP returned for each
                // item. If date / choice fields aren't here, source has
                // them as null and they won't land on target — that's
                // expected behaviour, not a copy bug.
                if (!dumpedFirstItem)
                {
                    dumpedFirstItem = true;
                    var keys = new List<string>();
                    foreach (var p in itemEl.EnumerateObject())
                    {
                        keys.Add($"{p.Name}({p.Value.ValueKind})");
                    }
                    _logger.LogInformation("Source item raw JSON on '{List}': {Keys}",
                        SafeProp(() => sourceList.Title, "?"),
                        string.Join(",", keys));
                }

                // Resume guard — checked BEFORE taking a throttling slot, so
                // re-running a list that died at item 4 312 of 9 000 doesn't
                // pay the rate limit for the 4 311 items already on target.
                // The ItemId mapping is written right after each successful
                // create, so its presence is an exact "already copied in this
                // job" signal — unlike the Title-based Skip policy below, it
                // holds under Overwrite/Rename too, where a second copy would
                // otherwise duplicate the row.
                if (options.SkipItemsAlreadyCopied
                    && TryReadSourceItemId(itemEl, out var probeItemId))
                {
                    var alreadyCopied = await _mappings.ResolveAsync(
                        job.Id, MappingType.ItemId, $"{sourceListId:D}:{probeItemId}", cancellationToken)
                        .ConfigureAwait(false);

                    if (alreadyCopied is { Status: MappingStatus.Resolved }
                        && !string.IsNullOrEmpty(alreadyCopied.TargetKey))
                    {
                        skipped++;
                        progress?.Report(new ListCopyProgress
                        {
                            Phase = "Copying items (reprise)",
                            Processed = copied + failed + skipped,
                            Total = totalItems,
                            CurrentItem = $"Item #{probeItemId} déjà migré",
                        });
                        continue;
                    }
                }

                await _throttling.WaitForSlotAsync(tenantKey, cancellationToken).ConfigureAwait(false);

                // Collect source data for the CSOM-based create. We keep
                // raw JSON values for simple fields so the per-type
                // conversion can produce typed CSOM values (DateTime,
                // string[], bool, …) — sending stringified values through
                // the AddValidateUpdate REST surface is what produced the
                // never-populated date/choice columns we kept seeing.
                var simpleJsonValues = new Dictionary<string, System.Text.Json.JsonElement>();
                int sourceItemId = 0;
                int? sourceAuthorId = null;
                int? sourceEditorId = null;
                string? sourceCreated = null;
                string? sourceModified = null;
                string label = "";

                foreach (var prop in itemEl.EnumerateObject())
                {
                    if (IsODataAnnotation(prop.Name)) continue;

                    if (string.Equals(prop.Name, "Id", StringComparison.Ordinal)
                        || string.Equals(prop.Name, "ID", StringComparison.Ordinal))
                    {
                        if (prop.Value.ValueKind == System.Text.Json.JsonValueKind.Number
                            && prop.Value.TryGetInt32(out var idv)) sourceItemId = idv;
                        continue;
                    }

                    // Capture audit metadata BEFORE the blacklist filter, so
                    // we can pass them to SystemUpdate downstream.
                    if (string.Equals(prop.Name, "AuthorId", StringComparison.OrdinalIgnoreCase)
                        && prop.Value.ValueKind == System.Text.Json.JsonValueKind.Number
                        && prop.Value.TryGetInt32(out var aid)) { sourceAuthorId = aid; continue; }
                    if (string.Equals(prop.Name, "EditorId", StringComparison.OrdinalIgnoreCase)
                        && prop.Value.ValueKind == System.Text.Json.JsonValueKind.Number
                        && prop.Value.TryGetInt32(out var eid)) { sourceEditorId = eid; continue; }
                    if (string.Equals(prop.Name, "Created", StringComparison.OrdinalIgnoreCase)
                        && prop.Value.ValueKind == System.Text.Json.JsonValueKind.String) { sourceCreated = prop.Value.GetString(); continue; }
                    if (string.Equals(prop.Name, "Modified", StringComparison.OrdinalIgnoreCase)
                        && prop.Value.ValueKind == System.Text.Json.JsonValueKind.String) { sourceModified = prop.Value.GetString(); continue; }

                    if (SystemFieldsBlacklist.Contains(prop.Name)) continue;
                    if (userIdPropByField.Values.Contains(prop.Name, StringComparer.OrdinalIgnoreCase)) continue;
                    if (lookupIdPropByField.Values.Contains(prop.Name, StringComparer.OrdinalIgnoreCase)) continue;
                    if (prop.Value.ValueKind == System.Text.Json.JsonValueKind.Object) continue;
                    // Null is INTENTIONALLY kept — when source field is empty
                    // (Choice/Text/etc.), we have to write null on target to
                    // override SP's column-default-on-create. Otherwise items
                    // land with the SchemaXml <Default>...</Default> value
                    // and don't match source. ConvertJsonToCsomFieldValue
                    // returns null for JsonValueKind.Null and the CSOM
                    // setter accepts null to clear the field.

                    simpleJsonValues[prop.Name] = prop.Value.Clone();
                    if (string.Equals(prop.Name, "Title", StringComparison.Ordinal)
                        && prop.Value.ValueKind == System.Text.Json.JsonValueKind.String)
                    {
                        label = prop.Value.GetString() ?? "";
                    }
                }
                if (string.IsNullOrEmpty(label)) label = $"Item #{sourceItemId}";

                // Resolve target user claims per User field via MappingService.
                var userClaimsByField = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                foreach (var uf in fieldPlan.UserFields)
                {
                    var idProp = userIdPropByField[uf.FieldName];
                    var ids = ExtractIdList(itemEl, idProp);
                    if (ids.Count == 0) continue;
                    var claims = new List<string>();
                    foreach (var id in ids)
                    {
                        if (!sourceUserMap.TryGetValue(id, out var sourceKey)) continue;
                        var mapping = await _mappings.ResolveAsync(job.Id, MappingType.User, sourceKey, cancellationToken).ConfigureAwait(false);
                        if (mapping is null || mapping.Status == MappingStatus.Unresolved || string.IsNullOrEmpty(mapping.TargetKey)) continue;
                        var c = ToUserClaims(mapping.TargetKey);
                        if (!string.IsNullOrEmpty(c)) claims.Add(c!);
                    }
                    if (claims.Count > 0) userClaimsByField[uf.FieldName] = claims;
                }

                // Resolve target item IDs per Lookup field via MappingService.
                var lookupIdsByField = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
                foreach (var lf in fieldPlan.LookupFields)
                {
                    var idProp = lookupIdPropByField[lf.FieldName];
                    var ids = ExtractIdList(itemEl, idProp);
                    if (ids.Count == 0) continue;
                    var resolved = new List<int>();
                    foreach (var id in ids)
                    {
                        var key = $"{lf.SourceLookupListId:D}:{id}";
                        var mapping = await _mappings.ResolveAsync(job.Id, MappingType.ItemId, key, cancellationToken).ConfigureAwait(false);
                        if (mapping is null || mapping.Status == MappingStatus.Unresolved || string.IsNullOrEmpty(mapping.TargetKey)) continue;
                        if (int.TryParse(mapping.TargetKey, out var targetItemId)) resolved.Add(targetItemId);
                    }
                    if (resolved.Count > 0) lookupIdsByField[lf.FieldName] = resolved;
                }

                // Item-level Skip policy: if a target item with the same Title
                // already exists, do NOT create a duplicate. Persist the
                // mapping (source ItemId → existing target ItemId) so any
                // dependent Lookups still resolve to a real row, then move on.
                // This is what users expect when they pick "Skip" — it should
                // apply at item granularity, not just at list granularity.
                // Title is the matching key here; it's the same heuristic the
                // SkipContent bootstrap uses, kept identical for predictability.
                if (options.OnConflict == ConflictPolicy.Skip
                    && targetByTitle is not null
                    && !string.IsNullOrEmpty(label)
                    && targetByTitle.TryGetValue(label.Trim(), out var existingTargetId))
                {
                    if (sourceItemId > 0 && existingTargetId > 0)
                    {
                        await PersistItemIdMappingAsync(job.Id, sourceListId, sourceItemId, existingTargetId, cancellationToken).ConfigureAwait(false);
                    }
                    skipped++;
                    _logger.LogInformation("Skipped existing item '{Title}' on '{List}' (target Id={Id}) per Skip policy.",
                        label, SafeProp(() => targetList.Title, "?"), existingTargetId);
                    progress?.Report(new ListCopyProgress
                    {
                        Phase = "Copying items",
                        Processed = copied + failed + skipped,
                        Total = totalItems,
                        CurrentItem = label,
                    });
                    continue;
                }

                try
                {
                    // CSOM-based create with SystemUpdate — the canonical
                    // ShareGate pattern. Single round-trip writes typed
                    // values + sets Author/Editor/Created/Modified +
                    // commits without bumping the version.
                    var newItemId = await AddItemViaCsomAsync(
                        targetCtx, targetList, fieldPlan,
                        simpleJsonValues, userClaimsByField, lookupIdsByField,
                        options.PreserveAuthorEditor ? sourceAuthorId : null,
                        options.PreserveAuthorEditor ? sourceEditorId : null,
                        options.PreserveAuthorEditor ? sourceCreated : null,
                        options.PreserveAuthorEditor ? sourceModified : null,
                        sourceUserMap, job, cancellationToken).ConfigureAwait(false);
                    if (sourceItemId > 0 && newItemId > 0)
                    {
                        await PersistItemIdMappingAsync(job.Id, sourceListId, sourceItemId, newItemId, cancellationToken).ConfigureAwait(false);
                    }
                    copied++;
                    _throttling.NotifySuccess(tenantKey);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    failed++;
                    errors.Add($"{label}: {ex.Message}");
                    _logger.LogWarning(ex, "REST item copy failed on '{Title}'", SafeProp(() => sourceList.Title, "?"));
                    if (LooksLikeThrottling(ex))
                    {
                        _throttling.NotifyThrottled(tenantKey, TimeSpan.FromSeconds(30));
                    }
                }

                progress?.Report(new ListCopyProgress
                {
                    Phase = "Copying items",
                    Processed = copied + failed,
                    Total = totalItems,
                    CurrentItem = label,
                });
            }

            nextUrl = "";
            if (doc.RootElement.TryGetProperty("@odata.nextLink", out var nextEl)
                && nextEl.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                nextUrl = nextEl.GetString() ?? "";
            }
            else if (doc.RootElement.TryGetProperty("d", out var dEl2)
                     && dEl2.TryGetProperty("__next", out var dNext)
                     && dNext.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                nextUrl = dNext.GetString() ?? "";
            }
        }

        _logger.LogInformation("REST item copy complete on '{Title}': copied={Copied} failed={Failed} skipped={Skipped}",
            SafeProp(() => sourceList.Title, "?"), copied, failed, skipped);

        return new RestItemCopyResult(copied, failed, skipped, errors);
    }

    /// <summary>
    /// Post-create audit-metadata preservation for the raw-REST list copy
    /// path. Source AuthorId / EditorId / Created / Modified come in via
    /// the JSON item element, get resolved through the source user map +
    /// MappingService for cross-tenant identity, and are written back on
    /// target through PnP.Core's <see cref="IListItem.UpdateOverwriteVersionAsync"/>
    /// — the REST equivalent of CSOM's SystemUpdate. This bypasses the
    /// normally-read-only enforcement on Author/Editor/Created/Modified
    /// AND skips the version increment, so target items end up identical
    /// in audit metadata to source (the ShareGate-equivalent behaviour
    /// the user explicitly asked for).
    /// </summary>
    private async Task PreserveAuditMetadataFromJsonAsync(
        Job job,
        PnP.Core.Services.PnPContext targetCtx,
        IList targetList,
        IListItem targetItem,
        System.Text.Json.JsonElement itemEl,
        Dictionary<int, string> sourceUserMap,
        CancellationToken cancellationToken)
    {
        bool dirty = false;

        // Created / Modified — copy timestamps verbatim. Parsing as DateTime
        // and re-assigning lets PnP.Core round-trip them as ISO strings.
        if (itemEl.TryGetProperty("Created", out var createdEl)
            && createdEl.ValueKind == System.Text.Json.JsonValueKind.String
            && DateTime.TryParse(createdEl.GetString(), null, System.Globalization.DateTimeStyles.RoundtripKind, out var created))
        {
            try { targetItem["Created"] = created; dirty = true; }
            catch (Exception ex) { _logger.LogDebug(ex, "Failed to set Created on item."); }
        }
        if (itemEl.TryGetProperty("Modified", out var modifiedEl)
            && modifiedEl.ValueKind == System.Text.Json.JsonValueKind.String
            && DateTime.TryParse(modifiedEl.GetString(), null, System.Globalization.DateTimeStyles.RoundtripKind, out var modified))
        {
            try { targetItem["Modified"] = modified; dirty = true; }
            catch (Exception ex) { _logger.LogDebug(ex, "Failed to set Modified on item."); }
        }

        // Author / Editor — resolve through source user map + MappingService,
        // then ensure the user on target. EnsureUserAsync provisions the
        // claims-resolved user into the target site's SiteUsers if needed,
        // returning the LookupId we can assign to the IFieldUserValue.
        var targetFieldsByName = targetList.Fields.AsEnumerable()
            .Select(f => (Field: f, Name: SafeProp(() => f.InternalName, "")))
            .Where(t => !string.IsNullOrEmpty(t.Name))
            .ToDictionary(t => t.Name, t => t.Field, StringComparer.OrdinalIgnoreCase);

        var authorTargetId = await ResolveTargetUserIdFromSourceLookupIdAsync(
            job, targetCtx, sourceUserMap, ExtractFirstId(itemEl, "AuthorId"), cancellationToken).ConfigureAwait(false);
        if (authorTargetId is { } aid && targetFieldsByName.TryGetValue("Author", out var authorField))
        {
            try { targetItem["Author"] = targetItem.NewFieldUserValue(authorField, aid); dirty = true; }
            catch (Exception ex) { _logger.LogDebug(ex, "Failed to set Author on item."); }
        }

        var editorTargetId = await ResolveTargetUserIdFromSourceLookupIdAsync(
            job, targetCtx, sourceUserMap, ExtractFirstId(itemEl, "EditorId"), cancellationToken).ConfigureAwait(false);
        if (editorTargetId is { } eid && targetFieldsByName.TryGetValue("Editor", out var editorField))
        {
            try { targetItem["Editor"] = targetItem.NewFieldUserValue(editorField, eid); dirty = true; }
            catch (Exception ex) { _logger.LogDebug(ex, "Failed to set Editor on item."); }
        }

        if (dirty)
        {
            // UpdateOverwriteVersion is the REST/PnP analogue of SystemUpdate:
            // it accepts writes to the four normally-read-only audit columns
            // and does NOT bump the version number, so the on-target audit
            // trail mirrors the source exactly.
            await targetItem.UpdateOverwriteVersionAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Resolve a single source LookupId (from Author / Editor on the source
    /// item JSON) to the corresponding LookupId on target via the user map
    /// and MappingService. EnsureUserAsync is called against the target web
    /// so the user is provisioned into target SiteUsers if missing.
    /// </summary>
    private async Task<int?> ResolveTargetUserIdFromSourceLookupIdAsync(
        Job job,
        PnP.Core.Services.PnPContext targetCtx,
        Dictionary<int, string> sourceUserMap,
        int? sourceLookupId,
        CancellationToken cancellationToken)
    {
        if (sourceLookupId is null || sourceLookupId.Value <= 0) return null;
        if (!sourceUserMap.TryGetValue(sourceLookupId.Value, out var sourceKey)) return null;
        var mapping = await _mappings.ResolveAsync(job.Id, MappingType.User, sourceKey, cancellationToken).ConfigureAwait(false);
        if (mapping is null || mapping.Status == MappingStatus.Unresolved || string.IsNullOrEmpty(mapping.TargetKey)) return null;
        try
        {
            var targetUser = await targetCtx.Web.EnsureUserAsync(mapping.TargetKey).ConfigureAwait(false);
            return targetUser.Id;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "EnsureUserAsync failed for {Login} during audit-metadata preservation.", mapping.TargetKey);
            return null;
        }
    }

    private static int? ExtractFirstId(System.Text.Json.JsonElement parent, string propName)
    {
        var ids = ExtractIdList(parent, propName);
        return ids.Count == 0 ? null : ids[0];
    }

    /// <summary>
    /// Pull (LookupId → LoginName-or-Mail) entries for source SiteUsers.
    /// Tries PnP.Core first (cheap if the outer caller already pre-loaded
    /// SiteUsers) and falls back to raw REST when PnP.Core throws — same
    /// FORMS-immunity reasoning as the items copy.
    /// </summary>
    private async Task<Dictionary<int, string>> BuildSourceUserMapAsync(
        PnP.Core.Services.PnPContext sourceCtx, CancellationToken cancellationToken)
    {
        var map = new Dictionary<int, string>();
        try
        {
            foreach (var u in sourceCtx.Web.SiteUsers.AsEnumerable())
            {
                var id = SafeProp(() => u.Id, 0);
                if (id <= 0) continue;
                var login = SafeProp(() => u.LoginName, "");
                var mail = SafeProp(() => u.Mail, "");
                var key = !string.IsNullOrEmpty(login) ? login : mail;
                if (!string.IsNullOrEmpty(key)) map[id] = key;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "PnP SiteUsers enumerate failed; falling through to raw REST.");
        }
        if (map.Count > 0) return map;

        try
        {
            var apiUrl = $"{sourceCtx.Uri.GetLeftPart(UriPartial.Path).TrimEnd('/')}/_api/Web/SiteUsers?$select=Id,LoginName,Email&$top=5000";
            using var http = _httpFactory.CreateClient("LinkkRest");
            using var req = new HttpRequestMessage(HttpMethod.Get, apiUrl);
            req.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
            req.Headers.Add("OData-Version", "");
            await sourceCtx.AuthenticationProvider.AuthenticateRequestAsync(sourceCtx.Uri, req).ConfigureAwait(false);
            using var resp = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return map;
            var body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var doc = System.Text.Json.JsonDocument.Parse(body);
            System.Text.Json.JsonElement arr;
            if (doc.RootElement.TryGetProperty("value", out var vEl) && vEl.ValueKind == System.Text.Json.JsonValueKind.Array) arr = vEl;
            else if (doc.RootElement.TryGetProperty("d", out var dEl)
                     && dEl.TryGetProperty("results", out var rEl)
                     && rEl.ValueKind == System.Text.Json.JsonValueKind.Array) arr = rEl;
            else return map;

            foreach (var u in arr.EnumerateArray())
            {
                if (!u.TryGetProperty("Id", out var idEl) || idEl.ValueKind != System.Text.Json.JsonValueKind.Number) continue;
                if (!idEl.TryGetInt32(out var id) || id <= 0) continue;
                var login = u.TryGetProperty("LoginName", out var lEl) && lEl.ValueKind == System.Text.Json.JsonValueKind.String ? lEl.GetString() : null;
                var mail = u.TryGetProperty("Email", out var mEl) && mEl.ValueKind == System.Text.Json.JsonValueKind.String ? mEl.GetString() : null;
                var key = !string.IsNullOrEmpty(login) ? login : mail;
                if (!string.IsNullOrEmpty(key)) map[id] = key!;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Raw REST SiteUsers read failed; user remap will be best-effort.");
        }
        return map;
    }

    /// <summary>
    /// Convert a target identity (claims string OR plain email/UPN) into
    /// the SP claims format AddValidateUpdate accepts as a User form-value.
    /// MappingService stores TargetKey as either an email or a claims
    /// string depending on how the mapping was authored — handle both.
    /// </summary>
    private static string? ToUserClaims(string targetKey)
    {
        if (string.IsNullOrEmpty(targetKey)) return null;
        if (targetKey.StartsWith("i:0", StringComparison.Ordinal)
            || targetKey.StartsWith("c:0", StringComparison.Ordinal))
        {
            return targetKey;
        }
        // Plain email / UPN → standard tenant-member claims prefix.
        return $"i:0#.f|membership|{targetKey}";
    }

    /// <summary>
    /// Multi-value User form-value: SP wants a JSON ARRAY of {Key} objects
    /// serialised as a single string (yes, JSON-inside-a-string).
    /// </summary>
    private static string FormatMultiUserFormValue(IEnumerable<string> claims)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append('[');
        bool first = true;
        foreach (var c in claims)
        {
            if (!first) sb.Append(',');
            first = false;
            sb.Append("{\"Key\":\"").Append(System.Text.Json.JsonEncodedText.Encode(c)).Append("\"}");
        }
        sb.Append(']');
        return sb.ToString();
    }

    /// <summary>
    /// Multi-value Lookup form-value: JSON array of {LookupId} objects,
    /// stringified.
    /// </summary>
    private static string FormatMultiLookupFormValue(IEnumerable<int> ids)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append('[');
        bool first = true;
        foreach (var id in ids)
        {
            if (!first) sb.Append(',');
            first = false;
            sb.Append("{\"LookupId\":").Append(id.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append('}');
        }
        sb.Append(']');
        return sb.ToString();
    }

    /// <summary>
    /// Pull a list of integer IDs out of a JSON property regardless of
    /// SP's single/multi shape:
    ///   - Single User/Lookup: <c>"FieldId": 5</c>
    ///   - Multi (modern):     <c>"FieldId": [5, 7]</c>
    ///   - Multi (verbose):    <c>"FieldId": { "results": [5, 7] }</c>
    /// </summary>
    private static List<int> ExtractIdList(System.Text.Json.JsonElement parent, string propName)
    {
        var list = new List<int>();
        if (!parent.TryGetProperty(propName, out var el)) return list;
        switch (el.ValueKind)
        {
            case System.Text.Json.JsonValueKind.Number:
                if (el.TryGetInt32(out var single) && single > 0) list.Add(single);
                break;
            case System.Text.Json.JsonValueKind.Array:
                foreach (var v in el.EnumerateArray())
                {
                    if (v.ValueKind == System.Text.Json.JsonValueKind.Number && v.TryGetInt32(out var iv) && iv > 0) list.Add(iv);
                }
                break;
            case System.Text.Json.JsonValueKind.Object:
                if (el.TryGetProperty("results", out var resultsEl) && resultsEl.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    foreach (var v in resultsEl.EnumerateArray())
                    {
                        if (v.ValueKind == System.Text.Json.JsonValueKind.Number && v.TryGetInt32(out var iv) && iv > 0) list.Add(iv);
                    }
                }
                break;
        }
        return list;
    }

    /// <summary>
    /// Convert a JSON value from SP REST GET Items into the form-value
    /// string AddValidateUpdateItemUsingPath expects.
    ///   - String       → as-is (Choice / DateTime ISO / Text / etc.)
    ///   - Number       → invariant digits
    ///   - Bool         → "1" / "0"
    ///   - Array of str → ";#a;#b;#" (multi-choice)
    ///   - Object       → null (nested expand entities — skip; their
    ///                    LookupId is read from the *Id companion column)
    ///   - Null         → null (caller drops the field)
    /// </summary>
    private static string? JsonValueToFormValueString(System.Text.Json.JsonElement el)
    {
        switch (el.ValueKind)
        {
            case System.Text.Json.JsonValueKind.String:
                var s = el.GetString();
                if (string.IsNullOrEmpty(s)) return null;
                // Trim subseconds off ISO date strings — SP REST returns them
                // with .000Z, AddValidateUpdate's form parser rejects that.
                if (s.Length >= 20 && s[4] == '-' && s[7] == '-' && s[10] == 'T')
                {
                    var dotIdx = s.IndexOf('.', 10);
                    if (dotIdx > 0)
                    {
                        return s.Substring(0, dotIdx) + "Z";
                    }
                }
                return s;
            case System.Text.Json.JsonValueKind.Number:
                return el.GetRawText();
            case System.Text.Json.JsonValueKind.True:
                return "1";
            case System.Text.Json.JsonValueKind.False:
                return "0";
            case System.Text.Json.JsonValueKind.Null:
                return null;
            case System.Text.Json.JsonValueKind.Array:
                var parts = new List<string>();
                foreach (var item in el.EnumerateArray())
                {
                    if (item.ValueKind == System.Text.Json.JsonValueKind.String)
                    {
                        parts.Add(item.GetString() ?? "");
                    }
                    else
                    {
                        parts.Add(item.GetRawText());
                    }
                }
                return ";#" + string.Join(";#", parts) + ";#";
            case System.Text.Json.JsonValueKind.Object:
                // Don't try to decode nested expand objects (Author/Editor/etc.)
                // — they were filtered out by the $select earlier.
                return null;
            default:
                return el.GetRawText();
        }
    }

    private static string Truncate(string s, int max) =>
        string.IsNullOrEmpty(s) || s.Length <= max ? s : s.Substring(0, max) + "…";

    /// <summary>
    /// Returns true for any property name that is an OData / verbose
    /// metadata annotation rather than a real SharePoint field. The set
    /// covers both V3 verbose ("__metadata") and V4 modern ("@odata.etag",
    /// "odata.type", "odata.id", "odata.editLink") shapes — SP REST emits
    /// a mix of these depending on the Accept header negotiation, and
    /// they MUST be filtered before we forward names to AddValidateUpdate.
    /// </summary>
    private static bool IsODataAnnotation(string name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        if (name[0] == '@') return true;                                  // @odata.etag, @odata.editLink, @odata.context
        if (name.StartsWith("__", StringComparison.Ordinal)) return true; // __metadata
        if (name.StartsWith("odata.", StringComparison.OrdinalIgnoreCase)) return true; // odata.type / odata.id / odata.editLink
        return false;
    }

    private sealed record RestItemCopyResult(int Copied, int Failed, int Skipped, IReadOnlyList<string> Errors);

    /// <summary>
    /// SP REST FieldValue stringification for AddValidateUpdateItemUsingPath.
    /// The endpoint expects a STRING for every field; the encoding depends
    /// on the field type:
    ///   - Text / Choice / Number / Counter         → raw value
    ///   - Boolean                                  → "1" / "0"
    ///   - DateTime                                 → "yyyy-MM-ddTHH:mm:ssZ" (UTC, no subsecs)
    ///     The "o" round-trip format produces fractional seconds and an
    ///     offset suffix that AddValidateUpdateItemUsingPath silently
    ///     refuses (HasException=true on the field), leaving the column
    ///     empty on the new item. The trimmed UTC ISO-8601 form is what
    ///     SP itself round-trips through its REST surface.
    ///   - URL (FieldUrlValue)                      → "url, description"
    ///     (any embedded comma in description is escaped per SP convention)
    ///   - Lookup / User                            → just the LookupId/User Id
    ///   - Multi-Choice (string[] / List&lt;string&gt;) → ";#a;#b;#" join
    ///   - Multi-value collection                   → ";#a;#b;#" join
    /// User and lookup fields are typically re-applied later via the
    /// dedicated Apply…FieldsAsync passes (which use richer typed APIs),
    /// so the row only needs to LAND with sensible-shape values here.
    /// </summary>
    private static string StringifyForRest(object value)
    {
        switch (value)
        {
            case null:
                return "";
            case string s:
                return s;
            case IFieldUrlValue url:
                return string.IsNullOrEmpty(url.Description)
                    ? (url.Url ?? "")
                    : $"{url.Url}, {url.Description.Replace(",", "%2C", StringComparison.Ordinal)}";
            // IFieldUserValue extends IFieldLookupValue — match the more
            // specific type first or the generic Lookup branch swallows users.
            case IFieldUserValue uv:
                return uv.LookupId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            case IFieldLookupValue lu:
                return lu.LookupId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            case IFieldValueCollection coll:
                // coll.Values is IEnumerable<IFieldValue> — entries are
                // strongly-typed PnP field values, never plain strings.
                return ";#" + string.Join(";#", coll.Values.Select(v => v switch
                {
                    IFieldUserValue u => u.LookupId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    IFieldLookupValue l => l.LookupId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    _ => v?.ToString() ?? "",
                })) + ";#";
            case DateTime dt:
                // SP stores its dates in UTC. The local Kind variant happens
                // for items that pre-date the UTC-only normalisation — convert
                // defensively. Trim subseconds: SP form parser rejects them.
                return dt.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture);
            case DateTimeOffset dto:
                return dto.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture);
            case bool b:
                return b ? "1" : "0";
        }

        // Multi-Choice fields hydrate as IEnumerable<string> (concrete type
        // varies across PnP.Core versions: List<string>, string[], or a
        // ReadOnlyCollection wrapper). Catch them all by interface.
        // Guard against IEnumerable<char> (which `string` also implements)
        // — we already handled `string` above, but `Span<char>`-backed
        // strings could fall through here in theory.
        if (value is System.Collections.IEnumerable seq && value is not string)
        {
            var parts = new List<string>();
            foreach (var v in seq)
            {
                parts.Add(v switch
                {
                    null => "",
                    string sv => sv,
                    IFieldUserValue u => u.LookupId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    IFieldLookupValue l => l.LookupId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    _ => v.ToString() ?? "",
                });
            }
            return ";#" + string.Join(";#", parts) + ";#";
        }

        if (value is IFormattable f)
        {
            return f.ToString(null, System.Globalization.CultureInfo.InvariantCulture);
        }
        return value.ToString() ?? "";
    }

    /// <summary>
    /// System field names we MUST NOT echo back through
    /// AddValidateUpdateItemUsingPath — SP rejects them either silently or
    /// with HasException=true, rolling back the whole row when one slips
    /// through.
    /// </summary>
    private static readonly HashSet<string> SystemFieldsBlacklist = new(StringComparer.OrdinalIgnoreCase)
    {
        "Id", "ID", "GUID", "ContentTypeId", "Created", "Modified",
        "Author", "Editor", "FileSystemObjectType", "ServerRedirectedEmbedUrl",
        "FileLeafRef", "FileRef", "FileDirRef", "MetaInfo", "_UIVersion",
        "_UIVersionString", "_Level", "_IsCurrentVersion", "owshiddenversion",
        "InstanceID", "Order", "WorkflowVersion", "_HasCopyDestinations",
        "_CopySource", "_ModerationComments", "_ModerationStatus",
        "ProgId", "ScopeId", "AppAuthor", "AppEditor", "ItemChildCount",
        "FolderChildCount", "Restricted", "OriginatorId", "NoExecute",
        "ContentVersion", "_ComplianceFlags", "_ComplianceTag",
        "_ComplianceTagWrittenTime", "_ComplianceTagUserId", "_CommentCount",
        "_LikeCount", "_DisplayName",
        // System "*Id" companions (SP-managed lookups for the author/editor
        // user fields). REST GET returns them when we $select them, but
        // AddValidateUpdate refuses any write with 400 "Column does not
        // exist" — so they have to be filtered before forwarding form values.
        "AuthorId", "EditorId", "AppAuthorId", "AppEditorId",
        "_ComplianceTagUserId",
    };

    private static int ExtractItemIdFromValidateUpdateResponse(string responseJson)
    {
        if (string.IsNullOrEmpty(responseJson)) return 0;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(responseJson);
            // SP REST returns either "d.AddValidateUpdateItemUsingPath.results"
            // (verbose accept) or a top-level "value"/"results" array (modern).
            // Walk the JSON tree opportunistically for the first ItemId field.
            return FindFirstItemId(doc.RootElement);
        }
        catch
        {
            return 0;
        }
    }

    private static int FindFirstItemId(System.Text.Json.JsonElement el)
    {
        switch (el.ValueKind)
        {
            case System.Text.Json.JsonValueKind.Object:
                foreach (var p in el.EnumerateObject())
                {
                    if (string.Equals(p.Name, "ItemId", StringComparison.Ordinal)
                        && p.Value.ValueKind == System.Text.Json.JsonValueKind.Number
                        && p.Value.TryGetInt32(out var id)
                        && id > 0)
                    {
                        return id;
                    }
                    var nested = FindFirstItemId(p.Value);
                    if (nested > 0) return nested;
                }
                return 0;
            case System.Text.Json.JsonValueKind.Array:
                foreach (var c in el.EnumerateArray())
                {
                    var nested = FindFirstItemId(c);
                    if (nested > 0) return nested;
                }
                return 0;
            default:
                return 0;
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
        catch (OperationCanceledException) { throw; }
        catch
        {
            // Catch-all on purpose. PnP.Core 1.15 can throw a wide range of
            // exceptions when reading a single field value: "does not exist
            // in this entity", "not yet loaded", AND the recurring
            // ArgumentException "Requested value 'FORMS' was not found"
            // raised by per-field enum deserialisation. The previous filter
            // only matched the first two — a FORMS exception there leaked
            // and aborted the whole BuildSimpleValueDictionary pass after
            // the first failing field, leaving target items with only the
            // fields that happened to come BEFORE the offender (typically
            // Title). Returning null on ANY read failure means we lose
            // that single field on the target item, but every other field
            // still copies.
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
    /// <summary>
    /// Counts of CT linking attempts vs successes per target list — used
    /// after the fact to decide whether we need to disable
    /// ContentTypesEnabled to unblock item creation. When the source list
    /// has custom CTs (Reservations, Site Announcement, …) that don't
    /// resolve on target, the target list ends up with
    /// ContentTypesEnabled=true but only the auto-Item CT — and SP refuses
    /// AddItem on that list with a generic 500 "Cannot complete this
    /// action". Resetting ContentTypesEnabled=false restores normal
    /// behaviour.
    /// </summary>
    private readonly Dictionary<Guid, (int Attempted, int Linked)> _ctLinkResults = new();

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

        int linked = 0, attempted = 0;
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
            attempted++;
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

        // Record + repair: if we attempted CT links and ALL of them failed,
        // the target list is left with ContentTypesEnabled=true and only
        // the auto-Item CT — a state where SP rejects every AddItem call
        // with "Cannot complete this action" (no specific error). Reset
        // ContentTypesEnabled to false so the list returns to a working
        // single-CT layout.
        var targetGuid = SafeProp(() => targetList.Id, Guid.Empty);
        if (targetGuid != Guid.Empty)
        {
            _ctLinkResults[targetGuid] = (attempted, linked);
        }
        if (attempted > 0 && linked == 0)
        {
            try
            {
                if (SafeProp(() => targetList.ContentTypesEnabled, false))
                {
                    targetList.ContentTypesEnabled = false;
                    await targetList.UpdateAsync().ConfigureAwait(false);
                    _logger.LogInformation(
                        "Reset ContentTypesEnabled=false on '{Title}' — every CT link attempt failed, leaving the list in a state that rejects AddItem. Items will use the default Item CT.",
                        SafeProp(() => targetList.Title, "?"));
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not reset ContentTypesEnabled on '{Title}'.", SafeProp(() => targetList.Title, "?"));
            }

            // Required-field demotion: fields inherited from a CT we
            // couldn't link often come through as Required=TRUE, which
            // makes AddItem reject every row that doesn't fill them.
            await DemoteRequiredFieldsAsync(targetList, cancellationToken).ConfigureAwait(false);

            // Special SP field types (AllDayEvent / Recurrence /
            // CrossProjectLink) only make sense in their parent CT
            // context (Reservations / Calendar / Tasks). When the CT
            // didn't link, SP's list-level event receivers still fire
            // on AddItem and reject every row with the generic
            // "Cannot complete this action" because those fields
            // can't be properly initialised standalone. Source items
            // don't use them either (they live in source's CT, not
            // the source items) — safe to remove.
            await RemoveOrphanSpecialFieldsAsync(targetList, cancellationToken).ConfigureAwait(false);
        }
    }

    private static readonly HashSet<FieldType> OrphanSpecialFieldTypes =
    [
        FieldType.Recurrence,
        FieldType.AllDayEvent,
        FieldType.CrossProjectLink,
    ];

    /// <summary>
    /// Deletes target list fields whose type only makes sense inside a
    /// specific list-template CT (Reservations / Calendar / Tasks).
    /// When the source CT failed to link cross-tenant, these fields
    /// remain on the list as bare schema entries with no event-receiver
    /// initialisation, and SP refuses AddItem on the list because of
    /// them. Removing them lets items land via the auto-Item CT.
    /// </summary>
    private async Task RemoveOrphanSpecialFieldsAsync(IList targetList, CancellationToken cancellationToken)
    {
        try
        {
            await targetList.LoadAsync(l => l.Fields.QueryProperties(
                f => f.Id, f => f.InternalName, f => f.FieldTypeKind, f => f.Hidden, f => f.ReadOnlyField, f => f.SchemaXml)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not load fields for orphan-special pass on '{Title}'.", SafeProp(() => targetList.Title, "?"));
            return;
        }

        var toDelete = targetList.Fields.AsEnumerable()
            .Where(f => OrphanSpecialFieldTypes.Contains(SafeProp(() => f.FieldTypeKind, FieldType.Invalid)))
            .ToList();

        int handled = 0;
        foreach (var f in toDelete)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = SafeProp(() => f.InternalName, "?");
            var type = SafeProp(() => f.FieldTypeKind, FieldType.Invalid);
            // First attempt: direct delete. CT-defined fields usually have
            // AllowDeletion="FALSE" and reject this with 400.
            try
            {
                await f.DeleteAsync().ConfigureAwait(false);
                handled++;
                _logger.LogInformation("Deleted orphan special field '{Field}' ({Type}) from '{List}'.",
                    name, type, SafeProp(() => targetList.Title, "?"));
                continue;
            }
            catch (Exception)
            {
                // Fall through to the SchemaXml-rewrite path.
            }

            // Plan B: rewrite the field's SchemaXml to flip
            // AllowDeletion="TRUE" + Hidden="TRUE", then retry delete.
            // Hidden alone is enough to take the field out of SP's
            // AddItem validation pipeline; AllowDeletion makes the
            // subsequent DeleteAsync legal.
            try
            {
                var xml = SafeProp(() => f.SchemaXml, "");
                if (!string.IsNullOrEmpty(xml))
                {
                    var patched = ToggleSchemaXmlAttribute(xml, "AllowDeletion", "TRUE");
                    patched = ToggleSchemaXmlAttribute(patched, "Hidden", "TRUE");
                    f.SchemaXml = patched;
                    await f.UpdateAsync().ConfigureAwait(false);

                    try
                    {
                        await f.DeleteAsync().ConfigureAwait(false);
                        handled++;
                        _logger.LogInformation(
                            "Deleted orphan special field '{Field}' ({Type}) from '{List}' after SchemaXml AllowDeletion rewrite.",
                            name, type, SafeProp(() => targetList.Title, "?"));
                        continue;
                    }
                    catch (Exception delAfterEx)
                    {
                        _logger.LogDebug(delAfterEx, "Delete-after-rewrite failed on '{Field}'; will leave it Hidden.", name);
                    }

                    // At minimum the field is now Hidden — that takes it
                    // out of the AddItem validation surface even if we
                    // can't physically delete it.
                    handled++;
                    _logger.LogInformation(
                        "Hidden orphan special field '{Field}' ({Type}) on '{List}' (delete refused; Hidden=TRUE keeps it out of AddItem validation).",
                        name, type, SafeProp(() => targetList.Title, "?"));
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not neutralise orphan special field '{Field}' ({Type}) on '{List}'.",
                    name, type, SafeProp(() => targetList.Title, "?"));
            }
        }
        if (handled > 0)
        {
            _logger.LogInformation("Neutralised {Count} orphan special field(s) on '{Title}'.",
                handled, SafeProp(() => targetList.Title, "?"));
        }
    }

    /// <summary>
    /// Rewrites a single attribute on a Field SchemaXml string. Adds the
    /// attribute if absent; replaces its value if present. Used to flip
    /// AllowDeletion / Hidden flags on orphan fields we couldn't delete.
    /// </summary>
    private static string ToggleSchemaXmlAttribute(string schemaXml, string attribute, string value)
    {
        if (string.IsNullOrEmpty(schemaXml)) return schemaXml;
        var pattern = $@"\b{System.Text.RegularExpressions.Regex.Escape(attribute)}\s*=\s*""[^""]*""";
        var rx = new System.Text.RegularExpressions.Regex(pattern);
        if (rx.IsMatch(schemaXml))
        {
            return rx.Replace(schemaXml, $"{attribute}=\"{value}\"", 1);
        }
        // Insert before the closing "/>" of the root <Field …> element.
        var idx = schemaXml.IndexOf("/>", StringComparison.Ordinal);
        if (idx > 0)
        {
            return schemaXml.Insert(idx, $" {attribute}=\"{value}\" ");
        }
        return schemaXml;
    }

    /// <summary>
    /// Walks the target list's non-OOB fields and sets <c>Required=false</c>
    /// on every one. Fixes the "Cannot complete this action" generic 500
    /// that SP throws when an unprovided required column blocks AddItem
    /// — common when the source list's custom CT (Reservations etc.)
    /// fails to link cross-tenant and its columns end up on the target
    /// list as bare schema entries with their CT-inherited Required flag.
    /// </summary>
    private async Task DemoteRequiredFieldsAsync(IList targetList, CancellationToken cancellationToken)
    {
        try
        {
            await targetList.LoadAsync(l => l.Fields.QueryProperties(
                f => f.Id, f => f.InternalName, f => f.Required, f => f.Hidden, f => f.ReadOnlyField)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not load fields for required-demotion pass on '{Title}'.", SafeProp(() => targetList.Title, "?"));
            return;
        }

        int demoted = 0;
        foreach (var f in targetList.Fields.AsEnumerable())
        {
            if (SafeProp(() => f.Hidden, false) || SafeProp(() => f.ReadOnlyField, false)) continue;
            if (!SafeProp(() => f.Required, false)) continue;
            var name = SafeProp(() => f.InternalName, "");
            // Title is built-in and SP enforces it; leave it alone.
            if (string.Equals(name, "Title", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                f.Required = false;
                await f.UpdateAsync().ConfigureAwait(false);
                demoted++;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not demote Required on '{Field}'.", name);
            }
            cancellationToken.ThrowIfCancellationRequested();
        }
        if (demoted > 0)
        {
            _logger.LogInformation("Demoted {Count} Required field(s) to optional on '{Title}' so AddItem can succeed.",
                demoted, SafeProp(() => targetList.Title, "?"));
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

    /// <summary>
    /// Cheap Id probe on a raw source item, used by the resume guard before any
    /// other work on that item. Deliberately does not reuse the main extraction
    /// loop: the whole point is to decide "skip or not" without paying for
    /// field conversion, user resolution or a throttling slot.
    /// SharePoint REST returns the key as "Id" or "ID" depending on the surface.
    /// </summary>
    internal static bool TryReadSourceItemId(System.Text.Json.JsonElement itemEl, out int sourceItemId)
    {
        sourceItemId = 0;
        if ((itemEl.TryGetProperty("Id", out var idEl) || itemEl.TryGetProperty("ID", out idEl))
            && idEl.ValueKind == System.Text.Json.JsonValueKind.Number
            && idEl.TryGetInt32(out var parsed)
            && parsed > 0)
        {
            sourceItemId = parsed;
            return true;
        }
        return false;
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

    /// <summary>
    /// Bootstrap source→target ItemId mappings by matching items on Title.
    /// Used when a list's content was skipped (target pre-existed + Skip
    /// policy, or no items copied for any reason) but dependent lists need
    /// the ItemId mapping populated for their Lookup remap. ShareGate's
    /// classic "match existing items by Title" behaviour: first match wins
    /// on duplicates, mismatches are silently ignored. Reads via raw REST
    /// (same path the copy pipeline uses) so we don't trip the PnP.Core
    /// 1.15 FORMS bug.
    /// </summary>
    private async Task<int> BootstrapItemIdMappingByTitleAsync(
        Job job,
        PnP.Core.Services.PnPContext sourceCtx,
        PnP.Core.Services.PnPContext targetCtx,
        Guid sourceListId,
        Guid targetListId,
        CancellationToken cancellationToken)
    {
        var targetByTitle = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int dupTitles = 0;
        foreach (var t in await ReadIdTitlePagesAsync(targetCtx, targetListId, cancellationToken).ConfigureAwait(false))
        {
            var key = (t.Title ?? string.Empty).Trim();
            if (key.Length == 0) continue;
            if (!targetByTitle.TryAdd(key, t.Id)) dupTitles++;
        }

        int matched = 0, unmatched = 0;
        foreach (var s in await ReadIdTitlePagesAsync(sourceCtx, sourceListId, cancellationToken).ConfigureAwait(false))
        {
            var key = (s.Title ?? string.Empty).Trim();
            if (key.Length == 0) { unmatched++; continue; }
            if (targetByTitle.TryGetValue(key, out var tgtId))
            {
                await PersistItemIdMappingAsync(job.Id, sourceListId, s.Id, tgtId, cancellationToken).ConfigureAwait(false);
                matched++;
            }
            else unmatched++;
        }

        _logger.LogInformation(
            "Bootstrapped {Matched} ItemId mappings on list {ListId} (skipped {Unmatched} unmatched, {Dups} target Title duplicates).",
            matched, sourceListId, unmatched, dupTitles);
        return matched;
    }

    /// <summary>
    /// Page through a list's items via raw REST, pulling only Id + Title.
    /// Used by the bootstrap path — full enough to match items by Title,
    /// cheap enough that a 5000-row referential list comes back in one
    /// hop. Honours OData v4 (<c>@odata.nextLink</c>) and v3 (<c>__next</c>).
    /// </summary>
    private async Task<List<(int Id, string? Title)>> ReadIdTitlePagesAsync(
        PnP.Core.Services.PnPContext ctx,
        Guid listId,
        CancellationToken cancellationToken)
    {
        var apiBase = $"{ctx.Uri.GetLeftPart(UriPartial.Path).TrimEnd('/')}/_api/Web/Lists(guid'{listId:D}')/Items";
        string nextUrl = $"{apiBase}?$top=5000&$select=Id,Title";
        var rows = new List<(int Id, string? Title)>(256);
        int hops = 100;
        while (!string.IsNullOrEmpty(nextUrl) && hops-- > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string body;
            using (var http = _httpFactory.CreateClient("LinkkRest"))
            using (var req = new HttpRequestMessage(HttpMethod.Get, nextUrl))
            {
                req.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
                req.Headers.Add("OData-Version", "");
                await ctx.AuthenticationProvider.AuthenticateRequestAsync(ctx.Uri, req).ConfigureAwait(false);
                using var resp = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
                body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    _logger.LogDebug("ReadIdTitlePages REST GET {Code}: {Body}", (int)resp.StatusCode, Truncate(body, 200));
                    break;
                }
            }
            using var doc = System.Text.Json.JsonDocument.Parse(body);
            System.Text.Json.JsonElement valueArr;
            bool found = false;
            if (doc.RootElement.TryGetProperty("value", out var vEl) && vEl.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                valueArr = vEl; found = true;
            }
            else if (doc.RootElement.TryGetProperty("d", out var dEl)
                     && dEl.TryGetProperty("results", out var rEl)
                     && rEl.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                valueArr = rEl; found = true;
            }
            else
            {
                valueArr = default;
            }
            if (!found) break;

            foreach (var el in valueArr.EnumerateArray())
            {
                int id = el.TryGetProperty("Id", out var idEl) && idEl.ValueKind == System.Text.Json.JsonValueKind.Number
                    ? idEl.GetInt32() : 0;
                string? title = el.TryGetProperty("Title", out var tEl) && tEl.ValueKind == System.Text.Json.JsonValueKind.String
                    ? tEl.GetString() : null;
                if (id > 0) rows.Add((id, title));
            }

            nextUrl = "";
            if (doc.RootElement.TryGetProperty("@odata.nextLink", out var nl) && nl.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                nextUrl = nl.GetString() ?? "";
            }
            else if (doc.RootElement.TryGetProperty("d", out var dRoot)
                     && dRoot.TryGetProperty("__next", out var n3) && n3.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                nextUrl = n3.GetString() ?? "";
            }
        }
        return rows;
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
        // Try PnP.Core first, fall back to raw REST when the bulk views
        // load throws. The PnP path was returning 0 silently for lists hit
        // by the FORMS bug — that's why dependency-list views weren't being
        // replicated. Raw-REST view enumeration sidesteps the per-list-
        // metadata deser entirely.
        var sourceListGuid = SafeProp(() => sourceList.Id, Guid.Empty);
        List<SourceViewMeta> sourceViews;
        try
        {
            await sourceList.LoadAsync(l => l.Views.QueryProperties(
                v => v.Id, v => v.Title, v => v.Hidden, v => v.PersonalView, v => v.DefaultView,
                v => v.ViewQuery, v => v.RowLimit, v => v.Paged,
                v => v.ViewFields, v => v.CustomFormatter)).ConfigureAwait(false);
            sourceViews = new List<SourceViewMeta>();
            foreach (var sv in sourceList.Views.AsEnumerable())
            {
                var meta = new SourceViewMeta
                {
                    Id = SafeProp(() => sv.Id, Guid.Empty),
                    Title = SafeProp(() => sv.Title, ""),
                    Hidden = SafeProp(() => sv.Hidden, false),
                    PersonalView = SafeProp(() => sv.PersonalView, false),
                    DefaultView = SafeProp(() => sv.DefaultView, false),
                    ViewQuery = SafeProp(() => sv.ViewQuery, ""),
                    RowLimit = SafeReadRowLimit(sv),
                    Paged = SafeProp(() => sv.Paged, true),
                    CustomFormatter = SafeProp(() => sv.CustomFormatter, ""),
                };
                meta.ViewFields = await ResolveViewFieldsAsync(sourceList.PnPContext, sourceListGuid, meta.Id, sv, cancellationToken).ConfigureAwait(false);
                sourceViews.Add(meta);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "PnP source views load failed for '{Title}' — falling back to raw REST.", SafeProp(() => sourceList.Title, "?"));
            sourceViews = await LoadSourceViewsViaRestAsync(sourceList.PnPContext, sourceListGuid, cancellationToken).ConfigureAwait(false);
            if (sourceViews.Count == 0)
            {
                _logger.LogWarning("Raw REST views load also returned nothing for '{Title}' — skipping view replay.",
                    SafeProp(() => sourceList.Title, "?"));
                return 0;
            }
        }

        try
        {
            await targetList.LoadAsync(l => l.Views.QueryProperties(
                v => v.Id, v => v.Title, v => v.Hidden, v => v.DefaultView,
                v => v.ViewQuery, v => v.RowLimit, v => v.Paged,
                v => v.ViewFields, v => v.CustomFormatter)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Target views load partially failed; PnP collection-add still works on a fresh target.");
        }

        int created = 0, updated = 0;
        foreach (var meta in sourceViews)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (meta.Hidden || meta.PersonalView) continue;
            var title = meta.Title;
            if (string.IsNullOrEmpty(title)) continue;

            var viewFields = meta.ViewFields;
            var query = meta.ViewQuery;
            int? rowLimit = meta.RowLimit;
            var paged = meta.Paged;
            var setDefault = meta.DefaultView;
            var formatter = meta.CustomFormatter;

            try
            {
                // Two-pass matching:
                //   1. If this is the source's DEFAULT view, prefer the target's
                //      default view as match — title differences (locale, custom
                //      rename) shouldn't prevent overwriting "All Items" when
                //      both are flagged DefaultView.
                //   2. Else fall back to a case-insensitive title match.
                IView? existing = null;
                if (setDefault)
                {
                    existing = targetList.Views.AsEnumerable()
                        .FirstOrDefault(t => SafeProp(() => t.DefaultView, false));
                }
                existing ??= targetList.Views.AsEnumerable()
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
                    // If we matched by default-flag but titles differ, rename
                    // target to the source title so the user sees consistent
                    // labels everywhere (URL bar, navigation, command bar).
                    var existingTitle = SafeProp(() => newView.Title, "");
                    if (!string.Equals(existingTitle, title, StringComparison.OrdinalIgnoreCase))
                    {
                        try { newView.Title = title; }
                        catch (Exception ex) { _logger.LogDebug(ex, "Could not rename target view from '{Old}' to '{New}'", existingTitle, title); }
                    }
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

                // ViewFields: clear-and-replay. We FORCE the replay for the
                // default view (typical user complaint: "AllItems on target
                // still shows SP defaults instead of source columns") because
                // ExtractViewFields(newView) can return an unreliable list
                // when the target view's IViewFieldCollection isn't fully
                // hydrated yet — making the SequenceEqual short-circuit the
                // replay even though the on-server columns differ.
                if (viewFields.Length > 0)
                {
                    var targetListGuid = SafeProp(() => targetList.Id, Guid.Empty);
                    var newViewGuid = SafeProp(() => newView.Id, Guid.Empty);
                    // Resolve target view's CURRENT columns through the raw-REST
                    // fallback chain so we can ACTUALLY remove them. Without
                    // this the replay was an append-only operation: PnP.Core
                    // 1.15 left IViewFieldCollection.Items un-hydrated for the
                    // target view, ExtractViewFields returned [], we removed
                    // nothing, then added the source columns — leaving the
                    // auto-created LinkTitle alongside our Title (the
                    // duplicate-Title bug the user reported).
                    var currentFields = await ResolveViewFieldsAsync(
                        targetList.PnPContext, targetListGuid, newViewGuid, newView, cancellationToken).ConfigureAwait(false);
                    var needsReplay = setDefault || !viewFields.SequenceEqual(currentFields, StringComparer.OrdinalIgnoreCase);
                    if (needsReplay)
                    {
                        try
                        {
                            await ReplayViewFieldsAsync(newView, currentFields, viewFields, cancellationToken).ConfigureAwait(false);
                            dirty = true;
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Failed to update ViewFields on '{Title}' — view kept with previous columns.", title);
                        }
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
    /// The caller provides the resolved <paramref name="currentFields"/> (typically
    /// from <see cref="ResolveViewFieldsAsync"/>) so the remove pass actually
    /// covers the auto-created LinkTitle / Modified / Created defaults instead of
    /// being a silent no-op when PnP.Core's IViewFieldCollection.Items wasn't
    /// hydrated.
    /// </summary>
    private static async Task ReplayViewFieldsAsync(IView view, string[] currentFields, string[] desiredFields, CancellationToken cancellationToken)
    {
        foreach (var f in currentFields)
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
    /// Resolve a view's ViewFields with three strategies, in order:
    ///   1. Read PnP.Core's already-hydrated <see cref="IView.ViewFields.Items"/>
    ///      (works when the bulk QueryProperties call populated it).
    ///   2. Per-view <c>LoadAsync(v => v.ViewFields)</c> — sometimes the bulk
    ///      load returns the IViewFieldCollection wrapper but with an empty
    ///      <c>Items</c> list; an explicit load on the view itself usually
    ///      hydrates it.
    ///   3. Raw SP REST against <c>/Views(guid'…')/ViewFields</c>, parsing
    ///      the legacy <c>{Items.results}</c> envelope. This is the only
    ///      path that survives PnP.Core 1.15's hydration regressions on
    ///      lists with the FORMS enum bug.
    /// Without this layered approach, the source view's column list would
    /// come through as an empty array and <see cref="ReplayViewFieldsAsync"/>
    /// short-circuits, leaving the target's AllItems view with the SP-default
    /// columns instead of the source's columns.
    /// </summary>
    private async Task<string[]> ResolveViewFieldsAsync(
        PnP.Core.Services.PnPContext ctx,
        Guid listId,
        Guid viewId,
        IView? view,
        CancellationToken cancellationToken)
    {
        if (view is not null)
        {
            var local = ExtractViewFields(view);
            if (local.Length > 0) return local;

            try
            {
                await view.LoadAsync(v => v.ViewFields).ConfigureAwait(false);
                local = ExtractViewFields(view);
                if (local.Length > 0) return local;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Per-view ViewFields LoadAsync failed; falling through to raw REST.");
            }
        }

        if (listId == Guid.Empty || viewId == Guid.Empty)
        {
            return Array.Empty<string>();
        }

        try
        {
            var apiUrl = $"{ctx.Uri.GetLeftPart(UriPartial.Path).TrimEnd('/')}/_api/Web/Lists(guid'{listId:D}')/Views(guid'{viewId:D}')/ViewFields";
            using var http = _httpFactory.CreateClient("LinkkRest");
            using var req = new HttpRequestMessage(HttpMethod.Get, apiUrl);
            req.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
            req.Headers.Add("OData-Version", "");
            await ctx.AuthenticationProvider.AuthenticateRequestAsync(ctx.Uri, req).ConfigureAwait(false);
            using var resp = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return Array.Empty<string>();
            var body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var doc = System.Text.Json.JsonDocument.Parse(body);

            // Possible response shapes:
            //   { "Items": ["Title", ...] }                      (modern)
            //   { "Items": { "results": ["Title", ...] } }       (verbose)
            //   { "d": { "Items": { "results": [...] } } }       (full verbose)
            //   { "value": ["Title", ...] }                      (some endpoints)
            return ExtractStringArray(doc.RootElement, "Items")
                ?? ExtractStringArray(doc.RootElement, "value")
                ?? Array.Empty<string>();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Raw REST ViewFields read failed for list {ListId} view {ViewId}.", listId, viewId);
            return Array.Empty<string>();
        }
    }

    private static string[]? ExtractStringArray(System.Text.Json.JsonElement root, string propName)
    {
        // Walk the JSON tree looking for {propName: [strings]} or {propName: {results: [strings]}}.
        // SP returns one form or the other depending on the OData header set.
        if (root.ValueKind != System.Text.Json.JsonValueKind.Object) return null;
        if (root.TryGetProperty(propName, out var el))
        {
            if (el.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                return el.EnumerateArray()
                    .Where(e => e.ValueKind == System.Text.Json.JsonValueKind.String)
                    .Select(e => e.GetString() ?? "")
                    .Where(s => !string.IsNullOrEmpty(s))
                    .ToArray();
            }
            if (el.ValueKind == System.Text.Json.JsonValueKind.Object
                && el.TryGetProperty("results", out var resultsEl)
                && resultsEl.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                return resultsEl.EnumerateArray()
                    .Where(e => e.ValueKind == System.Text.Json.JsonValueKind.String)
                    .Select(e => e.GetString() ?? "")
                    .Where(s => !string.IsNullOrEmpty(s))
                    .ToArray();
            }
        }
        if (root.TryGetProperty("d", out var dEl))
        {
            return ExtractStringArray(dEl, propName);
        }
        return null;
    }

    /// <summary>
    /// Plain-old-data shape used by <see cref="CopyViewsAsync"/> so the same
    /// application loop can consume views loaded either via PnP.Core or via
    /// raw REST. Decouples the source-side load (where 1.15 has FORMS issues)
    /// from the target-side write (where PnP.Core is reliable).
    /// </summary>
    private static int? SafeReadRowLimit(IView v)
    {
        try { return Convert.ToInt32(v.RowLimit); }
        catch { return 30; }
    }

    private sealed class SourceViewMeta
    {
        public Guid Id { get; set; }
        public string Title { get; set; } = "";
        public bool Hidden { get; set; }
        public bool PersonalView { get; set; }
        public bool DefaultView { get; set; }
        public string ViewQuery { get; set; } = "";
        public int? RowLimit { get; set; }
        public bool Paged { get; set; } = true;
        public string CustomFormatter { get; set; } = "";
        public string[] ViewFields { get; set; } = Array.Empty<string>();
    }

    /// <summary>
    /// Raw-REST source-views loader. Triggered when PnP.Core's bulk view
    /// load throws (the FORMS bug fires on list-level metadata too — even
    /// reading the views collection requires touching ListExperience).
    /// Issues a GET against <c>/Views?$select=...</c> and, for each view,
    /// a follow-up <c>/ViewFields</c> read so we get the per-view column
    /// list reliably (Views?$expand=ViewFields is not always honoured by
    /// SP REST in the no-metadata mode).
    /// </summary>
    private async Task<List<SourceViewMeta>> LoadSourceViewsViaRestAsync(
        PnP.Core.Services.PnPContext ctx,
        Guid listId,
        CancellationToken cancellationToken)
    {
        var result = new List<SourceViewMeta>();
        if (listId == Guid.Empty) return result;

        try
        {
            var apiUrl = $"{ctx.Uri.GetLeftPart(UriPartial.Path).TrimEnd('/')}/_api/Web/Lists(guid'{listId:D}')/Views?$select=Id,Title,Hidden,PersonalView,DefaultView,ViewQuery,RowLimit,Paged,CustomFormatter&$top=200";
            using var http = _httpFactory.CreateClient("LinkkRest");
            using var req = new HttpRequestMessage(HttpMethod.Get, apiUrl);
            req.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
            req.Headers.Add("OData-Version", "");
            await ctx.AuthenticationProvider.AuthenticateRequestAsync(ctx.Uri, req).ConfigureAwait(false);
            using var resp = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return result;
            var body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var doc = System.Text.Json.JsonDocument.Parse(body);

            System.Text.Json.JsonElement arr;
            if (doc.RootElement.TryGetProperty("value", out var vEl) && vEl.ValueKind == System.Text.Json.JsonValueKind.Array) arr = vEl;
            else if (doc.RootElement.TryGetProperty("d", out var dEl)
                     && dEl.TryGetProperty("results", out var rEl)
                     && rEl.ValueKind == System.Text.Json.JsonValueKind.Array) arr = rEl;
            else return result;

            foreach (var v in arr.EnumerateArray())
            {
                var meta = new SourceViewMeta();
                if (v.TryGetProperty("Id", out var idEl) && idEl.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    Guid.TryParse(idEl.GetString(), out var g);
                    meta.Id = g;
                }
                meta.Title = v.TryGetProperty("Title", out var tEl) && tEl.ValueKind == System.Text.Json.JsonValueKind.String ? tEl.GetString() ?? "" : "";
                meta.Hidden = v.TryGetProperty("Hidden", out var hEl) && hEl.ValueKind == System.Text.Json.JsonValueKind.True;
                meta.PersonalView = v.TryGetProperty("PersonalView", out var pvEl) && pvEl.ValueKind == System.Text.Json.JsonValueKind.True;
                meta.DefaultView = v.TryGetProperty("DefaultView", out var dvEl) && dvEl.ValueKind == System.Text.Json.JsonValueKind.True;
                meta.ViewQuery = v.TryGetProperty("ViewQuery", out var qEl) && qEl.ValueKind == System.Text.Json.JsonValueKind.String ? qEl.GetString() ?? "" : "";
                if (v.TryGetProperty("RowLimit", out var rlEl) && rlEl.ValueKind == System.Text.Json.JsonValueKind.Number && rlEl.TryGetInt32(out var rlv)) meta.RowLimit = rlv;
                meta.Paged = !v.TryGetProperty("Paged", out var pEl) || pEl.ValueKind != System.Text.Json.JsonValueKind.False;
                meta.CustomFormatter = v.TryGetProperty("CustomFormatter", out var cfEl) && cfEl.ValueKind == System.Text.Json.JsonValueKind.String ? cfEl.GetString() ?? "" : "";

                // Follow-up call to read the view's column list (raw REST,
                // since we don't have a PnP IView reference on this path).
                meta.ViewFields = await ResolveViewFieldsAsync(ctx, listId, meta.Id, view: null, cancellationToken).ConfigureAwait(false);

                result.Add(meta);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Raw REST views load failed for list {ListId}.", listId);
        }
        return result;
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
        IReadOnlyDictionary<string, IField> TargetFieldsByName,
        // Source InternalName → Target InternalName. Often identical, but
        // diverges when SP REST CreateFieldAsXml ignores the explicit
        // Name="…" attribute and URL-encodes the DisplayName instead
        // (e.g. source "StartDateTime" / target "Start_x0020_date").
        // Downstream code that writes target items must translate via
        // this map; downstream code that reads source items uses the
        // source name directly.
        IReadOnlyDictionary<string, string> SourceToTargetName);
}
