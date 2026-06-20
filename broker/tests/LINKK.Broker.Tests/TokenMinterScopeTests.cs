using LINKK.Broker.Tokens;
using NSubstitute;

namespace LINKK.Broker.Tests;

public sealed class TokenMinterScopeTests
{
    private static (TokenMinter minter, ITokenAcquirer acq) Make()
    {
        var acq = Substitute.For<ITokenAcquirer>();
        acq.AcquireAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
           .Returns(new MintedToken("tok", DateTimeOffset.UnixEpoch));
        return (new TokenMinter(acq), acq);
    }

    [Fact]
    public async Task Mints_graph_default_scope_for_graph_resource()
    {
        var (m, acq) = Make();
        await m.MintAsync(Guid.NewGuid(), "https://graph.microsoft.com", default);
        await acq.Received().AcquireAsync(Arg.Any<Guid>(), "https://graph.microsoft.com/.default", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Mints_sp_host_default_scope()
    {
        var (m, acq) = Make();
        await m.MintAsync(Guid.NewGuid(), "https://contoso.sharepoint.com", default);
        await acq.Received().AcquireAsync(Arg.Any<Guid>(), "https://contoso.sharepoint.com/.default", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Rejects_arbitrary_resource()
    {
        var (m, _) = Make();
        await Assert.ThrowsAsync<ArgumentException>(() => m.MintAsync(Guid.NewGuid(), "https://evil.example.com/path", default));
    }
}
