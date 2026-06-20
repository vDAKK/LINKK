using LINKK.Domain;
using Microsoft.Extensions.Logging;
using PnP.Core.Model.SharePoint;

namespace LINKK.Workers.Permissions;

public sealed class RoleDefinitionMigrator : IRoleDefinitionMigrator
{
    private readonly IRoleDefinitionGateway _gw;
    private readonly ILogger<RoleDefinitionMigrator> _logger;

    public RoleDefinitionMigrator(IRoleDefinitionGateway gw, ILogger<RoleDefinitionMigrator> logger)
    {
        _gw = gw;
        _logger = logger;
    }

    private static bool IsCustom(RoleDef d) =>
        d.Kind == RoleType.None
        && !d.Hidden
        && !string.Equals(d.Name, "Limited Access", StringComparison.OrdinalIgnoreCase);

    public async Task<RoleDefinitionMap> EnsureAsync(TenantConnection source, TenantConnection target, CancellationToken ct)
    {
        var src = await _gw.GetAsync(source, ct).ConfigureAwait(false);
        var tgt = await _gw.GetAsync(target, ct).ConfigureAwait(false);
        var tgtNames = new HashSet<string>(tgt.Select(d => d.Name), StringComparer.OrdinalIgnoreCase);

        var created = 0;
        foreach (var d in src.Where(IsCustom))
        {
            if (tgtNames.Contains(d.Name)) continue;
            try
            {
                await _gw.CreateAsync(target, d, ct).ConfigureAwait(false);
                created++;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to create custom role definition {Name} on target", d.Name);
            }
        }

        var customByName = src.Where(IsCustom)
            .GroupBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Key, StringComparer.OrdinalIgnoreCase);

        var oobByType = tgt.Where(d => d.Kind != RoleType.None)
            .GroupBy(d => d.Kind)
            .ToDictionary(g => g.Key, g => g.First().Name);

        return new RoleDefinitionMap(customByName, oobByType, created);
    }
}
