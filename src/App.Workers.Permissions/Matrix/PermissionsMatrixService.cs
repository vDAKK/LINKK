using System.Diagnostics;
using LINKK.Domain;
using LINKK.Infrastructure.SharePoint;
using Microsoft.Extensions.Logging;
using PnP.Core.Model.Security;
using PnP.Core.Model.SharePoint;
using PnP.Core.QueryModel;

namespace LINKK.Workers.Permissions.Matrix;

public sealed record MatrixScanProgress(string CurrentObject, int Scanned, int Total)
{
    public double PercentComplete => Total > 0 ? (double)Scanned / Total : 0;
}

public interface IPermissionsMatrixService
{
    Task<PermissionsMatrixResult> ScanAsync(
        TenantConnection connection,
        PermissionsMatrixOptions options,
        IProgress<MatrixScanProgress>? progress,
        CancellationToken cancellationToken);
}

/// <summary>
/// Reads who has access to what across a site, without changing anything.
///
/// Deliberately read-only and separate from <see cref="PermissionsCopyService"/>:
/// that one resolves identities against a TARGET tenant and writes. This answers
/// a governance question about a single site, so it needs no target, no identity
/// mapping, and no job.
///
/// The PnP query shapes are the same ones the copy path already relies on, so
/// the two cannot disagree about what a role assignment is.
/// </summary>
public sealed class PermissionsMatrixService : IPermissionsMatrixService
{
    private readonly IPnPContextProvider _contexts;
    private readonly System.Net.Http.IHttpClientFactory _httpFactory;
    private readonly ILogger<PermissionsMatrixService> _logger;

    public PermissionsMatrixService(
        IPnPContextProvider contexts,
        System.Net.Http.IHttpClientFactory httpFactory,
        ILogger<PermissionsMatrixService> logger)
    {
        _contexts = contexts;
        _httpFactory = httpFactory;
        _logger = logger;
    }

    public async Task<PermissionsMatrixResult> ScanAsync(
        TenantConnection connection,
        PermissionsMatrixOptions options,
        IProgress<MatrixScanProgress>? progress,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var grants = new List<PermissionGrant>();
        var warnings = new List<string>();
        var inheriting = new List<string>();
        var scanned = 0;
        var unique = 0;

        var ctx = await _contexts.GetOrCreateAsync(connection, cancellationToken).ConfigureAwait(false);

        // Site users and groups are loaded once: every role assignment on every
        // object refers to a principal by id, and resolving those one by one
        // would be a round-trip per grant.
        await ctx.Web.LoadAsync(
            w => w.Title,
            w => w.RoleAssignments.QueryProperties(
                ra => ra.PrincipalId,
                ra => ra.RoleDefinitions.QueryProperties(rd => rd.Name, rd => rd.RoleTypeKind)),
            w => w.SiteUsers.QueryProperties(u => u.Id, u => u.LoginName, u => u.Mail, u => u.Title),
            w => w.SiteGroups.QueryProperties(
                g => g.Id, g => g.LoginName, g => g.Title,
                // Membership in the same round-trip: asking per group would be
                // a request each, and the matrix is useless without it.
                g => g.Users.QueryProperties(u => u.Id, u => u.LoginName, u => u.Mail, u => u.Title)))
            .ConfigureAwait(false);

        var groupMembers = ReadGroupMembers(ctx, options, warnings);

        var siteTitle = SafeTitle(() => ctx.Web.Title, connection.SiteUrl.ToString());

        // ── Site level ───────────────────────────────────────────────────────
        foreach (var ra in ctx.Web.RoleAssignments.AsEnumerable())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var grant = ToGrant(ctx, ra, PermissionScopeKind.Site, siteTitle,
                connection.SiteUrl.ToString(), listId: null, itemId: null, isInherited: false);
            if (grant is not null)
            {
                grants.Add(grant);
            }
        }
        // Snapshot before the loop: inheriting lists replay these, and adding
        // to `grants` while filtering it would compound.
        var siteGrants = grants.ToList();

        scanned++;
        unique++;   // the site root always owns its permissions
        progress?.Report(new MatrixScanProgress(siteTitle, scanned, scanned));

        if (!options.IncludeLists)
        {
            return Done(grants, scanned, unique, stopwatch, warnings, groupMembers, inheriting);
        }

        // ── Lists and libraries ──────────────────────────────────────────────
        List<(Guid Id, string Title)> lists;
        try
        {
            // Only the identity here. HasUniqueRoleAssignments is NOT populated
            // by a QueryProperties on the Lists collection - reading it off a
            // collection item throws "was not yet loaded". It is requested per
            // list below, the way CopyListPermissionsAsync already does it.
            await ctx.Web.LoadAsync(w => w.Lists.QueryProperties(
                l => l.Id, l => l.Title, l => l.Hidden))
                .ConfigureAwait(false);
            lists = ctx.Web.Lists.AsEnumerable()
                .Where(l => !l.Hidden)
                .Select(l => (l.Id, Title: SafeTitle(() => l.Title, "(sans titre)")))
                .ToList();
        }
        catch (Exception ex)
        {
            // PnP.Core 1.15 still trips on some list templates during
            // deserialization; a partial matrix beats no matrix.
            _logger.LogWarning(ex, "Could not enumerate lists for the permissions matrix.");
            warnings.Add($"Énumération des listes incomplète : {ex.Message}");
            return Done(grants, scanned, unique, stopwatch, warnings, groupMembers, inheriting);
        }

        var total = lists.Count + 1;

        foreach (var list in lists)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var title = list.Title;
            progress?.Report(new MatrixScanProgress(title, scanned, total));

            try
            {
                // Single round-trip per list: the inheritance flag and the role
                // assignments together. This is the shape the copy path proved.
                var loaded = await ctx.Web.Lists.GetByIdAsync(
                    list.Id,
                    l => l.HasUniqueRoleAssignments,
                    l => l.RoleAssignments.QueryProperties(
                        ra => ra.PrincipalId,
                        ra => ra.RoleDefinitions.QueryProperties(rd => rd.Name, rd => rd.RoleTypeKind)))
                    .ConfigureAwait(false);

                if (!loaded.HasUniqueRoleAssignments)
                {
                    inheriting.Add($"list:{list.Id:D}");

                    // Inheriting list: it carries the site's grants. Recording
                    // them keeps the column meaningful instead of blank, which
                    // would read as "nobody has access".
                    if (options.IncludeInherited)
                    {
                        foreach (var siteGrant in siteGrants)
                        {
                            grants.Add(siteGrant with
                            {
                                Scope = PermissionScopeKind.List,
                                ObjectTitle = title,
                                ListId = list.Id,
                                ObjectUrl = null,
                                IsInherited = true,
                            });
                        }
                    }
                    scanned++;
                    continue;
                }

                unique++;

                foreach (var ra in loaded.RoleAssignments.AsEnumerable())
                {
                    var grant = ToGrant(ctx, ra, PermissionScopeKind.List, title,
                        objectUrl: null, listId: list.Id, itemId: null, isInherited: false);
                    if (grant is not null)
                    {
                        grants.Add(grant);
                    }
                }

                if (options.IncludeItemLevel)
                {
                    await ScanItemsAsync(ctx, list.Id, title, options, grants, warnings, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Permission read failed for list {Title}", title);
                warnings.Add($"{title} : {ex.Message}");
            }

            scanned++;
        }

        progress?.Report(new MatrixScanProgress("Terminé", scanned, total));
        return Done(grants, scanned, unique, stopwatch, warnings, groupMembers, inheriting);
    }

    /// <summary>
    /// Items that broke inheritance. Capped hard: a library where everything
    /// was shared individually would otherwise produce thousands of columns
    /// nobody can read, and thousands of reads nobody asked for.
    /// </summary>
    private async Task ScanItemsAsync(
        PnP.Core.Services.PnPContext ctx,
        Guid listId,
        string listTitle,
        PermissionsMatrixOptions options,
        List<PermissionGrant> grants,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        try
        {
            // HasUniqueRoleAssignments is declared on ISecurableObject, not on
            // IListItem, and PnP's query translator does not project it for an
            // item - which is why asking for it through GetByIdAsync kept
            // throwing "was not yet loaded". SharePoint REST *does* expose it
            // as a selectable field, and returns the whole list in one request
            // instead of one round-trip per item.
            var unique = await ReadItemsWithUniquePermissionsAsync(
                ctx, listId, options.MaxItemsPerList, cancellationToken).ConfigureAwait(false);

            var probed = unique.Probed;

            foreach (var (itemId, itemTitle) in unique.Items)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Only now, and only for items that actually broke inheritance,
                // do we pay for a per-item read of the assignments.
                var list = await ctx.Web.Lists.GetByIdAsync(listId).ConfigureAwait(false);
                var item = await list.Items.GetByIdAsync(
                    itemId,
                    i => i.RoleAssignments.QueryProperties(
                        ra => ra.PrincipalId,
                        ra => ra.RoleDefinitions.QueryProperties(rd => rd.Name, rd => rd.RoleTypeKind)))
                    .ConfigureAwait(false);

                var label = $"{listTitle} / {itemTitle}";
                foreach (var ra in item.RoleAssignments.AsEnumerable())
                {
                    var grant = ToGrant(ctx, ra, PermissionScopeKind.Item, label,
                        objectUrl: null, listId: listId, itemId: itemId, isInherited: false);
                    if (grant is not null)
                    {
                        grants.Add(grant);
                    }
                }
            }

            if (probed == options.MaxItemsPerList)
            {
                warnings.Add(
                    $"{listTitle} : seuls les {options.MaxItemsPerList} premiers items ont été examinés " +
                    "— au-delà, l'existence de permissions spécifiques est inconnue.");
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Item-level permission read failed for {Title}", listTitle);
            warnings.Add($"{listTitle} (items) : {ex.Message}");
        }
    }

    /// <summary>
    /// Turns a role assignment into a grant, resolving the principal against the
    /// site users/groups loaded up front. Returns null for a principal we cannot
    /// name — showing an unnamed row would be worse than omitting it.
    /// </summary>
    private static PermissionGrant? ToGrant(
        PnP.Core.Services.PnPContext ctx,
        IRoleAssignment ra,
        PermissionScopeKind scope,
        string objectTitle,
        string? objectUrl,
        Guid? listId,
        int? itemId,
        bool isInherited)
    {
        var (login, isGroup, display) = ResolvePrincipal(ctx, ra.PrincipalId);
        if (login is null)
        {
            return null;
        }

        var roles = ra.RoleDefinitions.AsEnumerable()
            .Select(rd => rd.Name)
            .Where(n => !string.IsNullOrEmpty(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (roles.Count == 0)
        {
            return null;
        }

        return new PermissionGrant
        {
            Scope = scope,
            ObjectTitle = objectTitle,
            ObjectUrl = objectUrl,
            ListId = listId,
            ItemId = itemId,
            PrincipalLogin = login,
            PrincipalDisplayName = display ?? login,
            IsGroup = isGroup,
            Roles = roles,
            IsInherited = isInherited,
        };
    }

    /// <summary>Same lookup the copy path uses, kept identical on purpose.</summary>
    private static (string? Login, bool IsGroup, string? DisplayName) ResolvePrincipal(
        PnP.Core.Services.PnPContext ctx, int principalId)
    {
        try
        {
            var user = ctx.Web.SiteUsers.AsEnumerable().FirstOrDefault(u => u.Id == principalId);
            if (user is not null)
            {
                var login = string.IsNullOrEmpty(user.Mail) ? user.LoginName : user.Mail;
                return (login, false, user.Title ?? login);
            }
            var group = ctx.Web.SiteGroups.AsEnumerable().FirstOrDefault(g => g.Id == principalId);
            if (group is not null)
            {
                return (group.LoginName, true, group.Title ?? group.LoginName);
            }
            return (null, false, null);
        }
        catch
        {
            return (null, false, null);
        }
    }

    /// <summary>
    /// Items that broke inheritance, read through SharePoint REST.
    ///
    /// One request per list rather than one per item: the field is selectable
    /// server-side, so filtering there costs a single call whatever the list
    /// size. Returns how many items were examined too, because "none found"
    /// and "none found in the first 200" are different answers.
    /// </summary>
    private async Task<(IReadOnlyList<(int Id, string Title)> Items, int Probed)>
        ReadItemsWithUniquePermissionsAsync(
            PnP.Core.Services.PnPContext ctx,
            Guid listId,
            int cap,
            CancellationToken cancellationToken)
    {
        var spHost = ctx.Uri.GetLeftPart(UriPartial.Authority);
        var sitePath = ctx.Uri.AbsolutePath.TrimEnd('/');
        var url =
            $"{spHost}{sitePath}/_api/web/lists(guid'{listId:D}')/items" +
            $"?$select=Id,Title,HasUniqueRoleAssignments&$top={cap}";

        using var http = _httpFactory.CreateClient();
        using var req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("Accept", "application/json;odata=nometadata");
        req.Headers.Add("OData-Version", "");
        await ctx.AuthenticationProvider.AuthenticateRequestAsync(ctx.Uri, req).ConfigureAwait(false);

        using var resp = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"REST {(int)resp.StatusCode} sur les items : {(body.Length > 200 ? body[..200] : body)}");
        }

        var items = new List<(int Id, string Title)>();
        var probed = 0;

        using var doc = System.Text.Json.JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("value", out var array)
            || array.ValueKind != System.Text.Json.JsonValueKind.Array)
        {
            return (items, 0);
        }

        foreach (var el in array.EnumerateArray())
        {
            probed++;
            if (!el.TryGetProperty("HasUniqueRoleAssignments", out var flag)
                || flag.ValueKind != System.Text.Json.JsonValueKind.True)
            {
                continue;
            }

            if (!el.TryGetProperty("Id", out var idEl) || !idEl.TryGetInt32(out var id))
            {
                continue;
            }

            var title = el.TryGetProperty("Title", out var t)
                        && t.ValueKind == System.Text.Json.JsonValueKind.String
                ? t.GetString() ?? $"#{id}"
                : $"#{id}";

            items.Add((id, title));
        }

        return (items, probed);
    }

    /// <summary>
    /// Membership of each SharePoint group, read from the already-loaded
    /// SiteGroups. An unreadable group (the signed-in account may not be
    /// allowed to view membership) is skipped with a warning rather than
    /// silently reported as empty — an empty group and an unreadable one mean
    /// very different things to a reviewer.
    /// </summary>
    private static Dictionary<string, IReadOnlyList<GroupMember>> ReadGroupMembers(
        PnP.Core.Services.PnPContext ctx,
        PermissionsMatrixOptions options,
        List<string> warnings)
    {
        var result = new Dictionary<string, IReadOnlyList<GroupMember>>(StringComparer.OrdinalIgnoreCase);
        if (!options.ExpandGroups)
        {
            return result;
        }

        foreach (var group in ctx.Web.SiteGroups.AsEnumerable())
        {
            try
            {
                var members = group.Users.AsEnumerable()
                    .Select(u => new GroupMember(
                        string.IsNullOrEmpty(u.Mail) ? u.LoginName : u.Mail,
                        u.Title ?? u.LoginName))
                    .Where(m => !string.IsNullOrEmpty(m.Login))
                    .ToList();

                result[group.LoginName] = members;
            }
            catch (Exception ex)
            {
                warnings.Add($"Membres du groupe « {group.Title} » illisibles : {ex.Message}");
            }
        }

        return result;
    }

    private static string SafeTitle(Func<string> read, string fallback)
    {
        try
        {
            var value = read();
            return string.IsNullOrWhiteSpace(value) ? fallback : value;
        }
        catch
        {
            return fallback;
        }
    }

    private static PermissionsMatrixResult Done(
        List<PermissionGrant> grants, int scanned, int unique,
        Stopwatch stopwatch, List<string> warnings,
        IReadOnlyDictionary<string, IReadOnlyList<GroupMember>>? groupMembers = null,
        IReadOnlyList<string>? inheriting = null) =>
        new()
        {
            Grants = grants,
            InheritingObjectKeys = inheriting ?? [],
            GroupMembers = groupMembers ?? new Dictionary<string, IReadOnlyList<GroupMember>>(),
            ObjectsScanned = scanned,
            ObjectsWithUniquePermissions = unique,
            Duration = stopwatch.Elapsed,
            Warnings = Summarise(warnings),
        };

    /// <summary>
    /// Collapses repeated failures into one line with a count. The first run of
    /// this screen produced the same message thirty times, which buried the one
    /// warning that differed.
    /// </summary>
    private static IReadOnlyList<string> Summarise(List<string> warnings) =>
        warnings
            .GroupBy(w => w[(w.IndexOf(" : ", StringComparison.Ordinal) + 1)..].Trim())
            .Select(g => g.Count() == 1
                ? g.First()
                : $"{g.Key} — {g.Count()} objet(s) concerné(s) : {string.Join(", ", g.Take(3).Select(w => w.Split(" : ")[0]))}{(g.Count() > 3 ? "…" : "")}")
            .ToList();
}
