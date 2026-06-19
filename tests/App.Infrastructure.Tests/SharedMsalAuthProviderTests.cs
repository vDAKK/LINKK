using LINKK.Domain;
using LINKK.Infrastructure.SharePoint;
using NSubstitute;

namespace LINKK.Infrastructure.Tests;

public sealed class SharedMsalAuthProviderTests
{
    [Fact]
    public async Task Passes_constructed_tenant_to_token_provider()
    {
        var tokens = Substitute.For<ISharePointTokenProvider>();
        var tenant = Guid.NewGuid();
        tokens.GetSharePointTokenAsync("https://c.sharepoint.com", tenant, Arg.Any<CancellationToken>())
            .Returns("tok");

        var sut = new SharedMsalAuthProvider(tokens, tenant);
        var token = await sut.GetAccessTokenAsync(new Uri("https://c.sharepoint.com/sites/x"));

        token.Should().Be("tok");
        await tokens.Received().GetSharePointTokenAsync(
            "https://c.sharepoint.com", tenant, Arg.Any<CancellationToken>());
    }
}
