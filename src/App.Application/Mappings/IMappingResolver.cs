using LINKK.Domain;

namespace LINKK.Application.Mappings;

public interface IMappingResolver
{
    Task<Mapping?> ResolveAsync(Guid jobId, MappingType type, string sourceKey, CancellationToken cancellationToken);

    Task<IReadOnlyList<Mapping>> GetUnresolvedAsync(Guid jobId, CancellationToken cancellationToken);
}
