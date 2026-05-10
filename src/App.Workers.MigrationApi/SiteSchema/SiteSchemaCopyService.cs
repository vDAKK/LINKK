using System.Xml.Linq;
using LINKK.Domain;
using LINKK.Infrastructure.SharePoint;
using Microsoft.Extensions.Logging;
using PnP.Core.Model.SharePoint;
using PnP.Core.QueryModel;

namespace LINKK.Workers.MigrationApi.SiteSchema;

/// <summary>
/// Copies the site-column layer from source web to target web. Operates at
/// <c>IWeb.Fields</c> rather than <c>IList.Fields</c>, so the result is reusable
/// across every list on the target site (proper SP information-architecture
/// fidelity, not per-list duplication).
/// </summary>
public sealed class SiteSchemaCopyService : ISiteSchemaCopyService
{
    private readonly IPnPContextProvider _contexts;
    private readonly ILogger<SiteSchemaCopyService> _logger;

    /// <summary>
    /// Group prefixes used by SharePoint for built-in / out-of-the-box site columns.
    /// These already exist on every modern SP site — recreating them via SchemaXml
    /// either conflicts (duplicate StaticName) or silently overrides server-managed
    /// behavior. We skip them so we only carry the user's custom additions.
    /// </summary>
    private static readonly string[] OobGroupPrefixes =
    [
        "_Hidden",
        "Core ",
        "Base Columns",
        "Extended Columns",
        "Document and Record Management",
        "Page Layout Columns",
        "Publishing Columns",
        "Reports",
        "Status Indicators",
        "Display Template Columns",
        "JavaScript Display Template Columns",
        "Enterprise Keywords Group",
    ];

    /// <summary>
    /// Group prefixes used by SharePoint for built-in / out-of-the-box content types.
    /// Custom CTs almost always live in user-named groups; OOB ones cluster in these.
    /// </summary>
    private static readonly string[] OobContentTypeGroupPrefixes =
    [
        "_Hidden",
        "Document Content Types",
        "List Content Types",
        "Folder Content Types",
        "Special Content Types",
        "Display Template Content Types",
        "Page Layout Content Types",
        "Publishing Content Types",
        "Group Work Content Types",
        "Business Intelligence",
    ];

    /// <summary>
    /// SharePoint creates these groups on every site (or activates them when a
    /// feature is turned on). Recreating a group with the same title would either
    /// no-op (already exists) or trip SP into rejecting the add — and these aren't
    /// "user-defined groups" in the IA sense anyway. Match prefix + suffix patterns
    /// since the actual title varies (e.g. "MySite Owners" / "Site Owners").
    /// </summary>
    private static readonly string[] OobSiteGroupSuffixes =
    [
        " Owners",
        " Members",
        " Visitors",
        " Viewers",
    ];

    private static readonly HashSet<string> OobSiteGroupExactNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Approvers",
        "Designers",
        "Hierarchy Managers",
        "Records Managers",
        "Quick Deploy Users",
        "Style Resource Readers",
        "Restricted Readers",
        "Translation Managers",
        "Excel Services Viewers",
        "Limited Access System Group For Membership Lists",
    };

    public SiteSchemaCopyService(IPnPContextProvider contexts, ILogger<SiteSchemaCopyService> logger)
    {
        _contexts = contexts;
        _logger = logger;
    }

    public Task<SiteSchemaCopyResult> CopySiteColumnsAsync(
        TenantConnection source,
        TenantConnection target,
        CancellationToken cancellationToken) =>
        CopySiteColumnsCoreAsync(source, target, restrictToIds: null, cancellationToken);

    public async Task<SiteSchemaCopyResult> CopyReferencedSiteColumnsAsync(
        TenantConnection source,
        TenantConnection target,
        IReadOnlyCollection<Guid> sourceListIds,
        CancellationToken cancellationToken)
    {
        // Walk the selected lists' Fields and collect every Id that's also
        // present on the source web — that intersection is the set of site
        // columns the lists actually depend on. SharePoint reuses the site
        // column's GUID when adding it to a list, so the list-field Id ==
        // site-column Id check is reliable.
        //
        // SAFETY NET: PnP.Core 1.15's recurring "FORMS" enum bug fires from
        // many JSON-deser paths, including Web.Fields and List.Fields loads.
        // If detection throws ENTIRELY (zero lists analysed) we'd silently
        // skip every site column — and the user's lists would then fail to
        // create their fields on target. So we fall back to copying the
        // FULL custom set in that case: the user lifted the toggle to save
        // time, but a working migration beats a fast broken one.
        bool detectionFailed = false;
        HashSet<Guid> referencedIds = [];
        int listsScanned = 0;
        try
        {
            (referencedIds, listsScanned) = await CollectReferencedSiteColumnIdsAsync(source, sourceListIds, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Site-column dependency detection threw — falling back to copying ALL custom site columns to keep dependent lists healthy.");
            detectionFailed = true;
        }

        if (detectionFailed || listsScanned == 0)
        {
            _logger.LogInformation("Site-column dep detection produced no analysable lists — falling back to full copy.");
            var full = await CopySiteColumnsCoreAsync(source, target, restrictToIds: null, cancellationToken).ConfigureAwait(false);
            return full with
            {
                Errors = [.. full.Errors, "Détection des dépendances impossible (chargement des champs des listes échoué) — toutes les colonnes personnalisées du site ont été copiées par sécurité."],
            };
        }

        if (referencedIds.Count == 0)
        {
            _logger.LogInformation("No site-column dependencies detected — none of the {N} list(s) reference a custom site column.", listsScanned);
            return new SiteSchemaCopyResult { FieldsCreated = 0 };
        }
        return await CopySiteColumnsCoreAsync(source, target, referencedIds, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Returns (referenced site-column IDs, count of lists actually analysed).
    /// The second value lets the caller distinguish "0 deps because nothing
    /// matched" from "0 deps because every list-Fields load failed".
    /// </summary>
    private async Task<(HashSet<Guid> Ids, int ListsScanned)> CollectReferencedSiteColumnIdsAsync(
        TenantConnection source,
        IReadOnlyCollection<Guid> sourceListIds,
        CancellationToken cancellationToken)
    {
        var sourceCtx = await _contexts.GetOrCreateAsync(source, cancellationToken).ConfigureAwait(false);

        // Snapshot the set of site-column Ids so we can intersect with each
        // list's field Ids. Wrapped in try/catch — if Web.Fields load tips
        // the FORMS bug, the caller treats this as "detection failed" and
        // falls back to the full copy.
        HashSet<Guid> siteColumnIds;
        try
        {
            await sourceCtx.Web.LoadAsync(w => w.Fields.QueryProperties(f => f.Id, f => f.InternalName)).ConfigureAwait(false);
            siteColumnIds = sourceCtx.Web.Fields.AsEnumerable()
                .Select(f => SafeProp(() => f.Id, Guid.Empty))
                .Where(id => id != Guid.Empty)
                .ToHashSet();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Web.Fields load failed during site-column dep detection.");
            return ([], 0);
        }

        var referenced = new HashSet<Guid>();
        int scanned = 0;
        foreach (var listId in sourceListIds)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var list = sourceCtx.Web.Lists.AsEnumerable()
                .FirstOrDefault(l => SafeProp(() => l.Id, Guid.Empty) == listId);
            if (list is null)
            {
                continue;
            }

            try
            {
                await list.LoadAsync(l => l.Fields.QueryProperties(f => f.Id)).ConfigureAwait(false);
                scanned++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Could not enumerate fields for list {Id} during dep-detection — skipping that list.", listId);
                continue;
            }

            // Don't filter on Hidden — a "hidden" list-field can still be a
            // valid binding to a site column we need to copy. The site-column
            // copy step itself decides whether to emit the column based on
            // its own Hidden flag at the WEB level.
            foreach (var f in list.Fields.AsEnumerable())
            {
                var fid = SafeProp(() => f.Id, Guid.Empty);
                if (fid != Guid.Empty && siteColumnIds.Contains(fid))
                {
                    referenced.Add(fid);
                }
            }
        }
        return (referenced, scanned);
    }

    private async Task<SiteSchemaCopyResult> CopySiteColumnsCoreAsync(
        TenantConnection source,
        TenantConnection target,
        HashSet<Guid>? restrictToIds,
        CancellationToken cancellationToken)
    {
        var sourceCtx = await _contexts.GetOrCreateAsync(source, cancellationToken).ConfigureAwait(false);
        var targetCtx = await _contexts.GetOrCreateAsync(target, cancellationToken).ConfigureAwait(false);

        await sourceCtx.Web.LoadAsync(w => w.Fields.QueryProperties(
            f => f.Id, f => f.InternalName, f => f.Title,
            f => f.Group, f => f.Hidden, f => f.ReadOnlyField,
            f => f.FieldTypeKind, f => f.SchemaXml)).ConfigureAwait(false);

        await targetCtx.Web.LoadAsync(w => w.Fields.QueryProperties(
            f => f.InternalName, f => f.Id)).ConfigureAwait(false);

        var existingTargetNames = targetCtx.Web.Fields.AsEnumerable()
            .Select(f => SafeProp(() => f.InternalName, ""))
            .Where(n => !string.IsNullOrEmpty(n))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        int created = 0, present = 0, skippedOob = 0, failed = 0;
        var errors = new List<string>();

        foreach (var f in sourceCtx.Web.Fields.AsEnumerable())
        {
            cancellationToken.ThrowIfCancellationRequested();

            var name = SafeProp(() => f.InternalName, "");
            if (string.IsNullOrEmpty(name))
            {
                continue;
            }

            // Auto-include filter: only act on the requested set of column
            // Ids when caller restricted the scope (dependency-only mode).
            if (restrictToIds is not null)
            {
                var fid = SafeProp(() => f.Id, Guid.Empty);
                if (fid == Guid.Empty || !restrictToIds.Contains(fid))
                {
                    continue;
                }
            }

            if (SafeProp(() => f.Hidden, false))
            {
                continue;
            }
            // Lookup site columns reference a list ID from the source web — we can't
            // resolve that to a target list ID at site-column time. Skip; if the user
            // re-uses the column on a list, the per-list provisioner handles the
            // ListId remap there.
            if (SafeProp(() => f.FieldTypeKind, FieldType.Text) == FieldType.Lookup)
            {
                continue;
            }

            var group = SafeProp(() => f.Group, "");
            if (IsOobGroup(group))
            {
                skippedOob++;
                continue;
            }

            if (existingTargetNames.Contains(name))
            {
                present++;
                continue;
            }

            var schemaXml = SafeProp(() => f.SchemaXml, "");
            if (string.IsNullOrEmpty(schemaXml))
            {
                _logger.LogDebug("Site column {Name} has empty SchemaXml — skipping.", name);
                continue;
            }

            try
            {
                var cleanedXml = SanitizeSchemaXml(schemaXml);
                await targetCtx.Web.Fields.AddFieldAsXmlAsync(cleanedXml).ConfigureAwait(false);
                created++;
                _logger.LogInformation("Created site column {Name} (group: {Group})", name, group);
            }
            catch (Exception ex)
            {
                failed++;
                errors.Add($"{name}: {ex.Message}");
                _logger.LogWarning(ex, "Failed to create site column {Name}", name);
            }
        }

        _logger.LogInformation(
            "Site columns ({Mode}): created={Created} present={Present} skipped-oob={SkippedOob} failed={Failed}",
            restrictToIds is null ? "all" : $"deps-only ({restrictToIds.Count})",
            created, present, skippedOob, failed);

        return new SiteSchemaCopyResult
        {
            FieldsCreated = created,
            FieldsAlreadyPresent = present,
            FieldsSkippedOob = skippedOob,
            FieldsFailed = failed,
            Errors = errors,
        };
    }

    public Task<SiteContentTypesCopyResult> CopySiteContentTypesAsync(
        TenantConnection source,
        TenantConnection target,
        CancellationToken cancellationToken) =>
        CopySiteContentTypesCoreAsync(source, target, restrictToIds: null, cancellationToken);

    public async Task<SiteContentTypesCopyResult> CopyReferencedSiteContentTypesAsync(
        TenantConnection source,
        TenantConnection target,
        IReadOnlyCollection<Guid> sourceListIds,
        CancellationToken cancellationToken)
    {
        // Same safety net as columns: if dep detection throws (PnP.Core 1.15
        // FORMS bug, etc.) we fall back to full custom-CT copy. The user
        // chose "no full copy" but a working migration trumps a fast broken one.
        bool detectionFailed = false;
        HashSet<string> referencedIds = new(StringComparer.OrdinalIgnoreCase);
        int listsScanned = 0;
        try
        {
            (referencedIds, listsScanned) = await CollectReferencedSiteContentTypeIdsAsync(source, sourceListIds, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Site content-type dependency detection threw — falling back to full custom CT copy.");
            detectionFailed = true;
        }

        if (detectionFailed || listsScanned == 0)
        {
            var full = await CopySiteContentTypesCoreAsync(source, target, restrictToIds: null, cancellationToken).ConfigureAwait(false);
            return full with
            {
                Errors = [.. full.Errors, "Détection des dépendances impossible — tous les content types personnalisés du site ont été copiés par sécurité."],
            };
        }

        if (referencedIds.Count == 0)
        {
            _logger.LogInformation("No site content-type dependencies detected — none of the {N} list(s) inherit from a custom CT.", listsScanned);
            return new SiteContentTypesCopyResult { ContentTypesCreated = 0 };
        }
        return await CopySiteContentTypesCoreAsync(source, target, referencedIds, cancellationToken).ConfigureAwait(false);
    }

    private async Task<(HashSet<string> Ids, int ListsScanned)> CollectReferencedSiteContentTypeIdsAsync(
        TenantConnection source,
        IReadOnlyCollection<Guid> sourceListIds,
        CancellationToken cancellationToken)
    {
        var sourceCtx = await _contexts.GetOrCreateAsync(source, cancellationToken).ConfigureAwait(false);

        // Snapshot custom (non-OOB) site CT Ids. List CTs that derive from one
        // of these will share the site CT's Id as a prefix of their hierarchical
        // StringId — that's how SharePoint encodes the parent-child chain.
        // Wrapped: a failure here is the FORMS-bug recurrence and the caller
        // treats it as "detection failed → full copy fallback".
        List<string> customSiteCtIds;
        try
        {
            await sourceCtx.Web.LoadAsync(w => w.ContentTypes.QueryProperties(
                c => c.Id, c => c.Group, c => c.Hidden)).ConfigureAwait(false);
            customSiteCtIds = sourceCtx.Web.ContentTypes.AsEnumerable()
                .Where(c => !SafeProp(() => c.Hidden, false))
                .Where(c => !IsOobContentTypeGroup(SafeProp(() => c.Group, "")))
                .Select(c => SafeProp(() => c.Id ?? "", ""))
                .Where(s => !string.IsNullOrEmpty(s))
                .ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Web.ContentTypes load failed during dep detection.");
            return (new HashSet<string>(StringComparer.OrdinalIgnoreCase), 0);
        }

        var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int scanned = 0;
        foreach (var listId in sourceListIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var list = sourceCtx.Web.Lists.AsEnumerable()
                .FirstOrDefault(l => SafeProp(() => l.Id, Guid.Empty) == listId);
            if (list is null) continue;

            try
            {
                await list.LoadAsync(l => l.ContentTypes.QueryProperties(c => c.Id, c => c.Name)).ConfigureAwait(false);
                scanned++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Could not load content types for list {Id} during dep-detection — skipping.", listId);
                continue;
            }

            foreach (var lct in list.ContentTypes.AsEnumerable())
            {
                var lctId = SafeProp(() => lct.Id ?? "", "");
                if (string.IsNullOrEmpty(lctId)) continue;

                // Walk every custom site CT and find the longest one whose Id is a
                // strict prefix of the list CT's Id — that's the closest custom
                // ancestor. (We also accept exact matches: a list might directly
                // expose a site CT without inheriting.)
                string? bestMatch = null;
                foreach (var siteCtId in customSiteCtIds)
                {
                    if (!lctId.StartsWith(siteCtId, StringComparison.OrdinalIgnoreCase)) continue;
                    if (bestMatch is null || siteCtId.Length > bestMatch.Length)
                    {
                        bestMatch = siteCtId;
                    }
                }
                if (bestMatch is not null)
                {
                    referenced.Add(bestMatch);
                }
            }
        }
        return (referenced, scanned);
    }

    private async Task<SiteContentTypesCopyResult> CopySiteContentTypesCoreAsync(
        TenantConnection source,
        TenantConnection target,
        HashSet<string>? restrictToIds,
        CancellationToken cancellationToken)
    {
        var sourceCtx = await _contexts.GetOrCreateAsync(source, cancellationToken).ConfigureAwait(false);
        var targetCtx = await _contexts.GetOrCreateAsync(target, cancellationToken).ConfigureAwait(false);

        await sourceCtx.Web.LoadAsync(w => w.ContentTypes.QueryProperties(
            c => c.Id, c => c.Name, c => c.Group, c => c.Description, c => c.Hidden,
            c => c.FieldLinks.QueryProperties(fl => fl.Name, fl => fl.Hidden, fl => fl.Required))).ConfigureAwait(false);

        await targetCtx.Web.LoadAsync(w => w.ContentTypes.QueryProperties(
            c => c.Id, c => c.Name)).ConfigureAwait(false);

        // PnP.Core's IContentTypeId is awkward to compare directly — wrap it as a string.
        var existingTargetCtIds = targetCtx.Web.ContentTypes.AsEnumerable()
            .Select(c => SafeProp(() => c.Id ?? "", ""))
            .Where(s => !string.IsNullOrEmpty(s))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        int created = 0, present = 0, skippedOob = 0, failed = 0, fieldLinksApplied = 0;
        var errors = new List<string>();

        foreach (var sct in sourceCtx.Web.ContentTypes.AsEnumerable())
        {
            cancellationToken.ThrowIfCancellationRequested();

            var name = SafeProp(() => sct.Name, "");
            if (string.IsNullOrEmpty(name)) continue;
            if (SafeProp(() => sct.Hidden, false)) continue;

            var group = SafeProp(() => sct.Group, "");
            if (IsOobContentTypeGroup(group))
            {
                skippedOob++;
                continue;
            }

            var ctId = SafeProp(() => sct.Id ?? "", "");
            if (string.IsNullOrEmpty(ctId))
            {
                continue;
            }

            // Auto-include filter: only act on the requested set when caller
            // restricted the scope (dependency-only mode).
            if (restrictToIds is not null && !restrictToIds.Contains(ctId))
            {
                continue;
            }

            if (existingTargetCtIds.Contains(ctId))
            {
                present++;
                continue;
            }

            var description = SafeProp(() => sct.Description, "");

            try
            {
                // Recreate the CT on target with the same hierarchical ID — that's
                // what preserves the parent-inheritance chain and lets lists later
                // reference the CT by the same identifier as source.
                var newCt = await targetCtx.Web.ContentTypes.AddAsync(ctId, name, description, group).ConfigureAwait(false);
                created++;

                // Replay field links — every CT carries its own list of field
                // bindings. We bind by InternalName, so site columns must already
                // be in place on target (CopySiteColumnsAsync runs first).
                fieldLinksApplied += await ReplayFieldLinksAsync(targetCtx, newCt, sct, cancellationToken).ConfigureAwait(false);

                _logger.LogInformation("Created site content type {Name} (id={Id}, group={Group})", name, ctId, group);
            }
            catch (Exception ex)
            {
                failed++;
                errors.Add($"{name}: {ex.Message}");
                _logger.LogWarning(ex, "Failed to create site content type {Name}", name);
            }
        }

        _logger.LogInformation(
            "Site content types: created={Created} present={Present} skipped-oob={SkippedOob} failed={Failed} field-links={Links}",
            created, present, skippedOob, failed, fieldLinksApplied);

        return new SiteContentTypesCopyResult
        {
            ContentTypesCreated = created,
            ContentTypesAlreadyPresent = present,
            ContentTypesSkippedOob = skippedOob,
            ContentTypesFailed = failed,
            FieldLinksApplied = fieldLinksApplied,
            Errors = errors,
        };
    }

    private async Task<int> ReplayFieldLinksAsync(
        PnP.Core.Services.PnPContext targetCtx,
        IContentType targetCt,
        IContentType sourceCt,
        CancellationToken cancellationToken)
    {
        // Make sure the target web's fields are loaded so we can resolve by InternalName.
        try
        {
            await targetCtx.Web.LoadAsync(w => w.Fields.QueryProperties(f => f.InternalName)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not refresh target web fields before applying CT field links");
        }

        int applied = 0;
        foreach (var fl in sourceCt.FieldLinks.AsEnumerable())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var flName = SafeProp(() => fl.Name, "");
            if (string.IsNullOrEmpty(flName)) continue;
            if (SafeProp(() => fl.Hidden, false)) continue;

            try
            {
                var targetField = targetCtx.Web.Fields.AsEnumerable()
                    .FirstOrDefault(f => string.Equals(SafeProp(() => f.InternalName, ""), flName, StringComparison.OrdinalIgnoreCase));
                if (targetField is null)
                {
                    _logger.LogDebug(
                        "Field link {Name} on CT {CT} skipped — field doesn't exist at target web level (likely OOB-only or list-scoped on source).",
                        flName, SafeProp(() => sourceCt.Name, "?"));
                    continue;
                }
                await targetCt.FieldLinks.AddAsync(targetField).ConfigureAwait(false);
                applied++;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to add field link {Name} on CT {CT}", flName, SafeProp(() => sourceCt.Name, "?"));
            }
        }
        return applied;
    }

    private static bool IsOobGroup(string group)
    {
        if (string.IsNullOrEmpty(group))
        {
            return false;
        }
        foreach (var prefix in OobGroupPrefixes)
        {
            if (group.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsOobContentTypeGroup(string group)
    {
        if (string.IsNullOrEmpty(group))
        {
            return false;
        }
        foreach (var prefix in OobContentTypeGroupPrefixes)
        {
            if (group.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    public async Task<SiteNavigationCopyResult> CopyNavigationAsync(
        TenantConnection source,
        TenantConnection target,
        CancellationToken cancellationToken)
    {
        // PnP.Core 1.13 has a known issue where loading Web.Navigation generates
        // an unresolved {Id} URL token in the underlying REST request. Even if we
        // catch the resulting exception, the PnPContext keeps the failed pending
        // request in its batch buffer, so the NEXT call against Web.* on the same
        // context (= every list copy that follows) fails with the same error.
        //
        // Until that's resolved (likely via RawRequestAsync or a fresh context),
        // the navigation copy is intentionally a no-op: the option is exposed
        // off-by-default and even when toggled on we return an empty result
        // rather than touching Web.Navigation. The interface is preserved so
        // a future fix is a drop-in.
        await Task.CompletedTask.ConfigureAwait(false);
        _logger.LogInformation(
            "Navigation copy skipped — PnP.Core 1.13 Web.Navigation LoadAsync poisons the shared context. Tracked for Phase 7.4.");
        _ = source; _ = target; _ = cancellationToken;
        return new SiteNavigationCopyResult
        {
            TopNodesCreated = 0,
            TopNodesAlreadyPresent = 0,
            QuickLaunchNodesCreated = 0,
            QuickLaunchNodesAlreadyPresent = 0,
            Failed = 0,
            Errors = ["Navigation copy disabled in this build — PnP.Core 1.13 limitation."],
        };
    }

    // Navigation per-collection copy + URL-rewrite helper removed in Phase 7.3
    // along with the disabled CopyNavigationAsync body — they referenced PnP.Core
    // navigation APIs that poison the shared context. Will reappear when the
    // service body is re-enabled with a context-isolated implementation.

    public async Task<SiteGroupsCopyResult> CopySiteGroupsAsync(
        TenantConnection source,
        TenantConnection target,
        CancellationToken cancellationToken)
    {
        var sourceCtx = await _contexts.GetOrCreateAsync(source, cancellationToken).ConfigureAwait(false);
        var targetCtx = await _contexts.GetOrCreateAsync(target, cancellationToken).ConfigureAwait(false);

        try
        {
            await sourceCtx.Web.LoadAsync(w => w.SiteGroups.QueryProperties(
                g => g.Id, g => g.Title, g => g.Description,
                g => g.AllowMembersEditMembership, g => g.OnlyAllowMembersViewMembership,
                g => g.AllowRequestToJoinLeave, g => g.AutoAcceptRequestToJoinLeave,
                g => g.RequestToJoinLeaveEmailSetting)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load source SiteGroups — site group copy skipped.");
            return new SiteGroupsCopyResult { GroupsCreated = 0 };
        }

        try
        {
            await targetCtx.Web.LoadAsync(w => w.SiteGroups.QueryProperties(g => g.Title)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load target SiteGroups — site group copy skipped.");
            return new SiteGroupsCopyResult { GroupsCreated = 0 };
        }

        var existingTargetTitles = targetCtx.Web.SiteGroups.AsEnumerable()
            .Select(g => SafeProp(() => g.Title, ""))
            .Where(t => !string.IsNullOrEmpty(t))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        int created = 0, present = 0, skippedOob = 0, failed = 0;
        var errors = new List<string>();

        foreach (var sg in sourceCtx.Web.SiteGroups.AsEnumerable())
        {
            cancellationToken.ThrowIfCancellationRequested();

            var title = SafeProp(() => sg.Title, "");
            if (string.IsNullOrEmpty(title))
            {
                continue;
            }
            if (IsOobSiteGroup(title))
            {
                skippedOob++;
                continue;
            }
            if (existingTargetTitles.Contains(title))
            {
                present++;
                continue;
            }

            var description = SafeProp(() => sg.Description, "");

            try
            {
                // PnP.Core 1.15 dropped GroupOptions: SiteGroups.AddAsync now takes a
                // bare title; everything else has to be set on the returned group and
                // pushed via UpdateAsync.
                var newGroup = await targetCtx.Web.SiteGroups.AddAsync(title).ConfigureAwait(false);
                try
                {
                    newGroup.Description = description;
                    newGroup.AllowMembersEditMembership = SafeProp(() => sg.AllowMembersEditMembership, false);
                    newGroup.OnlyAllowMembersViewMembership = SafeProp(() => sg.OnlyAllowMembersViewMembership, false);
                    newGroup.AllowRequestToJoinLeave = SafeProp(() => sg.AllowRequestToJoinLeave, false);
                    newGroup.AutoAcceptRequestToJoinLeave = SafeProp(() => sg.AutoAcceptRequestToJoinLeave, false);
                    newGroup.RequestToJoinLeaveEmailSetting = SafeProp(() => sg.RequestToJoinLeaveEmailSetting, "");
                    await newGroup.UpdateAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Group {Title} created but secondary properties failed to update", title);
                }
                created++;
                _logger.LogInformation("Created site group {Title}", title);
            }
            catch (Exception ex)
            {
                failed++;
                errors.Add($"{title}: {ex.Message}");
                _logger.LogWarning(ex, "Failed to create site group {Title}", title);
            }
        }

        _logger.LogInformation(
            "Site groups: created={Created} present={Present} skipped-oob={SkippedOob} failed={Failed}",
            created, present, skippedOob, failed);

        return new SiteGroupsCopyResult
        {
            GroupsCreated = created,
            GroupsAlreadyPresent = present,
            GroupsSkippedOob = skippedOob,
            GroupsFailed = failed,
            Errors = errors,
        };
    }

    private static bool IsOobSiteGroup(string title)
    {
        if (OobSiteGroupExactNames.Contains(title))
        {
            return true;
        }
        foreach (var suffix in OobSiteGroupSuffixes)
        {
            if (title.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    public async Task<SiteBrandingCopyResult> CopySiteBrandingAsync(
        TenantConnection source,
        TenantConnection target,
        CancellationToken cancellationToken)
    {
        var sourceCtx = await _contexts.GetOrCreateAsync(source, cancellationToken).ConfigureAwait(false);
        var targetCtx = await _contexts.GetOrCreateAsync(target, cancellationToken).ConfigureAwait(false);

        // Load the relevant chrome properties from source. Each is wrapped in its
        // own SafeProp so PnP.Core 1.x version differences (some of these were
        // added incrementally) don't take the whole step down.
        try
        {
            await sourceCtx.Web.LoadAsync(
                w => w.SiteLogoUrl,
                w => w.HeaderLayout,
                w => w.HeaderEmphasis,
                w => w.HideTitleInHeader,
                w => w.MegaMenuEnabled,
                w => w.QuickLaunchEnabled).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load source web branding properties — branding copy skipped.");
            return new SiteBrandingCopyResult { AppliedProperties = [], Errors = [ex.Message] };
        }

        try
        {
            await targetCtx.Web.LoadAsync(
                w => w.SiteLogoUrl,
                w => w.HeaderLayout,
                w => w.HeaderEmphasis,
                w => w.HideTitleInHeader,
                w => w.MegaMenuEnabled,
                w => w.QuickLaunchEnabled).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load target web branding properties — branding copy skipped.");
            return new SiteBrandingCopyResult { AppliedProperties = [], Errors = [ex.Message] };
        }

        var applied = new List<string>();
        var skipped = new List<string>();
        var errors = new List<string>();

        TryAssignBrandProp(applied, skipped, errors, "SiteLogoUrl",
            () => SafeProp(() => sourceCtx.Web.SiteLogoUrl, ""),
            v => targetCtx.Web.SiteLogoUrl = v);

        TryAssignBrandProp(applied, skipped, errors, "HeaderLayout",
            () => SafeProp(() => sourceCtx.Web.HeaderLayout, default(HeaderLayoutType?)),
            v => targetCtx.Web.HeaderLayout = v ?? targetCtx.Web.HeaderLayout);

        TryAssignBrandProp(applied, skipped, errors, "HeaderEmphasis",
            () => SafeProp(() => sourceCtx.Web.HeaderEmphasis, default(VariantThemeType?)),
            v => targetCtx.Web.HeaderEmphasis = v ?? targetCtx.Web.HeaderEmphasis);

        TryAssignBrandProp(applied, skipped, errors, "HideTitleInHeader",
            () => SafeProp(() => (bool?)sourceCtx.Web.HideTitleInHeader, null),
            v => { if (v is { } b) targetCtx.Web.HideTitleInHeader = b; });

        TryAssignBrandProp(applied, skipped, errors, "MegaMenuEnabled",
            () => SafeProp(() => (bool?)sourceCtx.Web.MegaMenuEnabled, null),
            v => { if (v is { } b) targetCtx.Web.MegaMenuEnabled = b; });

        TryAssignBrandProp(applied, skipped, errors, "QuickLaunchEnabled",
            () => SafeProp(() => (bool?)sourceCtx.Web.QuickLaunchEnabled, null),
            v => { if (v is { } b) targetCtx.Web.QuickLaunchEnabled = b; });

        if (applied.Count > 0)
        {
            try
            {
                await targetCtx.Web.UpdateAsync().ConfigureAwait(false);
                _logger.LogInformation("Site branding applied: {Properties}", string.Join(", ", applied));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to flush web branding update — target keeps its previous values.");
                errors.Add($"UpdateAsync: {ex.Message}");
            }
        }

        return new SiteBrandingCopyResult
        {
            AppliedProperties = applied,
            SkippedProperties = skipped,
            Errors = errors,
        };
    }

    /// <summary>
    /// Read-and-assign one branding property: get source value via <paramref name="getSource"/>,
    /// pass to <paramref name="setTarget"/>. Catches per-property so a failure on one
    /// (PnP.Core 1.x version mismatch, source value not loaded) doesn't poison the rest.
    /// </summary>
    private void TryAssignBrandProp<T>(
        List<string> applied, List<string> skipped, List<string> errors,
        string label,
        Func<T> getSource,
        Action<T> setTarget)
    {
        try
        {
            var v = getSource();
            // For nullable structs, treat null as "source not loaded" → skip.
            if (v is null)
            {
                skipped.Add(label);
                return;
            }
            setTarget(v);
            applied.Add(label);
        }
        catch (Exception ex)
        {
            errors.Add($"{label}: {ex.Message}");
            _logger.LogDebug(ex, "Branding prop {Label} skipped", label);
        }
    }

    public async Task<SubSitesCopyResult> CopySubSitesAsync(
        TenantConnection source,
        TenantConnection target,
        CancellationToken cancellationToken)
    {
        var sourceCtx = await _contexts.GetOrCreateAsync(source, cancellationToken).ConfigureAwait(false);
        var targetCtx = await _contexts.GetOrCreateAsync(target, cancellationToken).ConfigureAwait(false);

        try
        {
            await sourceCtx.Web.LoadAsync(w => w.Webs.QueryProperties(
                sw => sw.Id, sw => sw.Title, sw => sw.Url,
                sw => sw.Description, sw => sw.WebTemplate, sw => sw.WebTemplateConfiguration, sw => sw.Language)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to enumerate source sub-sites — sub-site copy skipped.");
            return new SubSitesCopyResult { SubSitesCreated = 0, Errors = [ex.Message] };
        }

        try
        {
            await targetCtx.Web.LoadAsync(w => w.Webs.QueryProperties(
                tw => tw.Id, tw => tw.Title, tw => tw.Url)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load target sub-sites — assuming none exist.");
        }

        // Build a set of relative URL slugs already present on target so re-runs
        // are idempotent.
        var existingSlugs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var tw in targetCtx.Web.Webs.AsEnumerable())
        {
            // PnP.Core 1.15: IWeb.Url is now Uri, not string.
            var url = SafeProp(() => tw.Url?.ToString() ?? "", "");
            var slug = ExtractRelativeSlug(url);
            if (!string.IsNullOrEmpty(slug))
            {
                existingSlugs.Add(slug);
            }
        }

        int created = 0, present = 0, failed = 0;
        var errors = new List<string>();
        var followUpUrls = new List<string>();

        foreach (var sw in sourceCtx.Web.Webs.AsEnumerable())
        {
            cancellationToken.ThrowIfCancellationRequested();

            var title = SafeProp(() => sw.Title, "");
            var url = SafeProp(() => sw.Url?.ToString() ?? "", "");
            if (string.IsNullOrEmpty(title) || string.IsNullOrEmpty(url))
            {
                continue;
            }

            var slug = ExtractRelativeSlug(url);
            if (string.IsNullOrEmpty(slug))
            {
                continue;
            }

            // Track the source URL so the user knows where to point a follow-up
            // migration when they want the sub-site CONTENT too.
            followUpUrls.Add(url);

            if (existingSlugs.Contains(slug))
            {
                present++;
                continue;
            }

            try
            {
                // PnP.Core 1.15:
                //   - IWeb.Configuration (short) was removed; the composed "STS#0"
                //     identifier is now exposed as IWeb.WebTemplateConfiguration (string).
                //   - IWeb.Language is now int (was uint).
                //   - WebOptions.WebTemplate → Template, UseSamePermissionsAsParentSite → InheritPermissions.
                var template = SafeProp(() => sw.WebTemplate, "STS") ?? "STS";
                var templateConfig = SafeProp(() => sw.WebTemplateConfiguration, "") ?? "";
                var fullTemplate = string.IsNullOrEmpty(templateConfig) ? $"{template}#0" : templateConfig;
                var description = SafeProp(() => sw.Description, "");
                var language = SafeProp(() => sw.Language, 1033);

                var opts = new WebOptions
                {
                    Title = title,
                    Url = slug,
                    Template = fullTemplate,
                    Description = description,
                    Language = language,
                    InheritPermissions = true,
                };
                await targetCtx.Web.Webs.AddAsync(opts).ConfigureAwait(false);
                created++;
                _logger.LogInformation("Created sub-site '{Title}' at /{Slug} (template {Template})", title, slug, fullTemplate);
            }
            catch (Exception ex)
            {
                failed++;
                errors.Add($"{title} (/{slug}): {ex.Message}");
                _logger.LogWarning(ex, "Failed to create sub-site {Title} at /{Slug}", title, slug);
            }
        }

        _logger.LogInformation(
            "Sub-sites: created={Created} present={Present} failed={Failed} content-to-migrate={Pending}",
            created, present, failed, followUpUrls.Count);

        return new SubSitesCopyResult
        {
            SubSitesCreated = created,
            SubSitesAlreadyPresent = present,
            SubSitesFailed = failed,
            ContentToMigrateSeparately = followUpUrls,
            Errors = errors,
        };
    }

    /// <summary>
    /// SP <c>IWeb.Url</c> is an absolute URL (https://tenant.sharepoint.com/sites/X/SubA).
    /// We only want the LAST segment as the new sub-site slug under the target web.
    /// </summary>
    private static string ExtractRelativeSlug(string fullUrl)
    {
        if (string.IsNullOrEmpty(fullUrl))
        {
            return "";
        }
        var trimmed = fullUrl.TrimEnd('/');
        var idx = trimmed.LastIndexOf('/');
        return idx >= 0 && idx < trimmed.Length - 1 ? trimmed[(idx + 1)..] : "";
    }

    /// <summary>
    /// Strip site-specific identity attributes from a field SchemaXml so the target
    /// web generates fresh ones. Same logic as the per-list provisioner — if we keep
    /// the original ID/SourceID, recreating the same field on a different web could
    /// conflict with an existing GUID or break the parent-binding.
    /// </summary>
    private static string SanitizeSchemaXml(string xml)
    {
        try
        {
            var doc = XDocument.Parse(xml);
            var root = doc.Root;
            if (root is null)
            {
                return xml;
            }
            foreach (var attrName in new[] { "ID", "SourceID", "Version", "WebId", "ListId", "ColName", "RowOrdinal", "PrimaryKey" })
            {
                root.Attribute(attrName)?.Remove();
            }
            return root.ToString(SaveOptions.DisableFormatting);
        }
        catch
        {
            return xml;
        }
    }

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
}
