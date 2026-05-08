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
        await ctx.Web.LoadAsync(w => w.Lists.QueryProperties(
            l => l.Id,
            l => l.Title,
            l => l.ItemCount,
            l => l.TemplateType,
            l => l.Hidden,
            l => l.HasUniqueRoleAssignments)).ConfigureAwait(false);

        // Build a lightweight client-side URL hint from the connection's site URL +
        // the list title. PnP.Core 1.13's expression visitor doesn't cleanly load
        // RootFolder.ServerRelativeUrl or DefaultViewUrl from a list collection query,
        // so we don't fight the SDK on a purely cosmetic field.
        var siteRoot = connection.SiteUrl.GetLeftPart(UriPartial.Path).TrimEnd('/');

        var items = new List<DiscoveredItem>();
        foreach (var list in ctx.Web.Lists.AsEnumerable().Where(l => !l.Hidden))
        {
            var isLibrary = list.TemplateType == ListTemplateType.DocumentLibrary;
            items.Add(new DiscoveredItem
            {
                Title = list.Title,
                Url = $"{siteRoot}/{(isLibrary ? "" : "Lists/")}{Uri.EscapeDataString(list.Title)}",
                Kind = isLibrary ? DiscoveredItemKind.Library : DiscoveredItemKind.List,
                ListId = list.Id,
                ItemCount = list.ItemCount,
                Template = list.TemplateType.ToString(),
                HasUniqueRoleAssignments = list.HasUniqueRoleAssignments,
            });
        }

        return items.OrderBy(i => i.Title, StringComparer.OrdinalIgnoreCase).ToList();
    }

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
