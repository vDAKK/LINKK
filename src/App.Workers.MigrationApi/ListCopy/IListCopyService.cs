using LINKK.Domain;

namespace LINKK.Workers.MigrationApi.ListCopy;

public interface IListCopyService
{
    Task<ListCopyResult> CopyListAsync(
        Job job,
        Guid sourceListId,
        ListCopyOptions options,
        IProgress<ListCopyProgress>? progress,
        CancellationToken cancellationToken);
}
