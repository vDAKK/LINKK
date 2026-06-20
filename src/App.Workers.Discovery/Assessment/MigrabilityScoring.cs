namespace LINKK.Workers.Discovery.Assessment;

/// <summary>
/// Pure migrability-score math. Kept free of I/O so it is unit-testable without
/// the PnP SDK. The score is the share of "clean" lists — lists with no Error or
/// Warning finding (Info does not count against a list).
/// </summary>
public static class MigrabilityScoring
{
    /// <summary>
    /// Clean lists = total minus the number of distinct lists carrying at least
    /// one Error or Warning finding. Clamped to [0, listsTotal].
    /// </summary>
    public static int CleanLists(IReadOnlyList<AssessmentFinding> findings, int listsTotal)
    {
        var dirty = findings
            .Where(f => f.Severity is AssessmentSeverity.Error or AssessmentSeverity.Warning)
            .Select(f => f.ListTitle)
            .Distinct(StringComparer.Ordinal)
            .Count();
        var clean = listsTotal - dirty;
        return clean < 0 ? 0 : clean;
    }

    public static int Score(int listsTotal, int listsClean) =>
        listsTotal == 0 ? 100 : (int)Math.Round(100.0 * listsClean / listsTotal, MidpointRounding.AwayFromZero);
}
