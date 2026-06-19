using LINKK.Infrastructure.Broker;

namespace LINKK.Infrastructure.Tests;

public sealed class FileSecretStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "linkk-secrets-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public async Task Save_then_Load_roundtrips()
    {
        var store = new FileSecretStore(_dir);
        await store.SaveAsync("apiKey", "s3cr3t", default);
        (await store.LoadAsync("apiKey", default)).Should().Be("s3cr3t");
    }

    [Fact]
    public async Task Load_missing_returns_null()
        => (await new FileSecretStore(_dir).LoadAsync("nope", default)).Should().BeNull();

    [Fact]
    public async Task Delete_removes_secret()
    {
        var store = new FileSecretStore(_dir);
        await store.SaveAsync("k", "v", default);
        await store.DeleteAsync("k", default);
        (await store.LoadAsync("k", default)).Should().BeNull();
    }

    [Fact]
    public async Task Secret_not_stored_in_plaintext()
    {
        var store = new FileSecretStore(_dir);
        await store.SaveAsync("k", "PLAINTEXT_VALUE", default);
        var raw = await File.ReadAllTextAsync(Path.Combine(_dir, "k.secret"));
        raw.Should().NotContain("PLAINTEXT_VALUE");
    }
}
