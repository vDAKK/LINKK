using System.Text;

namespace LINKK.Infrastructure.Broker;

/// <summary>
/// Non-Windows / dev fallback. Base64 at-rest only — NOT encryption. On
/// Windows, <see cref="DpapiSecretStore"/> is used instead (real per-user
/// encryption). Documented so callers don't mistake base64 for protection.
/// </summary>
public class FileSecretStore : ISecretStore
{
    private readonly string _dir;
    public FileSecretStore(string directory) => _dir = directory;

    private string PathFor(string name) => Path.Combine(_dir, $"{name}.secret");

    public virtual async Task SaveAsync(string name, string secret, CancellationToken ct)
    {
        Directory.CreateDirectory(_dir);
        var bytes = Encoding.UTF8.GetBytes(secret);
        await File.WriteAllTextAsync(PathFor(name), Convert.ToBase64String(bytes), ct).ConfigureAwait(false);
    }

    public virtual async Task<string?> LoadAsync(string name, CancellationToken ct)
    {
        var path = PathFor(name);
        if (!File.Exists(path)) return null;
        var b64 = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
        return Encoding.UTF8.GetString(Convert.FromBase64String(b64));
    }

    public Task DeleteAsync(string name, CancellationToken ct)
    {
        var path = PathFor(name);
        if (File.Exists(path)) File.Delete(path);
        return Task.CompletedTask;
    }
}
