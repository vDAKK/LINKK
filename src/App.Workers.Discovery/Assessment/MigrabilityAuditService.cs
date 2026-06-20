using System.Diagnostics;
using LINKK.Domain;
using Microsoft.Extensions.Logging;

namespace LINKK.Workers.Discovery.Assessment;

public sealed class MigrabilityAuditService : IMigrabilityAuditService
{
    private readonly IDiscoveryService _discovery;
    private readonly IAssessmentService _assessment;
    private readonly ILogger<MigrabilityAuditService> _logger;

    public MigrabilityAuditService(
        IDiscoveryService discovery,
        IAssessmentService assessment,
        ILogger<MigrabilityAuditService> logger)
    {
        _discovery = discovery;
        _assessment = assessment;
        _logger = logger;
    }

    public async Task<MigrabilityReport> AuditSiteAsync(
        TenantConnection source,
        IProgress<AssessmentProgress>? progress,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();

        var discovered = await _discovery.EnumerateListsAsync(source, cancellationToken).ConfigureAwait(false);
        var listIds = discovered
            .Where(d => d.Kind is DiscoveredItemKind.List or DiscoveredItemKind.Library && d.ListId is not null)
            .Select(d => d.ListId!.Value)
            .ToList();

        var listsTotal = listIds.Count;

        var report = await _assessment
            .ScanAsync(source, listIds, progress, cancellationToken)
            .ConfigureAwait(false);

        var clean = MigrabilityScoring.CleanLists(report.Findings, listsTotal);
        var score = MigrabilityScoring.Score(listsTotal, clean);

        _logger.LogInformation(
            "Migrability audit: lists={Lists} clean={Clean} score={Score} items={Items} bytes={Bytes} sampled={Sampled}",
            listsTotal, clean, score, report.ItemsScanned, report.TotalBytes, report.SizeSampled);

        return new MigrabilityReport
        {
            Score = score,
            ListsTotal = listsTotal,
            ListsClean = clean,
            ItemsScanned = report.ItemsScanned,
            TotalBytes = report.TotalBytes,
            SizeSampled = report.SizeSampled,
            Findings = report.Findings,
            Duration = stopwatch.Elapsed,
        };
    }
}
