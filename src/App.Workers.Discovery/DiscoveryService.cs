using LINKK.Domain;
using LINKK.Infrastructure.SharePoint;
using Microsoft.Extensions.Logging;
using PnP.Core.Model.SharePoint;
using PnP.Core.QueryModel;

namespace LINKK.Workers.Discovery;

public sealed class DiscoveryService : IDiscoveryService
{
    private readonly IPnPContextProvider _contexts;
    private readonly ILogger<DiscoveryService> _logger;

    public DiscoveryService(IPnPContextProvider contexts, ILogger<DiscoveryService> logger)
    {
        _contexts = contexts;
        _logger = logger;
    }

    public async Task<string> ProbeConnectionAsync(TenantConnection connection, CancellationToken cancellationToken)
    {
        var ctx = await _contexts.GetOrCreateAsync(connection, cancellationToken).ConfigureAwait(false);
        await ctx.Web.LoadAsync(w => w.Title, w => w.Url).ConfigureAwait(false);
        _logger.LogInformation("Connected to {Title} ({Url})", ctx.Web.Title, ctx.Web.Url);
        return ctx.Web.Title;
    }

    public async Task<IReadOnlyList<DiscoveredItem>> EnumerateListsAsync(TenantConnection connection, CancellationToken cancellationToken)
    {
        var ctx = await _contexts.GetOrCreateAsync(connection, cancellationToken).ConfigureAwait(false);

        // Two-tier load: full property set first, fall back to a minimal one if
        // PnP.Core 1.13 chokes on enum deserialization (e.g. "Requested value
        // 'FORMS' was not found" when a list returns a non-standard template/base
        // type). The minimal load drops every enum so the caller still gets a
        // populated list — just with default Template/HasUniqueRoleAssignments.
        try
        {
            await ctx.Web.LoadAsync(w => w.Lists.QueryProperties(
                l => l.Id,
                l => l.Title,
                l => l.ItemCount,
                l => l.TemplateType,
                l => l.Hidden,
                l => l.HasUniqueRoleAssignments)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Full-property list enumeration failed (likely PnP.Core 1.13 enum deserialization). Retrying with a minimal property set so the user still sees the lists.");
            try
            {
                await ctx.Web.LoadAsync(w => w.Lists.QueryProperties(
                    l => l.Id,
                    l => l.Title,
                    l => l.Hidden)).ConfigureAwait(false);
            }
            catch (Exception ex2)
            {
                _logger.LogError(ex2, "Minimal list enumeration also failed — returning empty.");
                return [];
            }
        }

        // Build a lightweight client-side URL hint from the connection's site URL +
        // the list title. PnP.Core 1.13's expression visitor doesn't cleanly load
        // RootFolder.ServerRelativeUrl or DefaultViewUrl from a list collection query,
        // so we don't fight the SDK on a purely cosmetic field.
        var siteRoot = connection.SiteUrl.GetLeftPart(UriPartial.Path).TrimEnd('/');

        // PnP.Core 1.13's QueryProperties visitor occasionally fails to hydrate certain
        // properties on individual collection items even after a successful LoadAsync —
        // touching such a property throws "Property X was not yet loaded". Read each
        // field defensively so a single mis-hydrated list cannot abort the whole
        // discovery pass; instead it lands in the UI with sensible defaults and a log line.
        var items = new List<DiscoveredItem>();
        foreach (var list in ctx.Web.Lists.AsEnumerable())
        {
            if (SafeRead(() => list.Hidden, defaultValue: false, "Hidden"))
            {
                continue;
            }

            var id = SafeRead(() => (Guid?)list.Id, defaultValue: null, "Id");
            var title = SafeRead(() => list.Title, defaultValue: id is { } g ? $"(list {g:D})" : "(unnamed)", "Title");
            var template = SafeRead(() => list.TemplateType, ListTemplateType.GenericList, "TemplateType");
            var itemCount = SafeRead(() => (int?)list.ItemCount, defaultValue: null, "ItemCount");
            var hasUnique = SafeRead(() => list.HasUniqueRoleAssignments, defaultValue: false, "HasUniqueRoleAssignments");

            var isLibrary = template == ListTemplateType.DocumentLibrary;
            items.Add(new DiscoveredItem
            {
                Title = title,
                Url = $"{siteRoot}/{(isLibrary ? "" : "Lists/")}{Uri.EscapeDataString(title)}",
                Kind = isLibrary ? DiscoveredItemKind.Library : DiscoveredItemKind.List,
                ListId = id,
                ItemCount = itemCount,
                Template = template.ToString(),
                HasUniqueRoleAssignments = hasUnique,
            });
        }

        return items.OrderBy(i => i.Title, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private T SafeRead<T>(Func<T> getter, T defaultValue, string propertyName)
    {
        try
        {
            return getter();
        }
        catch (Exception ex) when (IsPropertyNotLoaded(ex))
        {
            _logger.LogDebug(ex, "PnP property {Property} not hydrated; using default", propertyName);
            return defaultValue;
        }
    }

    private static bool IsPropertyNotLoaded(Exception ex) =>
        (ex.Message?.Contains("not yet loaded", StringComparison.OrdinalIgnoreCase) ?? false)
        || string.Equals(ex.GetType().Name, "ClientException", StringComparison.Ordinal);

    public async Task<IReadOnlyList<DiscoveredItem>> EnumerateSchemaAsync(TenantConnection connection, CancellationToken cancellationToken)
    {
        var ctx = await _contexts.GetOrCreateAsync(connection, cancellationToken).ConfigureAwait(false);
        await ctx.Web.LoadAsync(
            w => w.ContentTypes.QueryProperties(c => c.Id, c => c.Name, c => c.Group),
            w => w.Fields.QueryProperties(f => f.InternalName, f => f.Title, f => f.Group, f => f.Hidden)).ConfigureAwait(false);

        var items = new List<DiscoveredItem>();
        foreach (var ct in ctx.Web.ContentTypes.AsEnumerable())
        {
            items.Add(new DiscoveredItem
            {
                Title = ct.Name,
                Url = ct.Id ?? "",
                Kind = DiscoveredItemKind.ContentType,
                ContentTypeName = ct.Name,
            });
        }
        foreach (var f in ctx.Web.Fields.AsEnumerable().Where(f => !f.Hidden))
        {
            items.Add(new DiscoveredItem
            {
                Title = $"{f.Title} ({f.InternalName})",
                Url = f.InternalName,
                Kind = DiscoveredItemKind.Field,
            });
        }
        return items;
    }
}
