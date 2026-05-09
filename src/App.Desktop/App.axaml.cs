using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using LINKK.Desktop.ViewModels;
using LINKK.Desktop.Views;
using Microsoft.Extensions.DependencyInjection;

namespace LINKK.Desktop;

public partial class App : global::Avalonia.Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // Push the LINKK badge into the macOS Dock. No-op on Windows / Linux
            // (those use Window.Icon / .desktop entry / packaging icons).
            MacDockIcon.Apply(new Uri("avares://LINKK.Desktop/Assets/linkk-logo.png"));

            var shellVm = AppHost.Services.GetRequiredService<ShellViewModel>();
            desktop.MainWindow = new MainWindow
            {
                DataContext = shellVm,
            };
            shellVm.Initialize();
        }

        base.OnFrameworkInitializationCompleted();
    }
}
