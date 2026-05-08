using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace LINKK.Infrastructure.Persistence;

public sealed class JsonConnectionStore : IConnectionStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    private readonly ILogger<JsonConnectionStore> _logger;
    private readonly string _path;

    public JsonConnectionStore(ILogger<JsonConnectionStore> logger, string? path = null)
    {
        _logger = logger;
        _path = path ?? GetDefaultPath();
    }

    public async Task<StoredConnections?> LoadAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_path))
        {
            return null;
        }
        try
        {
            await using var fs = File.OpenRead(_path);
            return await JsonSerializer.DeserializeAsync<StoredConnections>(fs, Json, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not load stored connections from {Path}", _path);
            return null;
        }
    }

    public async Task SaveAsync(StoredConnections connections, CancellationToken cancellationToken)
    {
        try
        {
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            await using var fs = File.Create(_path);
            await JsonSerializer.SerializeAsync(fs, connections, Json, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not save connections to {Path}", _path);
        }
    }

    private static string GetDefaultPath()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "LINKK", "connections.json");
    }
}
