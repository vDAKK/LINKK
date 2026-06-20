using LINKK.Workers.Discovery.Assessment;

namespace LINKK.Workers.Discovery.Tests;

public sealed class AssessmentChecksTests
{
    [Fact]
    public void GeolocationField_flags_geolocation_as_warning()
    {
        var f = AssessmentChecks.GeolocationField("Sites", "Position", "Position", "Geolocation");
        f.Should().NotBeNull();
        f!.Severity.Should().Be(AssessmentSeverity.Warning);
        f.Category.Should().Be(AssessmentCategory.Compatibility);
        f.ListTitle.Should().Be("Sites");
    }

    [Fact]
    public void GeolocationField_ignores_other_types()
    {
        AssessmentChecks.GeolocationField("L", "T", "T", "Text").Should().BeNull();
    }

    [Fact]
    public void UniquePermissions_flags_when_count_positive()
    {
        var f = AssessmentChecks.UniquePermissions("Docs", uniqueItemCount: 240, itemCount: 1000, scanCap: 5000);
        f.Should().NotBeNull();
        f!.Severity.Should().Be(AssessmentSeverity.Warning);
        f.Category.Should().Be(AssessmentCategory.Permissions);
        f.Detail.Should().Contain("240");
    }

    [Fact]
    public void UniquePermissions_null_when_none()
    {
        AssessmentChecks.UniquePermissions("Docs", 0, 1000, 5000).Should().BeNull();
    }

    [Fact]
    public void UniquePermissions_notes_sampling_when_list_exceeds_cap()
    {
        var f = AssessmentChecks.UniquePermissions("Big", uniqueItemCount: 5, itemCount: 12000, scanCap: 5000);
        f!.Detail.Should().Contain("échantillon");
    }

    [Fact]
    public void CustomForm_flags_when_customized()
    {
        var f = AssessmentChecks.CustomForm("Requests", formCustomized: true);
        f.Should().NotBeNull();
        f!.Severity.Should().Be(AssessmentSeverity.Info);
        f.Category.Should().Be(AssessmentCategory.Compatibility);
    }

    [Fact]
    public void CustomForm_null_when_not_customized()
    {
        AssessmentChecks.CustomForm("Requests", formCustomized: false).Should().BeNull();
    }
}
