using System.Diagnostics;
using LINKK.Application.Audit;
using LINKK.Domain;
using LINKK.Infrastructure.SharePoint;
using Microsoft.Extensions.Logging;
using PnP.Core.Model.Security;
using PnP.Core.Model.SharePoint;
using PnP.Core.QueryModel;

namespace LINKK.Workers.Permissions.Matrix;

public interface IPermissionsEditService
{
    Task<PermissionApplyResult> ApplyAsync(
        TenantConnection connection,
        IReadOnlyList<PermissionChange> plannedChanges,
        IProgress<MatrixScanProgress>? progress,
        CancellationToken cancellationToken);
}

/// <summary>
/// Executes a planned set of permission changes against SharePoint.
///
/// This is the only place in the app that writes an ACL, and it is deliberately
/// dumb: it applies what <see cref="PermissionChangePlanner"/> decided, in the
/// order it decided, and does not second-guess. All the judgement lives in the
/// planner, where it can be tested without a tenant.
///
/// Two rules it does own:
///  - <b>Per-change isolation.</b> One failure never aborts the rest. Stopping
///    halfway through an ACL edit leaves a state nobody chose.
///  - <b>Every change is audited</b>, applied or failed. A permission edit that
///    left no trace would be the worst thing this tool could do.
/// </summary>
public sealed class PermissionsEditService : IPermissionsEditService
{
    private readonly IPnPContextProvider _contexts;
    private readonly IAuditTrail _audit;
    private readonly ILogger<PermissionsEditService> _logger;

    public PermissionsEditService(
        IPnPContextProvider contexts,
        IAuditTrail audit,
        ILogger<PermissionsEditService> logger)
    {
        _contexts = contexts;
        _audit = audit;
        _logger = logger;
    }

    public async Task<PermissionApplyResult> ApplyAsync(
        TenantConnection connection,
        IReadOnlyList<PermissionChange> plannedChanges,
        IProgress<MatrixScanProgress>? progress,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var outcomes = new List<PermissionChangeOutcome>(plannedChanges.Count);

        var ctx = await _contexts.GetOrCreateAsync(connection, cancellationToken).ConfigureAwait(false);

        // Role definitions are site-wide and every grant needs one; loading them
        // per change would be a round-trip each.
        await ctx.Web.LoadAsync(
            w => w.RoleDefinitions.QueryProperties(rd => rd.Id, rd => rd.Name, rd => rd.RoleTypeKind))
            .ConfigureAwait(false);

        for (var i = 0; i < plannedChanges.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var change = plannedChanges[i];
            progress?.Report(new MatrixScanProgress(change.ObjectTitle, i, plannedChanges.Count));

            try
            {
                await ApplyOneAsync(ctx, change, cancellationToken).ConfigureAwait(false);
                outcomes.Add(new PermissionChangeOutcome(change, true, null));
                await AuditAsync(connection, change, true, null).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Permission change failed: {Description}", change.Description);
                var error = $"[{ex.GetType().Name}] {ex.Message}";
                outcomes.Add(new PermissionChangeOutcome(change, false, error));
                await AuditAsync(connection, change, false, error).ConfigureAwait(false);
            }
        }

        progress?.Report(new MatrixScanProgress("Terminé", plannedChanges.Count, plannedChanges.Count));

        return new PermissionApplyResult
        {
            Outcomes = outcomes,
            Duration = stopwatch.Elapsed,
        };
    }

    private async Task ApplyOneAsync(
        PnP.Core.Services.PnPContext ctx,
        PermissionChange change,
        CancellationToken cancellationToken)
    {
        // Per-principal edits need the current assignments in hand; inheritance
        // changes do not, and asking for them would be a wasted round-trip.
        var needsAssignments = change.Kind
            is PermissionChangeKind.ChangeRole or PermissionChangeKind.RemoveAccess;

        var target = await ResolveTargetAsync(ctx, change, needsAssignments, cancellationToken)
            .ConfigureAwait(false);

        switch (change.Kind)
        {
            case PermissionChangeKind.BreakInheritance:
                // clearSubscopes: false — wiping child ACLs is a separate,
                // far more destructive decision than breaking this object's.
                await target.BreakRoleInheritanceAsync(change.CopyExistingOnBreak, false)
                    .ConfigureAwait(false);
                return;

            case PermissionChangeKind.RestoreInheritance:
                await target.ResetRoleInheritanceAsync().ConfigureAwait(false);
                return;
        }

        // Everything below is per-principal.
        if (change.PrincipalLogin is null)
        {
            throw new InvalidOperationException("Changement sans principal.");
        }

        var user = await ctx.Web.EnsureUserAsync(change.PrincipalLogin).ConfigureAwait(false);
        var principalId = user.Id;

        switch (change.Kind)
        {
            case PermissionChangeKind.GrantRole:
                await target.AddRoleDefinitionAsync(principalId, FindRole(ctx, change.RoleName))
                    .ConfigureAwait(false);
                return;

            case PermissionChangeKind.ChangeRole:
                // Replace, not add: leaving the old level in place would widen
                // access instead of changing it, which is the opposite of what
                // "passer en Lecture" means.
                RemoveAllRoles(target, principalId, out var toRemoveOnChange);
                foreach (var role in toRemoveOnChange)
                {
                    await target.RemoveRoleDefinitionAsync(principalId, role).ConfigureAwait(false);
                }
                await target.AddRoleDefinitionAsync(principalId, FindRole(ctx, change.RoleName))
                    .ConfigureAwait(false);
                return;

            case PermissionChangeKind.RemoveAccess:
                RemoveAllRoles(target, principalId, out var toRemove);
                foreach (var role in toRemove)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await target.RemoveRoleDefinitionAsync(principalId, role).ConfigureAwait(false);
                }
                return;
        }
    }

    /// <summary>
    /// The role definitions a principal currently holds on the object, read
    /// from the assignments loaded with the target. Reading back rather than
    /// trusting what the UI believed avoids missing an assignment added since
    /// the scan.
    /// </summary>
    private static void RemoveAllRoles(
        ISecurableObject target, int principalId, out List<IRoleDefinition> roles)
    {
        var assignment = target.RoleAssignments.AsEnumerable()
            .FirstOrDefault(ra => ra.PrincipalId == principalId);

        // No assignment is not an error: the access may already be gone, and
        // failing here would turn a no-op into a red line in the report.
        roles = assignment is null
            ? []
            : assignment.RoleDefinitions.AsEnumerable().ToList();
    }

    private static IRoleDefinition FindRole(PnP.Core.Services.PnPContext ctx, string? name)
    {
        var role = ctx.Web.RoleDefinitions.AsEnumerable()
            .FirstOrDefault(rd => string.Equals(rd.Name, name, StringComparison.OrdinalIgnoreCase));

        return role ?? throw new InvalidOperationException(
            $"Niveau d'autorisation « {name} » introuvable sur ce site.");
    }

    private static async Task<ISecurableObject> ResolveTargetAsync(
        PnP.Core.Services.PnPContext ctx,
        PermissionChange change,
        bool withAssignments,
        CancellationToken cancellationToken)
    {
        switch (change.Scope)
        {
            case PermissionScopeKind.Site:
                if (withAssignments)
                {
                    await ctx.Web.LoadAsync(w => w.RoleAssignments.QueryProperties(
                        ra => ra.PrincipalId,
                        ra => ra.RoleDefinitions.QueryProperties(rd => rd.Id, rd => rd.Name)))
                        .ConfigureAwait(false);
                }
                return ctx.Web;

            case PermissionScopeKind.List:
                return withAssignments
                    ? await ctx.Web.Lists.GetByIdAsync(
                        change.ListId!.Value,
                        l => l.RoleAssignments.QueryProperties(
                            ra => ra.PrincipalId,
                            ra => ra.RoleDefinitions.QueryProperties(rd => rd.Id, rd => rd.Name)))
                        .ConfigureAwait(false)
                    : await ctx.Web.Lists.GetByIdAsync(change.ListId!.Value).ConfigureAwait(false);

            default:
                var list = await ctx.Web.Lists.GetByIdAsync(change.ListId!.Value).ConfigureAwait(false);
                return withAssignments
                    ? await list.Items.GetByIdAsync(
                        change.ItemId!.Value,
                        i => i.RoleAssignments.QueryProperties(
                            ra => ra.PrincipalId,
                            ra => ra.RoleDefinitions.QueryProperties(rd => rd.Id, rd => rd.Name)))
                        .ConfigureAwait(false)
                    : await list.Items.GetByIdAsync(change.ItemId!.Value).ConfigureAwait(false);
        }
    }

    private async Task AuditAsync(
        TenantConnection connection, PermissionChange change, bool succeeded, string? error)
    {
        try
        {
            await _audit.RecordAsync(new AuditEvent
            {
                Timestamp = DateTimeOffset.UtcNow,
                Type = AuditEventType.PermissionChanged,
                Outcome = succeeded ? AuditOutcome.Success : AuditOutcome.Failure,
                Message = change.Description,
                Exception = error,
                SourcePath = change.ObjectTitle,
                TargetPath = change.PrincipalDisplayName,
                Actor = connection.TenantDomain,
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Never let the trail break the edit — but say so loudly, because
            // an unaudited ACL change is exactly what we set out to avoid.
            _logger.LogWarning(ex, "Could not audit permission change: {Description}", change.Description);
        }
    }
}
