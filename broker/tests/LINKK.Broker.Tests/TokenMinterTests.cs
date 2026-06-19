using LINKK.Broker.Tokens;
using NSubstitute;

namespace LINKK.Broker.Tests;

public sealed class TokenMinterTests
{
    [Fact]
    public async Task Mint_builds_default_scope_from_host_and_passes_tenant()
    {
        var acq = Substitute.For<ITokenAcquirer>();
        var tenant = Guid.NewGuid();
        var expected = new MintedToken("tok", DateTimeOffset.UnixEpoch.AddHours(1));
        acq.AcquireAsync(tenant, "https://contoso.sharepoint.com/.default", Arg.Any<CancellationToken>())
            .Returns(expected);

        var minter = new TokenMinter(acq);
        var result = await minter.MintAsync(tenant, "https://contoso.sharepoint.com", default);

        result.Should().Be(expected);
    }

    [Fact]
    public async Task Mint_trims_trailing_slash_on_host()
    {
        var acq = Substitute.For<ITokenAcquirer>();
        var tenant = Guid.NewGuid();
        acq.AcquireAsync(tenant, "https://c.sharepoint.com/.default", Arg.Any<CancellationToken>())
            .Returns(new MintedToken("t", DateTimeOffset.UnixEpoch));

        await new TokenMinter(acq).MintAsync(tenant, "https://c.sharepoint.com/", default);

        await acq.Received().AcquireAsync(tenant, "https://c.sharepoint.com/.default", Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-a-url")]
    [InlineData("ftp://x")]
    [InlineData("https://x.sharepoint.com/sites/foo")]
    public async Task Mint_rejects_invalid_host(string host)
    {
        var minter = new TokenMinter(Substitute.For<ITokenAcquirer>());
        var act = () => minter.MintAsync(Guid.NewGuid(), host, default);
        await act.Should().ThrowAsync<ArgumentException>();
    }
}
