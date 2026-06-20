using LINKK.Domain;
using LINKK.Infrastructure.SharePoint;
using Microsoft.Extensions.Logging;
using PnP.Core.Model.SharePoint;
using PnP.Core.QueryModel;

namespace LINKK.Workers.Permissions;

public sealed class RoleDefinitionGateway : IRoleDefinitionGateway
{
    private readonly IPnPContextProvider _contexts;
    private readonly ILogger<RoleDefinitionGateway> _logger;

    public RoleDefinitionGateway(IPnPContextProvider contexts, ILogger<RoleDefinitionGateway> logger)
    {
        _contexts = contexts;
        _logger = logger;
    }

    public async Task<IReadOnlyList<RoleDef>> GetAsync(TenantConnection conn, CancellationToken ct)
    {
        var ctx = await _contexts.GetOrCreateAsync(conn, ct).ConfigureAwait(false);
        await ctx.Web.LoadAsync(w => w.RoleDefinitions.QueryProperties(
            rd => rd.Name, rd => rd.Description, rd => rd.RoleTypeKind, rd => rd.BasePermissions, rd => rd.Hidden)).ConfigureAwait(false);

        return ctx.Web.RoleDefinitions.AsEnumerable()
            .Select(rd => new RoleDef(
                rd.Name,
                rd.Description,
                rd.RoleTypeKind,
                (long)rd.BasePermissions.Low,
                (long)rd.BasePermissions.High,
                rd.Hidden))
            .ToList();
    }

    public async Task CreateAsync(TenantConnection target, RoleDef def, CancellationToken ct)
    {
        var ctx = await _contexts.GetOrCreateAsync(target, ct).ConfigureAwait(false);
        // PnP.Core 1.15.0 AddAsync takes PermissionKind[] — reconstruct from stored Low/High bit masks.
        // PermissionKind values are 1-based: value N maps to bit (N-1) in the Low uint (values 1-32)
        // or bit (N-33) in the High uint (values 33-64). FullMask(65) and EmptyMask(0) are excluded.
        var kinds = Enum.GetValues<PermissionKind>()
            .Where(k => k != PermissionKind.EmptyMask && k != PermissionKind.FullMask)
            .Where(k => IsKindSet(k, (uint)def.BasePermissionsLow, (uint)def.BasePermissionsHigh))
            .ToArray();

        await ctx.Web.RoleDefinitions.AddAsync(
            def.Name,
            def.Kind,
            kinds,
            def.Description ?? def.Name,
            def.Hidden,
            0).ConfigureAwait(false);
    }

    private static bool IsKindSet(PermissionKind kind, uint low, uint high)
    {
        var value = (int)kind;
        if (value is >= 1 and <= 32) return (low & (1u << (value - 1))) != 0;
        if (value is >= 33 and <= 64) return (high & (1u << (value - 33))) != 0;
        return false;
    }
}
