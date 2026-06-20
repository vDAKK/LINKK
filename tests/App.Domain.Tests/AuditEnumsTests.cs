using LINKK.Domain;

namespace LINKK.Domain.Tests;

public sealed class AuditEnumsTests
{
    [Fact]
    public void JobOptions_default_audit_level_is_Summary()
    {
        var opts = new JobOptions();
        opts.AuditLevel.Should().Be(AuditLevel.Summary);
    }

    [Fact]
    public void AuditLevel_has_three_levels()
    {
        Enum.GetValues<AuditLevel>().Should()
            .BeEquivalentTo([AuditLevel.ErrorsOnly, AuditLevel.Summary, AuditLevel.Full]);
    }
}
