using LINKK.Workers.Discovery.Assessment;

namespace LINKK.Workers.Discovery.Tests;

public sealed class MigrabilityScoringTests
{
    private static AssessmentFinding F(string list, AssessmentSeverity sev) => new()
    {
        Severity = sev,
        Category = AssessmentCategory.Schema,
        ListTitle = list,
        Title = "t",
        Detail = "d",
    };

    [Fact]
    public void CleanLists_counts_lists_without_error_or_warning()
    {
        var findings = new List<AssessmentFinding>
        {
            F("A", AssessmentSeverity.Error),
            F("B", AssessmentSeverity.Warning),
            F("C", AssessmentSeverity.Info),   // Info does not dirty
        };
        // 5 lists total; A and B are dirty; C + two unflagged lists are clean = 3
        MigrabilityScoring.CleanLists(findings, listsTotal: 5).Should().Be(3);
    }

    [Fact]
    public void CleanLists_dedupes_multiple_findings_on_same_list()
    {
        var findings = new List<AssessmentFinding>
        {
            F("A", AssessmentSeverity.Error),
            F("A", AssessmentSeverity.Warning),
        };
        MigrabilityScoring.CleanLists(findings, listsTotal: 2).Should().Be(1);
    }

    [Fact]
    public void CleanLists_never_negative()
    {
        var findings = new List<AssessmentFinding> { F("A", AssessmentSeverity.Error), F("B", AssessmentSeverity.Error) };
        MigrabilityScoring.CleanLists(findings, listsTotal: 1).Should().Be(0);
    }

    [Theory]
    [InlineData(0, 0, 100)]   // no lists → perfect
    [InlineData(4, 4, 100)]   // all clean
    [InlineData(4, 2, 50)]    // half
    [InlineData(3, 1, 33)]    // rounding
    [InlineData(3, 2, 67)]    // rounding
    public void Score_is_clean_ratio_rounded(int total, int clean, int expected)
    {
        MigrabilityScoring.Score(total, clean).Should().Be(expected);
    }
}
