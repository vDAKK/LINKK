using Avalonia;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace LINKK.Desktop.ViewModels;

/// <summary>
/// Paramètres — everything visible, no hidden menus. Density + accent are
/// applied live: the accent swatch mutates the shared brush instances in
/// <c>Application.Resources</c>, so every view referencing the accent family
/// re-renders without a restart.
/// </summary>
public partial class SettingsViewModel : ViewModelBase
{
    [ObservableProperty] private string _density = "cozy";
    [ObservableProperty] private string _accent = "indigo";

    [ObservableProperty] private bool _autoLookup = true;
    [ObservableProperty] private bool _confirmBeforeRun = true;
    [ObservableProperty] private bool _verboseLogging;

    public bool IsCozy => Density == "cozy";
    public bool IsCompact => Density == "compact";
    public bool IsIndigo => Accent == "indigo";
    public bool IsViolet => Accent == "violet";
    public bool IsBlue => Accent == "blue";
    public bool IsTeal => Accent == "teal";

    public string AppVersion =>
        System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "2.0";

    partial void OnDensityChanged(string value)
    {
        OnPropertyChanged(nameof(IsCozy));
        OnPropertyChanged(nameof(IsCompact));
    }

    partial void OnAccentChanged(string value)
    {
        OnPropertyChanged(nameof(IsIndigo));
        OnPropertyChanged(nameof(IsViolet));
        OnPropertyChanged(nameof(IsBlue));
        OnPropertyChanged(nameof(IsTeal));
    }

    [RelayCommand] private void SetCozy() => Density = "cozy";
    [RelayCommand] private void SetCompact() => Density = "compact";

    [RelayCommand]
    private void SetAccent(string? id)
    {
        if (string.IsNullOrEmpty(id)) return;
        Accent = id;
        ApplyAccent(id);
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
