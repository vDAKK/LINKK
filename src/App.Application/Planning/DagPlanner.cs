using LINKK.Domain;

namespace LINKK.Application.Planning;

public sealed class DagPlanner : IDagPlanner
{
    public IReadOnlyList<IReadOnlyList<Artifact>> ComputeExecutionLevels(IReadOnlyList<Artifact> artifacts)
    {
        var byId = artifacts.ToDictionary(a => a.Id);
        var inDegree = artifacts.ToDictionary(a => a.Id, a => a.DependsOn.Count(byId.ContainsKey));
        var dependents = artifacts.ToDictionary(a => a.Id, _ => new List<Guid>());
        foreach (var artifact in artifacts)
        {
            foreach (var depId in artifact.DependsOn)
            {
                if (dependents.TryGetValue(depId, out var list))
                {
                    list.Add(artifact.Id);
                }
            }
        }

        var levels = new List<IReadOnlyList<Artifact>>();
        var ready = inDegree.Where(kv => kv.Value == 0).Select(kv => kv.Key).ToList();
        var processedCount = 0;

        while (ready.Count > 0)
        {
            var currentLevel = ready.Select(id => byId[id]).ToList();
            levels.Add(currentLevel);
            processedCount += currentLevel.Count;

            var nextReady = new List<Guid>();
            foreach (var id in ready)
            {
                foreach (var dependentId in dependents[id])
                {
                    if (--inDegree[dependentId] == 0)
                    {
                        nextReady.Add(dependentId);
                    }
                }
            }
            ready = nextReady;
        }

        if (processedCount != artifacts.Count)
        {
            throw new InvalidOperationException(
                $"Cycle detected in artifact dependency graph: {artifacts.Count - processedCount} artifacts could not be ordered.");
        }

        return levels;
    }
}
