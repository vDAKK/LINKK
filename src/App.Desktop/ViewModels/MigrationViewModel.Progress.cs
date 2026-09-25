using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LINKK.Application.Jobs.Engine;
using Avalonia.Threading;

namespace LINKK.Desktop.ViewModels;

/// <summary>
/// Live progress surface for the migration run: the per-step grid, the headline
/// counters and the elapsed clock.
///
/// The point of this half is that a running migration is legible at a glance —
/// what is done, what is in flight, what failed, what is still coming — instead
/// of being a scrolling text journal the user has to parse. The journal is kept,
/// demoted to an expandable detail pane.
/// </summary>
public partial class MigrationViewModel
{
    /// <summary>
    /// One row per planned step, seeded BEFORE the run so the whole plan is
    /// visible upfront, then flipped in place as the engine reports.
    /// </summary>
    public ObservableCollection<MigrationStepRowViewModel> PlanSteps { get; } = [];

    /// <summary>Rows after the "problèmes seulement" filter.</summary>
    public ObservableCollection<MigrationStepRowViewModel> VisibleSteps { get; } = [];

    [ObservableProperty] private bool _showOnlyProblems;

    [ObservableProperty] private bool _isJournalExpanded;

    [ObservableProperty] private int _stepsTotal;
    [ObservableProperty] private int _stepsDone;
    [ObservableProperty] private int _stepsFailed;
    [ObservableProperty] private int _itemsCopiedTotal;
    [ObservableProperty] private int _itemsFailedTotal;

    [ObservableProperty] private string _elapsedText = "";

    /// <summary>True once a run has produced at least one row, so the grid and
    /// the journal toggle only appear when there is something to show.</summary>
    public bool HasPlanSteps => PlanSteps.Count > 0;

    private readonly Stopwatch _runClock = new();
    private DispatcherTimer? _clockTimer;

    /// <summary>
    /// The journal is collapsed by default now that the grid carries the
    /// narrative; it stays one click away for the cases the grid cannot
    /// summarise (stack traces, per-item errors).
    /// </summary>
    [RelayCommand]
    private void ToggleJournal() => IsJournalExpanded = !IsJournalExpanded;

    /// <summary>
    /// Builds the grid rows from the plan before the engine starts. Titles and
    /// identities come straight from the plan, so a row always addresses the
    /// same step the engine will report on.
    /// </summary>
    private void SeedPlanRows(IReadOnlyList<PlannedStep> plan)
    {
        PlanSteps.Clear();
        foreach (var step in plan)
        {
            PlanSteps.Add(new MigrationStepRowViewModel(step.Kind, step.Key, step.Title));
        }

        StepsTotal = plan.Count;
        StepsDone = 0;
        StepsFailed = 0;
        ItemsCopiedTotal = 0;
        ItemsFailedTotal = 0;
        OnPropertyChanged(nameof(HasPlanSteps));
        RefreshVisibleSteps();
    }

    /// <summary>
    /// Applies one engine report to the matching row. Matching is on
    /// <c>(Kind, Key)</c> — the same identity the engine and the step store use,
    /// so a resumed run updates the right rows even though the plan object is new.
    /// </summary>
    private void OnEngineProgress(EngineProgress p)
    {
        var row = PlanSteps.FirstOrDefault(r => r.Kind == p.Kind && r.Key == p.StepKey);
        if (row is null)
        {
            return;
        }

        var wasProblem = row.IsProblem;
        row.Apply(p);

        Phase = $"[{p.StepIndex + 1}/{p.TotalSteps}] {p.CurrentTitle}";
        PercentComplete = p.PercentComplete * 100.0;

        if (p.Phase != StepPhase.Started)
        {
            StepsDone = PlanSteps.Count(r => r.IsCompleted || r.IsSkipped);
            StepsFailed = PlanSteps.Count(r => r.IsFailed);
            ItemsCopiedTotal = PlanSteps.Sum(r => r.ItemsCopied);
            ItemsFailedTotal = PlanSteps.Sum(r => r.ItemsFailed);
        }

        // Keep the filtered view in sync only when this row's membership
        // actually changed — rebuilding on every report would reset scroll
        // position several times per second on a large plan.
        if (ShowOnlyProblems && wasProblem != row.IsProblem)
        {
            RefreshVisibleSteps();
        }
    }

    partial void OnShowOnlyProblemsChanged(bool value) => RefreshVisibleSteps();

    private void RefreshVisibleSteps()
    {
        VisibleSteps.Clear();
        foreach (var row in ShowOnlyProblems ? PlanSteps.Where(r => r.IsProblem) : PlanSteps)
        {
            VisibleSteps.Add(row);
        }
    }

    /// <summary>
    /// Marks every step the run never reached, so a paused or cancelled run
    /// does not leave rows looking like they are still in flight.
    /// </summary>
    private void FinalizePlanRows()
    {
        foreach (var row in PlanSteps)
        {
            row.MarkNotReached();
        }
        RefreshVisibleSteps();
    }

    private void StartRunClock()
    {
        _runClock.Restart();
        ElapsedText = "0:00";

        _clockTimer?.Stop();
        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clockTimer.Tick += (_, _) =>
        {
            var e = _runClock.Elapsed;
            ElapsedText = e.TotalHours >= 1
                ? $"{(int)e.TotalHours}:{e.Minutes:D2}:{e.Seconds:D2}"
                : $"{(int)e.TotalMinutes}:{e.Seconds:D2}";
        };
        _clockTimer.Start();
    }

    private void StopRunClock()
    {
        _clockTimer?.Stop();
        _clockTimer = null;
        _runClock.Stop();
    }
}
