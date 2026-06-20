using LINKK.Application.Audit;
using LINKK.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LINKK.Infrastructure.Tests;

public sealed class AuditRegistrationTests
{
    [Fact]
    public void AddLinkkInfrastructure_registers_IAuditTrail()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLinkkInfrastructure();
        using var sp = services.BuildServiceProvider();

        sp.GetService<IAuditTrail>().Should().NotBeNull();
    }
}
