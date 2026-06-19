using LINKK.Broker.Auth;
using LINKK.Broker.Data;
using NSubstitute;

namespace LINKK.Broker.Tests;

public sealed class ApiKeyAuthenticatorTests
{
    [Fact]
    public void Hash_is_stable_lowercase_hex_64_chars()
    {
        var h1 = ApiKeyHasher.Hash("secret");
        var h2 = ApiKeyHasher.Hash("secret");
        h1.Should().Be(h2);
        h1.Should().MatchRegex("^[0-9a-f]{64}$");
    }

    [Fact]
    public async Task Valid_key_returns_licensee()
    {
        var store = Substitute.For<IBrokerStore>();
        var lic = new Licensee(Guid.NewGuid(), "Acme", "active", 0);
        store.FindLicenseeByApiKeyHashAsync(ApiKeyHasher.Hash("k"), Arg.Any<CancellationToken>())
            .Returns(lic);

        var auth = new ApiKeyAuthenticator(store);
        (await auth.AuthenticateAsync("k", default)).Should().Be(lic);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Missing_key_returns_null_without_hitting_store(string? key)
    {
        var store = Substitute.For<IBrokerStore>();
        var auth = new ApiKeyAuthenticator(store);

        (await auth.AuthenticateAsync(key, default)).Should().BeNull();
        await store.DidNotReceiveWithAnyArgs().FindLicenseeByApiKeyHashAsync(default!, default);
    }

    [Fact]
    public async Task Unknown_key_returns_null()
    {
        var store = Substitute.For<IBrokerStore>();
        store.FindLicenseeByApiKeyHashAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((Licensee?)null);

        (await new ApiKeyAuthenticator(store).AuthenticateAsync("x", default)).Should().BeNull();
    }
}
