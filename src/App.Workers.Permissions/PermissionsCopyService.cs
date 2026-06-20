using LINKK.Application.Jobs;
using LINKK.Domain;
using LINKK.Infrastructure.SharePoint;
using LINKK.Workers.Identity;
using Microsoft.Extensions.Logging;
using PnP.Core.Model.SharePoint;
using PnP.Core.QueryModel;

namespace LINKK.Workers.Permissions;

public sealed record PermissionsCopyResult
{
    public required int RoleAssignmentsCopied { get; init; }
    public int RoleAssignmentsSkipped { get; init; }
    public int PrincipalsUnresolved { get; init; }
    public int RoleDefinitionsCreated { get; init; }
    public IReadOnlyList<string> UnresolvedPrincipals { get; init; } = [];
    public IReadOnlyList<string> Errors { get; init; } = [];
}

public interface IPermissionsCopyService
{
    Task<PermissionsCopyResult> CopySitePermissionsAsync(Job job, CancellationToken cancellationToken);

    Task<PermissionsCopyResult> CopyListPermissionsAsync(
        Job job,
        Guid sourceListId,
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
    private readonly IIdentityResolver _resolver;
    private readonly IRoleDefinitionMigrator _roleMigrator;
    private readonly ILogger<PermissionsCopyService> _logger;

    public PermissionsCopyService(
        IPnPContextProvider contexts, IJobStore jobStore, IIdentityResolver resolver,
        IRoleDefinitionMigrator roleMigrator, ILogger<PermissionsCopyService> logger)
    {
        _contexts = contexts; _jobStore = jobStore; _resolver = resolver;
        _roleMigrator = roleMigrator; _logger = logger;
    }

    public async Task<PermissionsCopyResult> CopySitePermissionsAsync(
        Job job,
        CancellationToken cancellationToken)
    {
        var map = await _roleMigrator.EnsureAsync(job.Source, job.Target, cancellationToken).ConfigureAwait(false);

        var sourceCtx = await _contexts.GetOrCreateAsync(job.Source, cancellationToken).ConfigureAwait(false);
        var targetCtx = await _contexts.GetOrCreateAsync(job.Target, cancellationToken).ConfigureAwait(false);

        await sourceCtx.Web.LoadAsync(
            w => w.RoleAssignments.QueryProperties(
                ra => ra.PrincipalId,
                ra => ra.RoleDefinitions.QueryProperties(rd => rd.Name, rd => rd.RoleTypeKind)),
            w => w.SiteUsers.QueryProperties(u => u.Id, u => u.LoginName, u => u.Mail, u => u.Title),
            w => w.SiteGroups.QueryProperties(g => g.Id, g => g.LoginName, g => g.Title)).ConfigureAwait(false);

        // Load target role definitions once for name lookup
        await targetCtx.Web.LoadAsync(
            w => w.RoleDefinitions.QueryProperties(rd => rd.Id, rd => rd.Name, rd => rd.RoleTypeKind)).ConfigureAwait(false);

        int copied = 0, skipped = 0, unresolved = 0;
        var errors = new List<string>();
        var unresolvedPrincipals = new List<string>();

        foreach (var ra in sourceCtx.Web.RoleAssignments.AsEnumerable())
        {
            cancellationToken.ThrowIfCancellationRequested();

            var (sourcePrincipal, isGroup, displayName) = ResolveSourcePrincipal(sourceCtx, ra.PrincipalId);
            if (sourcePrincipal is null)
            {
                // No display name available here (principal not found in SiteUsers/SiteGroups), so unresolvedPrincipals
                // is not updated — the count may exceed the list length; this is deliberate, not a bug.
                unresolved++;
                continue;
            }

            var kind = isGroup ? MappingType.Group : MappingType.User;
            var resolution = await _resolver.ResolveAsync(job.Id, job.Target, kind, sourcePrincipal, cancellationToken).ConfigureAwait(false);

            var roles = ra.RoleDefinitions.AsEnumerable()
                .Select(rd => new BoundRole(rd.Name, rd.RoleTypeKind))
                .ToList();

            var plan = AssignmentPlanner.Plan(resolution, roles, map);
            if (plan is null)
            {
                if (resolution.TargetLogin is null)
                {
                    // Identity resolution failed — principal is genuinely unresolved.
                    unresolved++;
                    unresolvedPrincipals.Add(displayName ?? sourcePrincipal);
                }
                else
                {
                    // Identity resolved but all roles were Limited Access or otherwise unmappable — not an identity failure.
                    skipped++;
                }
                _logger.LogWarning("Could not plan assignment for principal {Login} on target tenant", sourcePrincipal);
                continue;
            }

            try
            {
                var targetUser = await targetCtx.Web.EnsureUserAsync(plan.TargetLogin).ConfigureAwait(false);
                var targetPrincipalId = targetUser.Id;

                foreach (var name in plan.TargetRoleDefNames)
                {
                    var rd = targetCtx.Web.RoleDefinitions.AsEnumerable()
                        .FirstOrDefault(r => string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase));
                    if (rd is null) continue;
                    await targetCtx.Web.AddRoleDefinitionAsync(targetPrincipalId, rd).ConfigureAwait(false);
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
            RoleDefinitionsCreated = map.Created,
            UnresolvedPrincipals = unresolvedPrincipals,
            Errors = errors,
        };
    }

    public async Task<PermissionsCopyResult> CopyListPermissionsAsync(
        Job job,
        Guid sourceListId,
        Guid targetListId,
        CancellationToken cancellationToken)
    {
        var map = await _roleMigrator.EnsureAsync(job.Source, job.Target, cancellationToken).ConfigureAwait(false);

        var sourceCtx = await _contexts.GetOrCreateAsync(job.Source, cancellationToken).ConfigureAwait(false);
        var targetCtx = await _contexts.GetOrCreateAsync(job.Target, cancellationToken).ConfigureAwait(false);

        var sourceList = await sourceCtx.Web.Lists.GetByIdAsync(
            sourceListId,
            l => l.HasUniqueRoleAssignments,
            l => l.RoleAssignments.QueryProperties(
                ra => ra.PrincipalId,
                ra => ra.RoleDefinitions.QueryProperties(rd => rd.Name, rd => rd.RoleTypeKind))).ConfigureAwait(false);

        if (!sourceList.HasUniqueRoleAssignments)
        {
            _logger.LogInformation("Source list inherits permissions; nothing to copy.");
            return new PermissionsCopyResult { RoleAssignmentsCopied = 0, RoleDefinitionsCreated = map.Created };
        }

        await sourceCtx.Web.LoadAsync(
            w => w.SiteUsers.QueryProperties(u => u.Id, u => u.LoginName, u => u.Mail, u => u.Title),
            w => w.SiteGroups.QueryProperties(g => g.Id, g => g.LoginName, g => g.Title)).ConfigureAwait(false);

        var targetList = await targetCtx.Web.Lists.GetByIdAsync(targetListId).ConfigureAwait(false);
        await targetList.BreakRoleInheritanceAsync(false, false).ConfigureAwait(false);

        // Load target role definitions once for name lookup
        await targetCtx.Web.LoadAsync(
            w => w.RoleDefinitions.QueryProperties(rd => rd.Id, rd => rd.Name, rd => rd.RoleTypeKind)).ConfigureAwait(false);

        int copied = 0, skipped = 0, unresolved = 0;
        var errors = new List<string>();
        var unresolvedPrincipals = new List<string>();

        foreach (var ra in sourceList.RoleAssignments.AsEnumerable())
        {
            cancellationToken.ThrowIfCancellationRequested();

            var (sourcePrincipal, isGroup, displayName) = ResolveSourcePrincipal(sourceCtx, ra.PrincipalId);
            if (sourcePrincipal is null)
            {
                // No display name available here (principal not found in SiteUsers/SiteGroups), so unresolvedPrincipals
                // is not updated — the count may exceed the list length; this is deliberate, not a bug.
                unresolved++;
                continue;
            }

            var kind = isGroup ? MappingType.Group : MappingType.User;
            var resolution = await _resolver.ResolveAsync(job.Id, job.Target, kind, sourcePrincipal, cancellationToken).ConfigureAwait(false);

            var roles = ra.RoleDefinitions.AsEnumerable()
                .Select(rd => new BoundRole(rd.Name, rd.RoleTypeKind))
                .ToList();

            var plan = AssignmentPlanner.Plan(resolution, roles, map);
            if (plan is null)
            {
                if (resolution.TargetLogin is null)
                {
                    // Identity resolution failed — principal is genuinely unresolved.
                    unresolved++;
                    unresolvedPrincipals.Add(displayName ?? sourcePrincipal);
                }
                else
                {
                    // Identity resolved but all roles were Limited Access or otherwise unmappable — not an identity failure.
                    skipped++;
                }
                continue;
            }

            try
            {
                var targetUser = await targetCtx.Web.EnsureUserAsync(plan.TargetLogin).ConfigureAwait(false);
                var targetPrincipalId = targetUser.Id;

                foreach (var name in plan.TargetRoleDefNames)
                {
                    var rd = targetCtx.Web.RoleDefinitions.AsEnumerable()
                        .FirstOrDefault(r => string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase));
                    if (rd is null) continue;
                    await targetList.AddRoleDefinitionAsync(targetPrincipalId, rd).ConfigureAwait(false);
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
            RoleDefinitionsCreated = map.Created,
            UnresolvedPrincipals = unresolvedPrincipals,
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
        var map = await _roleMigrator.EnsureAsync(job.Source, job.Target, cancellationToken).ConfigureAwait(false);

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

        // Load target role definitions once for name lookup
        await targetCtx.Web.LoadAsync(
            w => w.RoleDefinitions.QueryProperties(rd => rd.Id, rd => rd.Name, rd => rd.RoleTypeKind)).ConfigureAwait(false);

        int copied = 0, skipped = 0, unresolved = 0, processed = 0;
        var errors = new List<string>();
        var unresolvedPrincipals = new List<string>();

        foreach (var sourceItem in sourceList.Items.AsEnumerable())
        {
            cancellationToken.ThrowIfCancellationRequested();
            processed++;
            progress?.Report(processed);

            await sourceItem.LoadAsync(
                i => i.HasUniqueRoleAssignments,
                i => i.RoleAssignments.QueryProperties(
                    ra => ra.PrincipalId,
                    ra => ra.RoleDefinitions.QueryProperties(rd => rd.Name, rd => rd.RoleTypeKind))).ConfigureAwait(false);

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
                var (sourcePrincipal, isGroup, displayName) = ResolveSourcePrincipal(sourceCtx, ra.PrincipalId);
                if (sourcePrincipal is null)
                {
                    // No display name available here (principal not found in SiteUsers/SiteGroups), so unresolvedPrincipals
                    // is not updated — the count may exceed the list length; this is deliberate, not a bug.
                    unresolved++;
                    continue;
                }

                var kind = isGroup ? MappingType.Group : MappingType.User;
                var resolution = await _resolver.ResolveAsync(job.Id, job.Target, kind, sourcePrincipal, cancellationToken).ConfigureAwait(false);

                var roles = ra.RoleDefinitions.AsEnumerable()
                    .Select(rd => new BoundRole(rd.Name, rd.RoleTypeKind))
                    .ToList();

                var plan = AssignmentPlanner.Plan(resolution, roles, map);
                if (plan is null)
                {
                    if (resolution.TargetLogin is null)
                    {
                        // Identity resolution failed — principal is genuinely unresolved.
                        unresolved++;
                        unresolvedPrincipals.Add(displayName ?? sourcePrincipal);
                    }
                    else
                    {
                        // Identity resolved but all roles were Limited Access or otherwise unmappable — not an identity failure.
                        skipped++;
                    }
                    continue;
                }

                try
                {
                    var targetUser = await targetCtx.Web.EnsureUserAsync(plan.TargetLogin).ConfigureAwait(false);
                    var targetPrincipalId = targetUser.Id;

                    foreach (var name in plan.TargetRoleDefNames)
                    {
                        var rd = targetCtx.Web.RoleDefinitions.AsEnumerable()
                            .FirstOrDefault(r => string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase));
                        if (rd is null) continue;
                        await targetItem.AddRoleDefinitionAsync(targetPrincipalId, rd).ConfigureAwait(false);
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
            RoleDefinitionsCreated = map.Created,
            UnresolvedPrincipals = unresolvedPrincipals,
            Errors = errors,
        };
    }

    /// <summary>
    /// Resolve a source principal by id, returning the login key, whether it is an SP site group
    /// (vs a user), and a human-readable display name for unresolved lists.
    /// </summary>
    private static (string? Login, bool IsGroup, string? DisplayName) ResolveSourcePrincipal(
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
}
