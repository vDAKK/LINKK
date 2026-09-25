using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using LINKK.Application.Jobs.Engine;

namespace LINKK.Desktop.ViewModels;

/// <summary>
/// One row of the live migration grid — a step of the engine's plan.
///
/// Rows are created for the WHOLE plan before the run starts, so the user sees
/// what is going to happen instead of discovering it one log line at a time.
/// They then flip state as the engine reports each step's lifecycle.
/// </summary>
public sealed partial class MigrationStepRowViewModel : ObservableObject
{
    public MigrationStepRowViewModel(MigrationStepKind kind, string key, string title)
    {
        Kind = kind;
        Key = key;
        Title = title;
    }

    /// <summary>Identity within the plan; pairs with <see cref="Key"/>.</summary>
    public MigrationStepKind Kind { get; }

    public string Key { get; }

    [ObservableProperty] private string _title;

    [ObservableProperty] private MigrationStepState _state = MigrationStepState.Pending;

    /// <summary>Human-readable result, e.g. "copiés=412 skippés=0 échecs=0".</summary>
    [ObservableProperty] private string _detail = "en attente";

    [ObservableProperty] private string? _error;

    [ObservableProperty] private int _attempts;

    [ObservableProperty] private TimeSpan? _duration;

    /// <summary>True when this step was skipped because a previous run did it.</summary>
    [ObservableProperty] private bool _fromPreviousRun;

    public int ItemsCopied { get; private set; }
    public int ItemsFailed { get; private set; }
    public int ItemsSkipped { get; private set; }

    // ── Presentation helpers ────────────────────────────────────────────────
    // Exposed as plain booleans/strings rather than brushes so the colours stay
    // in the stylesheet (and keep working if the theme changes).

    public bool IsPending => State == MigrationStepState.Pending;
    public bool IsRunning => State == MigrationStepState.Running;
    public bool IsCompleted => State == MigrationStepState.Completed;
    public bool IsFailed => State == MigrationStepState.Failed;
    public bool IsSkipped => State == MigrationStepState.Skipped;

    /// <summary>Rows the "problèmes seulement" filter keeps.</summary>
    public bool IsProblem => IsFailed || ItemsFailed > 0;

    public string Glyph => State switch
    {
        MigrationStepState.Completed => FromPreviousRun ? "=" : "✓",
        MigrationStepState.Failed => "✗",
        MigrationStepState.Running => "⟳",
        MigrationStepState.Skipped => "–",
        _ => "·",
    };

    public string DurationText => Duration is { } d
        ? (d.TotalMinutes >= 1 ? $"{(int)d.TotalMinutes}:{d.Seconds:D2}" : $"{d.TotalSeconds:F1}s")
        : "";

    public string AttemptsText => Attempts > 1 ? $"↻{Attempts}" : "";

    /// <summary>Applies one engine progress report to this row.</summary>
    public void Apply(EngineProgress p)
    {
        Attempts = p.Attempts;
        FromPreviousRun = p.Phase == StepPhase.AlreadyDone;

        switch (p.Phase)
        {
            case StepPhase.Started:
                State = MigrationStepState.Running;
                Detail = "en cours…";
                Error = null;
                Duration = null;
                break;

            case StepPhase.AlreadyDone:
                State = p.State;
                Detail = p.Summary ?? "déjà fait";
                Duration = p.Duration;
                ReadCounts(p.CountsJson);
                break;

            default:
                State = p.State;
                Detail = p.Summary ?? (p.State == MigrationStepState.Failed ? "échec" : "terminé");
                Error = p.Error;
                Duration = p.Duration;
                ReadCounts(p.CountsJson);
                break;
        }

        RaiseDerived();
    }

    /// <summary>
    /// Marks a row that never ran — the run was paused, cancelled or aborted
    /// before reaching it. Distinct from Skipped, which is a deliberate no-op.
    /// </summary>
    public void MarkNotReached()
    {
        if (State is MigrationStepState.Pending or MigrationStepState.Running)
        {
            State = MigrationStepState.Pending;
            Detail = "non atteinte";
            RaiseDerived();
        }
    }

    /// <summary>
    /// Counts come back as opaque JSON because the engine stays generic. Only
    /// the shapes the plan actually emits are read; anything else is ignored
    /// rather than treated as an error — a missing count is not a failure.
    /// </summary>
    private void ReadCounts(string? countsJson)
    {
        if (string.IsNullOrWhiteSpace(countsJson))
        {
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(countsJson);
            var root = doc.RootElement;
            ItemsCopied = ReadInt(root, "copied");
            ItemsFailed = ReadInt(root, "failed");
            ItemsSkipped = ReadInt(root, "skipped");
        }
        catch (JsonException)
        {
            // Malformed counts must never break the grid.
        }
    }

    private static int ReadInt(JsonElement root, string name) =>
        root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var v)
            ? v
            : 0;

    private void RaiseDerived()
    {
        OnPropertyChanged(nameof(IsPending));
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(IsCompleted));
        OnPropertyChanged(nameof(IsFailed));
        OnPropertyChanged(nameof(IsSkipped));
        OnPropertyChanged(nameof(IsProblem));
        OnPropertyChanged(nameof(Glyph));
        OnPropertyChanged(nameof(DurationText));
        OnPropertyChanged(nameof(AttemptsText));
    }

    partial void OnStateChanged(MigrationStepState value) => RaiseDerived();
    partial void OnDurationChanged(TimeSpan? value) => OnPropertyChanged(nameof(DurationText));
    partial void OnAttemptsChanged(int value) => OnPropertyChanged(nameof(AttemptsText));
    partial void OnFromPreviousRunChanged(bool value) => OnPropertyChanged(nameof(Glyph));
}
