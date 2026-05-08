using LINKK.Domain;

namespace LINKK.Application.Planning;

public interface IDagPlanner
{
    IReadOnlyList<IReadOnlyList<Artifact>> ComputeExecutionLevels(IReadOnlyList<Artifact> artifacts);
}
