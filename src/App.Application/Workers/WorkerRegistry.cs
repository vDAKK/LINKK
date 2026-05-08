using LINKK.Domain;

namespace LINKK.Application.Workers;

public sealed class WorkerRegistry : IWorkerRegistry
{
    private readonly Dictionary<ArtifactKind, IWorker> _workersByKind = [];

    public WorkerRegistry(IEnumerable<IWorker> workers)
    {
        foreach (var worker in workers)
        {
            foreach (var kind in worker.SupportedKinds)
            {
                if (_workersByKind.ContainsKey(kind))
                {
                    throw new InvalidOperationException(
                        $"Two workers registered for the same artifact kind '{kind}': "
                        + $"{_workersByKind[kind].GetType().Name} and {worker.GetType().Name}.");
                }
                _workersByKind[kind] = worker;
            }
        }
    }

    public IWorker GetWorker(ArtifactKind kind) =>
        _workersByKind.TryGetValue(kind, out var worker)
            ? worker
            : throw new InvalidOperationException($"No worker registered for artifact kind '{kind}'.");

    public bool TryGetWorker(ArtifactKind kind, out IWorker? worker) =>
        _workersByKind.TryGetValue(kind, out worker);
}
