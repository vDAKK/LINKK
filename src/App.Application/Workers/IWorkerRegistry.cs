using LINKK.Domain;

namespace LINKK.Application.Workers;

public interface IWorkerRegistry
{
    IWorker GetWorker(ArtifactKind kind);

    bool TryGetWorker(ArtifactKind kind, out IWorker? worker);
}
