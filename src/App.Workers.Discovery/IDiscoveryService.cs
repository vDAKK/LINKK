using LINKK.Domain;

namespace LINKK.Workers.Discovery;

/// <summary>
/// Phase 0 stub. Phase 1 implements Graph + SharePoint REST enumeration of:
/// site collections, sites/subsites, lists, libraries, content types, site columns,
/// users, groups. Output is a tree of Artifacts ready for the planner.
/// </summary>
public interface IDiscoveryService
{
    IAsyncEnumerable<Artifact> EnumerateAsync(Job job, CancellationToken cancellationToken);
}
