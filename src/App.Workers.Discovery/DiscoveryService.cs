using Microsoft.Extensions.Logging;
using LINKK.Domain;

namespace LINKK.Workers.Discovery;

public sealed class DiscoveryService : IDiscoveryService
{
    private readonly ILogger<DiscoveryService> _logger;

    public DiscoveryService(ILogger<DiscoveryService> logger)
    {
        _logger = logger;
    }

    public async IAsyncEnumerable<Artifact> EnumerateAsync(
        Job job,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        _logger.LogInformation("Stub: would enumerate source {SiteUrl} for job {JobId}", job.Source.SiteUrl, job.Id);
        await Task.CompletedTask.ConfigureAwait(false);
        yield break;
    }
}
