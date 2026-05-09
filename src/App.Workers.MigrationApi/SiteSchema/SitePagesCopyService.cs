using LINKK.Domain;
using LINKK.Infrastructure.SharePoint;
using Microsoft.Extensions.Logging;
using PnP.Core.Model.SharePoint;
using PnP.Core.QueryModel;

namespace LINKK.Workers.MigrationApi.SiteSchema;

/// <summary>
/// Modern (client-side) page copier. Phase 7.7 scope:
/// <list type="bullet">
/// <item>Enumerate non-system source pages from the <c>Site Pages</c> library.</item>
/// <item>Idempotent on target: skip if a page with the same name exists.</item>
/// <item>Recreate sections + columns with the same canvas layout.</item>
/// <item>Replay <b>Text</b> web parts verbatim (the bulk of user-authored content).</item>
/// <item><b>Skip</b> non-text web parts (Hero, News, Image, QuickLinks, custom SPFx, …)
/// — they need per-type marshalling that's tracked for a follow-up phase.</item>
/// </list>
/// </summary>
public sealed class SitePagesCopyService : ISitePagesCopyService
{
    private readonly IPnPContextProvider _contexts;
    private readonly ILogger<SitePagesCopyService> _logger;

    public SitePagesCopyService(IPnPContextProvider contexts, ILogger<SitePagesCopyService> logger)
    {
        _contexts = contexts;
        _logger = logger;
    }

    public async Task<SitePagesCopyResult> CopyModernPagesAsync(
        TenantConnection source,
        TenantConnection target,
        CancellationToken cancellationToken)
    {
        var sourceCtx = await _contexts.GetOrCreateAsync(source, cancellationToken).ConfigureAwait(false);
        var targetCtx = await _contexts.GetOrCreateAsync(target, cancellationToken).ConfigureAwait(false);

        IEnumerable<IPage> sourcePages;
        try
        {
            sourcePages = await sourceCtx.Web.GetPagesAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to enumerate source pages — modern page copy skipped.");
            return new SitePagesCopyResult { PagesCreated = 0, Errors = [ex.Message] };
        }

        // Build the set of existing target page names for idempotency.
        IEnumerable<IPage> targetPages;
        try
        {
            targetPages = await targetCtx.Web.GetPagesAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to enumerate target pages — assuming none exist.");
            targetPages = [];
        }
        var existingTargetNames = targetPages
            .Select(p => SafeProp(() => p.Name, ""))
            .Where(n => !string.IsNullOrEmpty(n))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Build the target tenant's available web-part components index ONCE per
        // run, so we can look up by WebPartId for every web part we encounter
        // across every page. Without this we'd round-trip the AvailableComponents
        // call per page which is several seconds per call.
        Dictionary<Guid, IPageComponent>? availableComponents = null;
        try
        {
            // We need a target page instance just to get AvailablePageComponents.
            var probePage = await targetCtx.Web.NewPageAsync().ConfigureAwait(false);
            var components = await probePage.AvailablePageComponentsAsync().ConfigureAwait(false);
            availableComponents = new Dictionary<Guid, IPageComponent>();
            foreach (var c in components)
            {
                if (Guid.TryParse(SafeProp(() => c.Id, ""), out var id))
                {
                    availableComponents[id] = c;
                }
            }
            _logger.LogInformation("Target tenant exposes {Count} page components for web part rehydration.", availableComponents.Count);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not load target's AvailablePageComponents — non-text web parts will fall back to placeholders.");
        }

        int created = 0, present = 0, failed = 0, textBlocks = 0, webPartsCopied = 0, webPartsSkipped = 0;
        var errors = new List<string>();

        foreach (var srcPage in sourcePages)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var name = SafeProp(() => srcPage.Name, "");
            if (string.IsNullOrEmpty(name))
            {
                continue;
            }
            if (existingTargetNames.Contains(name))
            {
                present++;
                continue;
            }

            try
            {
                var pageStats = await ReplayPageAsync(targetCtx, srcPage, name, availableComponents, cancellationToken).ConfigureAwait(false);
                created++;
                textBlocks += pageStats.TextCount;
                webPartsCopied += pageStats.WebPartsCopied;
                webPartsSkipped += pageStats.WebPartsSkipped;
                _logger.LogInformation("Page '{Name}' replayed (text: {Text}, web parts copied: {Copied}, skipped: {Skipped})",
                    name, pageStats.TextCount, pageStats.WebPartsCopied, pageStats.WebPartsSkipped);
            }
            catch (Exception ex)
            {
                failed++;
                errors.Add($"{name}: {ex.Message}");
                _logger.LogWarning(ex, "Failed to replay page {Name}", name);
            }
        }

        _logger.LogInformation(
            "Modern pages: created={Created} present={Present} failed={Failed} text={TextBlocks} wp-copied={WebPartsCopied} wp-skipped={WebPartsSkipped}",
            created, present, failed, textBlocks, webPartsCopied, webPartsSkipped);

        return new SitePagesCopyResult
        {
            PagesCreated = created,
            PagesAlreadyPresent = present,
            PagesFailed = failed,
            TextBlocksCopied = textBlocks,
            WebPartsCopied = webPartsCopied,
            WebPartsSkipped = webPartsSkipped,
            Errors = errors,
        };
    }

    private readonly record struct PageReplayStats(int TextCount, int WebPartsCopied, int WebPartsSkipped);

    /// <summary>
    /// Recreates a single page on target: title, layout, sections + columns,
    /// text web parts, and OOB web parts whose component is available on target.
    /// </summary>
    private async Task<PageReplayStats> ReplayPageAsync(
        PnP.Core.Services.PnPContext targetCtx,
        IPage srcPage,
        string name,
        Dictionary<Guid, IPageComponent>? availableComponents,
        CancellationToken cancellationToken)
    {
        var newPage = await targetCtx.Web.NewPageAsync().ConfigureAwait(false);

        // Title + layout type, best-effort.
        try { newPage.PageTitle = SafeProp(() => srcPage.PageTitle, name); } catch { }
        try { newPage.LayoutType = SafeProp(() => srcPage.LayoutType, newPage.LayoutType); } catch { }

        int textCount = 0;
        int wpCopied = 0;
        int wpSkipped = 0;

        foreach (var srcSection in srcPage.Sections)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CanvasSectionTemplate sectionTemplate;
            try
            {
                sectionTemplate = SafeProp(() => srcSection.Type, CanvasSectionTemplate.OneColumn);
            }
            catch
            {
                sectionTemplate = CanvasSectionTemplate.OneColumn;
            }

            // PnP.Core 1.15: AddSection now returns void; the new section is appended
            // to newPage.Sections, so we read it back from the tail.
            try
            {
                newPage.AddSection(sectionTemplate, srcPage.Sections.IndexOf(srcSection) + 1);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to add section of type {Type} on page {Name} — defaulting to OneColumn", sectionTemplate, name);
                newPage.AddSection(CanvasSectionTemplate.OneColumn, 1);
            }
            var newSection = newPage.Sections[^1];

            // Walk the source columns and replicate controls into the matching new column.
            for (int colIdx = 0; colIdx < srcSection.Columns.Count && colIdx < newSection.Columns.Count; colIdx++)
            {
                var srcCol = srcSection.Columns[colIdx];
                var tgtCol = newSection.Columns[colIdx];

                foreach (var ctrl in srcCol.Controls)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (ctrl is IPageText srcText)
                    {
                        var text = SafeProp(() => srcText.Text, "");
                        if (string.IsNullOrEmpty(text))
                        {
                            continue;
                        }
                        try
                        {
                            var newText = newPage.NewTextPart(text);
                            newPage.AddControl(newText, tgtCol);
                            textCount++;
                        }
                        catch (Exception ex)
                        {
                            _logger.LogDebug(ex, "Failed to add text part on page {Name}", name);
                        }
                    }
                    else if (ctrl is IPageWebPart srcWp)
                    {
                        var (copied, skipped) = await TryReplayWebPartAsync(newPage, tgtCol, srcWp, availableComponents, name).ConfigureAwait(false);
                        wpCopied += copied;
                        wpSkipped += skipped;
                    }
                    else
                    {
                        // Unknown control type. Placeholder.
                        wpSkipped++;
                        TryAddPlaceholder(newPage, tgtCol, "[Composant non-migré (type inconnu)]");
                    }
                }
            }
        }

        await newPage.SaveAsync(name).ConfigureAwait(false);
        return new PageReplayStats(textCount, wpCopied, wpSkipped);
    }

    /// <summary>
    /// Try to re-instantiate an OOB web part on target by matching its
    /// <c>WebPartId</c> against the target tenant's <c>AvailablePageComponents</c>
    /// catalog. If found, replay its <c>PropertiesJson</c> + <c>ServerProcessedContent</c>
    /// verbatim. If not, drop a placeholder so the user sees where the web part
    /// belonged. Returns (copied, skipped) counts (one or the other will be 1).
    /// </summary>
    private async Task<(int Copied, int Skipped)> TryReplayWebPartAsync(
        IPage newPage,
        ICanvasColumn tgtCol,
        IPageWebPart srcWp,
        Dictionary<Guid, IPageComponent>? availableComponents,
        string pageName)
    {
        var wpIdString = SafeProp(() => srcWp.WebPartId, "");
        var srcTitle = SafeProp(() => srcWp.Title, "");
        if (availableComponents is null
            || string.IsNullOrEmpty(wpIdString)
            || !Guid.TryParse(wpIdString, out var wpId)
            || !availableComponents.TryGetValue(wpId, out var component))
        {
            // No catalog match → placeholder.
            TryAddPlaceholder(newPage, tgtCol,
                $"[Web part non-migré : {(string.IsNullOrEmpty(srcTitle) ? wpIdString : srcTitle)}]");
            return (0, 1);
        }

        try
        {
            var newWp = newPage.NewWebPart(component);
            // Replay the JSON-encoded properties verbatim. Most OOB web parts
            // (Hero, Image, News, QuickLinks, People, Embed, FileViewer, …) round-trip
            // cleanly here. Custom SPFx parts will round-trip too as long as their
            // package is deployed on the target tenant.
            try { newWp.PropertiesJson = SafeProp(() => srcWp.PropertiesJson, ""); } catch { }
            // PnP.Core 1.15 made ServerProcessedContent a read-only JsonElement — there's
            // no public setter anymore. Hero/News/QuickLinks parts that store image refs
            // there will lose those refs on copy. The bulk of the part config still
            // round-trips via PropertiesJson above; this is a known fidelity gap from
            // the upstream SDK change.
            try { newWp.Title = string.IsNullOrEmpty(srcTitle) ? newWp.Title : srcTitle; } catch { }

            newPage.AddControl(newWp, tgtCol);
            return (1, 0);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex,
                "Web part {Title} ({Id}) failed to instantiate on page {Page} — falling back to placeholder.",
                srcTitle, wpIdString, pageName);
            TryAddPlaceholder(newPage, tgtCol,
                $"[Web part non-migré : {(string.IsNullOrEmpty(srcTitle) ? wpIdString : srcTitle)}]");
            return (0, 1);
        }
    }

    private static void TryAddPlaceholder(IPage newPage, ICanvasColumn tgtCol, string text)
    {
        try
        {
            var placeholder = newPage.NewTextPart($"<p><em>{System.Net.WebUtility.HtmlEncode(text)}</em></p>");
            newPage.AddControl(placeholder, tgtCol);
        }
        catch
        {
            // best-effort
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
