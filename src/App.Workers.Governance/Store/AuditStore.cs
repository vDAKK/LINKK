using Dapper;
using LINKK.Infrastructure.Governance;
using LINKK.Workers.Governance.Crawl;
using Microsoft.Extensions.Logging;

namespace LINKK.Workers.Governance.Store;

public sealed class AuditStore : IAuditStore
{
    private readonly IAuditSqliteConnectionFactory _connectionFactory;
    private readonly ILogger<AuditStore> _logger;

    public AuditStore(IAuditSqliteConnectionFactory connectionFactory, ILogger<AuditStore> logger)
    {
        _connectionFactory = connectionFactory;
        _logger = logger;
    }

    public async Task<Guid> CreateScanAsync(Guid tenantId, string scope, CancellationToken ct)
    {
        var id = Guid.NewGuid();
        await using var conn = await _connectionFactory.OpenAsync(ct).ConfigureAwait(false);
        await conn.ExecuteAsync(
            """
            INSERT INTO AuditScans (Id, TenantId, Scope, StartedAt, Status, SiteCount, GroupCount)
            VALUES (@Id, @TenantId, @Scope, @StartedAt, @Status, 0, 0);
            """,
            new
            {
                Id = id.ToString("D"),
                TenantId = tenantId.ToString("D"),
                Scope = scope,
                StartedAt = DateTimeOffset.UtcNow.ToString("O"),
                Status = "Running",
            }).ConfigureAwait(false);

        _logger.LogDebug("Created audit scan {ScanId} for tenant {TenantId}", id, tenantId);
        return id;
    }

    public async Task SaveSitesAsync(Guid scanId, IReadOnlyList<AuditSite> sites, CancellationToken ct)
    {
        if (sites.Count == 0) return;

        await using var conn = await _connectionFactory.OpenAsync(ct).ConfigureAwait(false);
        foreach (var s in sites)
        {
            await conn.ExecuteAsync(
                """
                INSERT INTO AuditSites (ScanId, SiteId, Url, Title, Template, CreatedAt, StorageUsedBytes, GroupId, IsTeamsConnected)
                VALUES (@ScanId, @SiteId, @Url, @Title, @Template, @CreatedAt, @StorageUsedBytes, @GroupId, @IsTeamsConnected);
                """,
                new
                {
                    ScanId = scanId.ToString("D"),
                    s.SiteId,
                    s.Url,
                    s.Title,
                    s.Template,
                    CreatedAt = s.CreatedAt?.ToString("O"),
                    s.StorageUsedBytes,
                    s.GroupId,
                    IsTeamsConnected = s.IsTeamsConnected ? 1 : 0,
                }).ConfigureAwait(false);
        }
    }

    public async Task SaveGroupsAsync(Guid scanId, IReadOnlyList<AuditGroup> groups, CancellationToken ct)
    {
        if (groups.Count == 0) return;

        await using var conn = await _connectionFactory.OpenAsync(ct).ConfigureAwait(false);
        foreach (var g in groups)
        {
            await conn.ExecuteAsync(
                """
                INSERT INTO AuditGroups (ScanId, GroupId, DisplayName, GroupType, Visibility, MemberCount, OwnerCount, CreatedAt)
                VALUES (@ScanId, @GroupId, @DisplayName, @GroupType, @Visibility, @MemberCount, @OwnerCount, @CreatedAt);
                """,
                new
                {
                    ScanId = scanId.ToString("D"),
                    g.GroupId,
                    g.DisplayName,
                    g.GroupType,
                    g.Visibility,
                    g.MemberCount,
                    g.OwnerCount,
                    CreatedAt = g.CreatedAt?.ToString("O"),
                }).ConfigureAwait(false);
        }
    }

    public async Task CompleteScanAsync(Guid scanId, string status, int siteCount, int groupCount, string? error, CancellationToken ct)
    {
        await using var conn = await _connectionFactory.OpenAsync(ct).ConfigureAwait(false);
        await conn.ExecuteAsync(
            """
            UPDATE AuditScans
            SET Status = @Status, SiteCount = @SiteCount, GroupCount = @GroupCount,
                CompletedAt = @CompletedAt, Error = @Error
            WHERE Id = @Id;
            """,
            new
            {
                Id = scanId.ToString("D"),
                Status = status,
                SiteCount = siteCount,
                GroupCount = groupCount,
                CompletedAt = DateTimeOffset.UtcNow.ToString("O"),
                Error = error,
            }).ConfigureAwait(false);
    }

    public async Task<AuditScanRecord?> GetLatestScanAsync(Guid tenantId, CancellationToken ct)
    {
        await using var conn = await _connectionFactory.OpenAsync(ct).ConfigureAwait(false);
        var row = await conn.QuerySingleOrDefaultAsync<ScanRow>(
            """
            SELECT * FROM AuditScans
            WHERE TenantId = @TenantId
            ORDER BY StartedAt DESC
            LIMIT 1;
            """,
            new { TenantId = tenantId.ToString("D") }).ConfigureAwait(false);
        return row?.ToRecord();
    }

    public async Task<IReadOnlyList<AuditSite>> GetSitesAsync(Guid scanId, CancellationToken ct)
    {
        await using var conn = await _connectionFactory.OpenAsync(ct).ConfigureAwait(false);
        var rows = await conn.QueryAsync<SiteRow>(
            "SELECT * FROM AuditSites WHERE ScanId = @ScanId",
            new { ScanId = scanId.ToString("D") }).ConfigureAwait(false);
        return rows.Select(r => r.ToDomain()).ToList();
    }

    public async Task<IReadOnlyList<AuditGroup>> GetGroupsAsync(Guid scanId, CancellationToken ct)
    {
        await using var conn = await _connectionFactory.OpenAsync(ct).ConfigureAwait(false);
        var rows = await conn.QueryAsync<GroupRow>(
            "SELECT * FROM AuditGroups WHERE ScanId = @ScanId",
            new { ScanId = scanId.ToString("D") }).ConfigureAwait(false);
        return rows.Select(r => r.ToDomain()).ToList();
    }

    // ── private row types ────────────────────────────────────────────────────

    private sealed class ScanRow
    {
        public string Id { get; init; } = "";
        public string TenantId { get; init; } = "";
        public string Scope { get; init; } = "";
        public string StartedAt { get; init; } = "";
        public string? CompletedAt { get; init; }
        public string Status { get; init; } = "";
        public int SiteCount { get; init; }
        public int GroupCount { get; init; }
        public string? Error { get; init; }

        public AuditScanRecord ToRecord() => new(
            Guid.Parse(Id),
            Guid.Parse(TenantId),
            Scope,
            DateTimeOffset.Parse(StartedAt, System.Globalization.CultureInfo.InvariantCulture),
            CompletedAt is null ? null : DateTimeOffset.Parse(CompletedAt, System.Globalization.CultureInfo.InvariantCulture),
            Status,
            SiteCount,
            GroupCount,
            Error);
    }

    private sealed class SiteRow
    {
        public string ScanId { get; init; } = "";
        public string SiteId { get; init; } = "";
        public string Url { get; init; } = "";
        public string Title { get; init; } = "";
        public string? Template { get; init; }
        public string? CreatedAt { get; init; }
        public long? StorageUsedBytes { get; init; }
        public string? GroupId { get; init; }
        public int IsTeamsConnected { get; init; }

        public AuditSite ToDomain() => new()
        {
            SiteId = SiteId,
            Url = Url,
            Title = Title,
            Template = Template,
            CreatedAt = CreatedAt is null ? null : DateTimeOffset.Parse(CreatedAt, System.Globalization.CultureInfo.InvariantCulture),
            StorageUsedBytes = StorageUsedBytes,
            GroupId = GroupId,
            IsTeamsConnected = IsTeamsConnected != 0,
        };
    }

    private sealed class GroupRow
    {
        public string ScanId { get; init; } = "";
        public string GroupId { get; init; } = "";
        public string DisplayName { get; init; } = "";
        public string GroupType { get; init; } = "";
        public string? Visibility { get; init; }
        public int? MemberCount { get; init; }
        public int? OwnerCount { get; init; }
        public string? CreatedAt { get; init; }

        public AuditGroup ToDomain() => new()
        {
            GroupId = GroupId,
            DisplayName = DisplayName,
            GroupType = GroupType,
            Visibility = Visibility,
            MemberCount = MemberCount,
            OwnerCount = OwnerCount,
            CreatedAt = CreatedAt is null ? null : DateTimeOffset.Parse(CreatedAt, System.Globalization.CultureInfo.InvariantCulture),
        };
    }
}
