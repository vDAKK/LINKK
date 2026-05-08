using LINKK.Domain;

namespace LINKK.Workers.MigrationApi.ListCopy;

public interface IListCopyService
{
    Task<ListCopyResult> CopyListAsync(
        TenantConnection source,
        Guid sourceListId,
        TenantConnection target,
        ListCopyOptions options,
        IProgress<ListCopyProgress>? progress,
        CancellationToken cancellationToken);
}
