using System.IO;
using System.Text.Json;
using Avalonia;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace LINKK.Desktop.ViewModels;

/// <summary>
/// Paramètres — everything visible, no hidden menus, and nothing shown that
/// does not do something. The accent swatch mutates the shared brush instances
/// in <c>Application.Resources</c>, so every view referencing the accent family
/// re-renders without a restart; the migration switches are read by
/// <see cref="MigrationViewModel"/> at run time.
///
/// Choices persist to LocalAppData/LINKK/settings.json, mirroring how the
/// migration toggles already survive a restart — a preferences screen that
/// forgets on every launch is barely a preferences screen.
///
/// The interface-density segmented control used to live here. It flipped a
/// flag nothing read: every padding in the app is hard-coded per control, so
/// honouring it means a real spacing system, not a setting. It was removed
/// rather than left as decoration.
/// </summary>
public partial class SettingsViewModel : ViewModelBase
{
    [ObservableProperty] private string _accent = "indigo";

    /// <summary>Auto-include Lookup-target lists in the migration scope.
    /// Read by <see cref="MigrationViewModel"/> before each run.</summary>
    [ObservableProperty] private bool _autoLookup = true;

    /// <summary>Require a second click on "Lancer la migration", showing a
    /// recap of what is about to be written to the target.</summary>
    [ObservableProperty] private bool _confirmBeforeRun = true;

    /// <summary>Emit per-step detail lines (schema, views, formatters) into
    /// the run journal.</summary>
    [ObservableProperty] private bool _verboseLogging;

    public SettingsViewModel()
    {
        Load();
    }

    public bool IsIndigo => Accent == "indigo";
    public bool IsViolet => Accent == "violet";
    public bool IsBlue => Accent == "blue";
    public bool IsTeal => Accent == "teal";

    public string AppVersion =>
        System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "2.0";

    partial void OnAutoLookupChanged(bool value) => Save();
    partial void OnConfirmBeforeRunChanged(bool value) => Save();
    partial void OnVerboseLoggingChanged(bool value) => Save();

    partial void OnAccentChanged(string value)
    {
        Save();
        OnPropertyChanged(nameof(IsIndigo));
        OnPropertyChanged(nameof(IsViolet));
        OnPropertyChanged(nameof(IsBlue));
        OnPropertyChanged(nameof(IsTeal));
    }

    [RelayCommand]
    private void SetAccent(string? id)
    {
        if (string.IsNullOrEmpty(id)) return;
        Accent = id;
        ApplyAccent(id);
    }

    /// <summary>
    /// Applies the persisted accent to the live resource brushes. Called by the
    /// shell once Avalonia is up — the constructor runs too early, when
    /// <c>Application.Current</c> may not have its resources yet.
    /// </summary>
    public void ApplyPersistedAccent() => ApplyAccent(Accent);

    private static string SettingsPath
    {
        get
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LINKK");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "settings.json");
        }
    }

    private sealed record PersistedSettings(
        string? Accent, bool? AutoLookup, bool? ConfirmBeforeRun, bool? VerboseLogging);

    private bool _loading;

    private void Load()
    {
        _loading = true;
        try
        {
            if (!File.Exists(SettingsPath)) return;
            var s = JsonSerializer.Deserialize<PersistedSettings>(File.ReadAllText(SettingsPath));
            if (s is null) return;

            if (!string.IsNullOrEmpty(s.Accent)) Accent = s.Accent;
            if (s.AutoLookup is { } a) AutoLookup = a;
            if (s.ConfirmBeforeRun is { } c) ConfirmBeforeRun = c;
            if (s.VerboseLogging is { } v) VerboseLogging = v;
        }
        catch
        {
            // Corrupt or unreadable settings fall back to defaults; losing
            // preferences must never stop the app from starting.
        }
        finally
        {
            _loading = false;
        }
    }

    private void Save()
    {
        // Load() assigns the properties, which fires the change handlers — don't
        // write the file back while we are still reading it.
        if (_loading) return;
        try
        {
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(
                new PersistedSettings(Accent, AutoLookup, ConfirmBeforeRun, VerboseLogging)));
        }
        catch
        {
            // Non-critical — losing the next-launch state is annoying, not fatal.
        }
    }

    // val, soft, soft-2, border, text, hover — mirrors ACCENTS in screen_misc.jsx.
    private static readonly Dictionary<string, string[]> Palettes = new()
    {
        ["indigo"] = ["#5B50E6", "#EFEDFD", "#E6E3FC", "#D6D1FA", "#4A3FD0", "#4D42D8"],
        ["violet"] = ["#7C3AED", "#F3ECFE", "#E9DDFD", "#DCC9FB", "#6D28D9", "#6D28D9"],
        ["blue"]   = ["#2F6BDB", "#E9F0FD", "#D8E6FC", "#C2D8FA", "#2257BD", "#2A60C9"],
        ["teal"]   = ["#0E8A8A", "#E2F4F4", "#CDEDED", "#ABE0E0", "#0B7373", "#0C7A7A"],
    };

    public static void ApplyAccent(string id)
    {
        if (!Palettes.TryGetValue(id, out var p)) return;
        var app = Avalonia.Application.Current;
        if (app is null) return;

        var val = Color.Parse(p[0]);
        var soft = Color.Parse(p[1]);
        var soft2 = Color.Parse(p[2]);
        var border = Color.Parse(p[3]);
        var text = Color.Parse(p[4]);
        var hover = Color.Parse(p[5]);

        Set(app, "Accent", val); Set(app, "BrandPrimary", val);
        Set(app, "AccentHover", hover); Set(app, "BrandPrimaryHover", hover);
        Set(app, "AccentPress", hover);
        Set(app, "AccentSoft", soft); Set(app, "BrandSubtle", soft); Set(app, "TopbarActiveBg", soft);
        Set(app, "AccentSoft2", soft2);
        Set(app, "AccentBorder", border); Set(app, "BrandSubtleBorder", border);
        Set(app, "AccentText", text); Set(app, "TopbarActiveText", text); Set(app, "SidebarActiveText", text);
    }

    private static void Set(Avalonia.Application app, string key, Color c)
    {
        if (app.Resources.TryGetResource(key, app.ActualThemeVariant, out var res) &&
            res is SolidColorBrush brush)
        {
            brush.Color = c;
        }
    }
}
