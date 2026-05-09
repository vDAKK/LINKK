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

    public SiteSchemaCopyService(IPnPContextProvider contexts, ILogger<SiteSchemaCopyService> logger)
    {
        _contexts = contexts;
        _logger = logger;
    }

    public async Task<SiteSchemaCopyResult> CopySiteColumnsAsync(
        TenantConnection source,
        TenantConnection target,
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
            "Site columns: created={Created} present={Present} skipped-oob={SkippedOob} failed={Failed}",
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

    public async Task<SiteContentTypesCopyResult> CopySiteContentTypesAsync(
        TenantConnection source,
        TenantConnection target,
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
            .Select(c => SafeProp(() => c.Id?.StringValue ?? "", ""))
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

            var ctId = SafeProp(() => sct.Id?.StringValue ?? "", "");
            if (string.IsNullOrEmpty(ctId))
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
        var sourceCtx = await _contexts.GetOrCreateAsync(source, cancellationToken).ConfigureAwait(false);
        var targetCtx = await _contexts.GetOrCreateAsync(target, cancellationToken).ConfigureAwait(false);

        try
        {
            await sourceCtx.Web.LoadAsync(w => w.Navigation).ConfigureAwait(false);
            await targetCtx.Web.LoadAsync(w => w.Navigation).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load Navigation collections — navigation copy skipped.");
            return new SiteNavigationCopyResult { TopNodesCreated = 0 };
        }

        var srcRoot = source.SiteUrl.AbsolutePath.TrimEnd('/');
        var tgtRoot = target.SiteUrl.AbsolutePath.TrimEnd('/');

        var (topCreated, topPresent, topFailed, topErrors) = await CopyNavCollectionAsync(
            sourceCtx.Web.Navigation.TopNavigationBar,
            targetCtx.Web.Navigation.TopNavigationBar,
            srcRoot, tgtRoot,
            "TopNavigationBar",
            cancellationToken).ConfigureAwait(false);

        var (qlCreated, qlPresent, qlFailed, qlErrors) = await CopyNavCollectionAsync(
            sourceCtx.Web.Navigation.QuickLaunch,
            targetCtx.Web.Navigation.QuickLaunch,
            srcRoot, tgtRoot,
            "QuickLaunch",
            cancellationToken).ConfigureAwait(false);

        var allErrors = new List<string>(topErrors);
        allErrors.AddRange(qlErrors);

        _logger.LogInformation(
            "Navigation: top created={Top}, ql created={QL}, failed={Failed}",
            topCreated, qlCreated, topFailed + qlFailed);

        return new SiteNavigationCopyResult
        {
            TopNodesCreated = topCreated,
            TopNodesAlreadyPresent = topPresent,
            QuickLaunchNodesCreated = qlCreated,
            QuickLaunchNodesAlreadyPresent = qlPresent,
            Failed = topFailed + qlFailed,
            Errors = allErrors,
        };
    }

    /// <summary>
    /// Walk a single source nav collection and add each missing node to the
    /// matching target collection. Match on Url to be idempotent; rewrite URLs
    /// that point inside the source site root to the target equivalent.
    /// Children are not recursed in this Phase 7 step — flat top-level only.
    /// </summary>
    private async Task<(int Created, int Present, int Failed, List<string> Errors)> CopyNavCollectionAsync(
        INavigationNodeCollection sourceColl,
        INavigationNodeCollection targetColl,
        string srcRoot,
        string tgtRoot,
        string label,
        CancellationToken cancellationToken)
    {
        int created = 0, present = 0, failed = 0;
        var errors = new List<string>();

        var existingTargetUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in targetColl.AsEnumerable())
        {
            var u = SafeProp(() => t.Url, "");
            if (!string.IsNullOrEmpty(u))
            {
                existingTargetUrls.Add(u);
            }
        }

        foreach (var src in sourceColl.AsEnumerable())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var title = SafeProp(() => src.Title, "");
            var url = SafeProp(() => src.Url, "");
            if (string.IsNullOrEmpty(title) || string.IsNullOrEmpty(url))
            {
                continue;
            }

            var rewritten = RewriteSiteUrl(url, srcRoot, tgtRoot);
            if (existingTargetUrls.Contains(rewritten))
            {
                present++;
                continue;
            }

            try
            {
                var opts = new NavigationNodeOptions
                {
                    Title = title,
                    Url = rewritten,
                };
                await targetColl.AddAsync(opts).ConfigureAwait(false);
                created++;
                existingTargetUrls.Add(rewritten);
            }
            catch (Exception ex)
            {
                failed++;
                errors.Add($"{label}/{title}: {ex.Message}");
                _logger.LogDebug(ex, "Failed to add navigation node {Title} to {Label}", title, label);
            }
        }

        return (created, present, failed, errors);
    }

    /// <summary>
    /// Rewrites a URL that points inside the source site path to the target site
    /// path. Leaves external / cross-site URLs untouched.
    /// </summary>
    private static string RewriteSiteUrl(string url, string srcRoot, string tgtRoot)
    {
        if (string.IsNullOrEmpty(url) || string.IsNullOrEmpty(srcRoot))
        {
            return url;
        }
        // Only rewrite path-prefix matches, not arbitrary substrings.
        if (url.StartsWith(srcRoot, StringComparison.OrdinalIgnoreCase))
        {
            return tgtRoot + url[srcRoot.Length..];
        }
        return url;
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
