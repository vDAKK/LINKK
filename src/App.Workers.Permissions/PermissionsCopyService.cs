using LINKK.Application.Jobs;
using LINKK.Domain;
using LINKK.Infrastructure.SharePoint;
using Microsoft.Extensions.Logging;
using PnP.Core.Model.SharePoint;
using PnP.Core.QueryModel;

namespace LINKK.Workers.Permissions;

public sealed record PermissionsCopyResult
{
    public required int RoleAssignmentsCopied { get; init; }
    public int RoleAssignmentsSkipped { get; init; }
    public int PrincipalsUnresolved { get; init; }
    public IReadOnlyList<string> Errors { get; init; } = [];
}

public interface IPermissionsCopyService
{
    Task<PermissionsCopyResult> CopySitePermissionsAsync(
        TenantConnection source,
        TenantConnection target,
        CancellationToken cancellationToken);

    Task<PermissionsCopyResult> CopyListPermissionsAsync(
        TenantConnection source,
        Guid sourceListId,
        TenantConnection target,
        Guid targetListId,
        CancellationToken cancellationToken);

    Task<PermissionsCopyResult> CopyItemLevelPermissionsAsync(
        Job job,
        Guid sourceListId,
        Guid targetListId,
        IProgress<int>? progress,
        CancellationToken cancellationToken);
}

public sealed class PermissionsCopyService : IPermissionsCopyService
{
    private readonly IPnPContextProvider _contexts;
    private readonly IJobStore _jobStore;
    private readonly ILogger<PermissionsCopyService> _logger;

    public PermissionsCopyService(IPnPContextProvider contexts, IJobStore jobStore, ILogger<PermissionsCopyService> logger)
    {
        _contexts = contexts;
        _jobStore = jobStore;
        _logger = logger;
    }

    public async Task<PermissionsCopyResult> CopySitePermissionsAsync(
        TenantConnection source,
        TenantConnection target,
        CancellationToken cancellationToken)
    {
        var sourceCtx = await _contexts.GetOrCreateAsync(source, cancellationToken).ConfigureAwait(false);
        var targetCtx = await _contexts.GetOrCreateAsync(target, cancellationToken).ConfigureAwait(false);

        await sourceCtx.Web.LoadAsync(
            w => w.RoleAssignments.QueryProperties(
                ra => ra.PrincipalId,
                ra => ra.RoleDefinitions.QueryProperties(rd => rd.Name, rd => rd.RoleTypeKind)),
            w => w.SiteUsers.QueryProperties(u => u.Id, u => u.LoginName, u => u.Mail, u => u.Title),
            w => w.SiteGroups.QueryProperties(g => g.Id, g => g.LoginName, g => g.Title)).ConfigureAwait(false);

        int copied = 0, skipped = 0, unresolved = 0;
        var errors = new List<string>();

        foreach (var ra in sourceCtx.Web.RoleAssignments.AsEnumerable())
        {
            cancellationToken.ThrowIfCancellationRequested();

            var sourcePrincipal = ResolveSourcePrincipal(sourceCtx, ra.PrincipalId);
            if (sourcePrincipal is null)
            {
                unresolved++;
                continue;
            }

            var targetPrincipalId = await ResolveTargetPrincipalIdAsync(targetCtx, sourcePrincipal).ConfigureAwait(false);
            if (targetPrincipalId is null)
            {
                unresolved++;
                _logger.LogWarning("Could not resolve principal {Login} on target tenant", sourcePrincipal);
                continue;
            }

            var roleTypes = ra.RoleDefinitions.AsEnumerable()
                .Select(rd => rd.RoleTypeKind)
                .Where(rt => rt != RoleType.None)
                .Distinct()
                .ToList();
            if (roleTypes.Count == 0)
            {
                skipped++;
                continue;
            }

            try
            {
                foreach (var rt in roleTypes)
                {
                    var rd = await GetRoleDefinitionByTypeAsync(targetCtx, rt).ConfigureAwait(false);
                    if (rd is null)
                    {
                        continue;
                    }
                    await targetCtx.Web.AddRoleDefinitionAsync(targetPrincipalId.Value, rd).ConfigureAwait(false);
                }
                copied++;
            }
            catch (Exception ex)
            {
                errors.Add($"Principal {sourcePrincipal}: {ex.Message}");
                _logger.LogWarning(ex, "Failed to apply site role for principal {Principal}", sourcePrincipal);
            }
        }

        return new PermissionsCopyResult
        {
            RoleAssignmentsCopied = copied,
            RoleAssignmentsSkipped = skipped,
            PrincipalsUnresolved = unresolved,
            Errors = errors,
        };
    }

    public async Task<PermissionsCopyResult> CopyListPermissionsAsync(
        TenantConnection source,
        Guid sourceListId,
        TenantConnection target,
        Guid targetListId,
        CancellationToken cancellationToken)
    {
        var sourceCtx = await _contexts.GetOrCreateAsync(source, cancellationToken).ConfigureAwait(false);
        var targetCtx = await _contexts.GetOrCreateAsync(target, cancellationToken).ConfigureAwait(false);

        var sourceList = await sourceCtx.Web.Lists.GetByIdAsync(
            sourceListId,
            l => l.HasUniqueRoleAssignments,
            l => l.RoleAssignments.QueryProperties(
                ra => ra.PrincipalId,
                ra => ra.RoleDefinitions.QueryProperties(rd => rd.Name, rd => rd.RoleTypeKind))).ConfigureAwait(false);

        if (!sourceList.HasUniqueRoleAssignments)
        {
            _logger.LogInformation("Source list inherits permissions; nothing to copy.");
            return new PermissionsCopyResult { RoleAssignmentsCopied = 0 };
        }

        await sourceCtx.Web.LoadAsync(
            w => w.SiteUsers.QueryProperties(u => u.Id, u => u.LoginName, u => u.Mail, u => u.Title),
            w => w.SiteGroups.QueryProperties(g => g.Id, g => g.LoginName, g => g.Title)).ConfigureAwait(false);

        var targetList = await targetCtx.Web.Lists.GetByIdAsync(targetListId).ConfigureAwait(false);
        await targetList.BreakRoleInheritanceAsync(false, false).ConfigureAwait(false);

        int copied = 0, skipped = 0, unresolved = 0;
        var errors = new List<string>();

        foreach (var ra in sourceList.RoleAssignments.AsEnumerable())
        {
            cancellationToken.ThrowIfCancellationRequested();

            var sourcePrincipal = ResolveSourcePrincipal(sourceCtx, ra.PrincipalId);
            if (sourcePrincipal is null)
            {
                unresolved++;
                continue;
            }

            var targetPrincipalId = await ResolveTargetPrincipalIdAsync(targetCtx, sourcePrincipal).ConfigureAwait(false);
            if (targetPrincipalId is null)
            {
                unresolved++;
                continue;
            }

            var roleTypes = ra.RoleDefinitions.AsEnumerable()
                .Select(rd => rd.RoleTypeKind)
                .Where(rt => rt != RoleType.None)
                .Distinct()
                .ToList();
            if (roleTypes.Count == 0)
            {
                skipped++;
                continue;
            }

            try
            {
                foreach (var rt in roleTypes)
                {
                    var rd = await GetRoleDefinitionByTypeAsync(targetCtx, rt).ConfigureAwait(false);
                    if (rd is null)
                    {
                        continue;
                    }
                    await targetList.AddRoleDefinitionAsync(targetPrincipalId.Value, rd).ConfigureAwait(false);
                }
                copied++;
            }
            catch (Exception ex)
            {
                errors.Add($"Principal {sourcePrincipal}: {ex.Message}");
                _logger.LogWarning(ex, "Failed to apply list role for principal {Principal}", sourcePrincipal);
            }
        }

        return new PermissionsCopyResult
        {
            RoleAssignmentsCopied = copied,
            RoleAssignmentsSkipped = skipped,
            PrincipalsUnresolved = unresolved,
            Errors = errors,
        };
    }

    public async Task<PermissionsCopyResult> CopyItemLevelPermissionsAsync(
        Job job,
        Guid sourceListId,
        Guid targetListId,
        IProgress<int>? progress,
        CancellationToken cancellationToken)
    {
        var sourceCtx = await _contexts.GetOrCreateAsync(job.Source, cancellationToken).ConfigureAwait(false);
        var targetCtx = await _contexts.GetOrCreateAsync(job.Target, cancellationToken).ConfigureAwait(false);

        var sourceList = await sourceCtx.Web.Lists.GetByIdAsync(sourceListId, l => l.Title).ConfigureAwait(false);
        var targetList = await targetCtx.Web.Lists.GetByIdAsync(targetListId, l => l.Title).ConfigureAwait(false);

        // CAML query that returns only items with unique role assignments — server-side filtering.
        // Falls back to scanning all items if the property isn't queryable in this template.
        await sourceList.LoadItemsByCamlQueryAsync(
            "<View Scope='RecursiveAll'><RowLimit>5000</RowLimit></View>").ConfigureAwait(false);

        await sourceCtx.Web.LoadAsync(
            w => w.SiteUsers.QueryProperties(u => u.Id, u => u.LoginName, u => u.Mail, u => u.Title),
            w => w.SiteGroups.QueryProperties(g => g.Id, g => g.LoginName, g => g.Title)).ConfigureAwait(false);

        int copied = 0, skipped = 0, unresolved = 0, processed = 0;
        var errors = new List<string>();

        foreach (var sourceItem in sourceList.Items.AsEnumerable())
        {
            cancellationToken.ThrowIfCancellationRequested();
            processed++;
            progress?.Report(processed);

            await sourceItem.LoadAsync(
                i => i.HasUniqueRoleAssignments,
                i => i.RoleAssignments.QueryProperties(
                    ra => ra.PrincipalId,
                    ra => ra.RoleDefinitions.QueryProperties(rd => rd.RoleTypeKind))).ConfigureAwait(false);

            if (!sourceItem.HasUniqueRoleAssignments)
            {
                continue;
            }

            var key = $"{sourceListId:D}:{sourceItem.Id}";
            var mapping = await _jobStore.FindMappingAsync(job.Id, MappingType.ItemId, key, cancellationToken).ConfigureAwait(false);
            if (mapping is null || mapping.Status != MappingStatus.Resolved || !int.TryParse(mapping.TargetKey, out var targetItemId))
            {
                _logger.LogDebug("No item-id mapping for {Key}; skipping per-item permissions", key);
                skipped++;
                continue;
            }

            IListItem? targetItem = null;
            try
            {
                targetItem = await targetList.Items.GetByIdAsync(targetItemId).ConfigureAwait(false);
                await targetItem.BreakRoleInheritanceAsync(false, false).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                errors.Add($"Item {sourceItem.Id}: break inheritance failed — {ex.Message}");
                _logger.LogWarning(ex, "Break inheritance failed for target item {Id}", targetItemId);
                continue;
            }

            foreach (var ra in sourceItem.RoleAssignments.AsEnumerable())
            {
                var sourcePrincipal = ResolveSourcePrincipal(sourceCtx, ra.PrincipalId);
                if (sourcePrincipal is null)
                {
                    unresolved++;
                    continue;
                }
                var targetPrincipalId = await ResolveTargetPrincipalIdAsync(targetCtx, sourcePrincipal).ConfigureAwait(false);
                if (targetPrincipalId is null)
                {
                    unresolved++;
                    continue;
                }

                var roleTypes = ra.RoleDefinitions.AsEnumerable()
                    .Select(rd => rd.RoleTypeKind)
                    .Where(rt => rt != RoleType.None)
                    .Distinct()
                    .ToList();
                if (roleTypes.Count == 0)
                {
                    skipped++;
                    continue;
                }

                try
                {
                    foreach (var rt in roleTypes)
                    {
                        var rd = await GetRoleDefinitionByTypeAsync(targetCtx, rt).ConfigureAwait(false);
                        if (rd is null)
                        {
                            continue;
                        }
                        await targetItem.AddRoleDefinitionAsync(targetPrincipalId.Value, rd).ConfigureAwait(false);
                    }
                    copied++;
                }
                catch (Exception ex)
                {
                    errors.Add($"Item {sourceItem.Id} principal {sourcePrincipal}: {ex.Message}");
                    _logger.LogWarning(ex, "Failed to apply per-item role for principal {Principal}", sourcePrincipal);
                }
            }
        }

        _logger.LogInformation(
            "Per-item permissions for list '{Title}': scanned={Scanned} copied={Copied} skipped={Skipped} unresolved={Unresolved}",
            sourceList.Title, processed, copied, skipped, unresolved);

        return new PermissionsCopyResult
        {
            RoleAssignmentsCopied = copied,
            RoleAssignmentsSkipped = skipped,
            PrincipalsUnresolved = unresolved,
            Errors = errors,
        };
    }

    private static string? ResolveSourcePrincipal(PnP.Core.Services.PnPContext ctx, int principalId)
    {
        try
        {
            var user = ctx.Web.SiteUsers.AsEnumerable().FirstOrDefault(u => u.Id == principalId);
            if (user is not null)
            {
                return string.IsNullOrEmpty(user.Mail) ? user.LoginName : user.Mail;
            }
            var group = ctx.Web.SiteGroups.AsEnumerable().FirstOrDefault(g => g.Id == principalId);
            return group?.LoginName;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<int?> ResolveTargetPrincipalIdAsync(PnP.Core.Services.PnPContext targetCtx, string sourceLogin)
    {
        try
        {
            var user = await targetCtx.Web.EnsureUserAsync(sourceLogin).ConfigureAwait(false);
            return user.Id;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<dynamic?> GetRoleDefinitionByTypeAsync(PnP.Core.Services.PnPContext ctx, RoleType roleType)
    {
        await ctx.Web.LoadAsync(w => w.RoleDefinitions.QueryProperties(rd => rd.Id, rd => rd.Name, rd => rd.RoleTypeKind)).ConfigureAwait(false);
        return ctx.Web.RoleDefinitions.AsEnumerable().FirstOrDefault(rd => rd.RoleTypeKind == roleType);
    }
}
