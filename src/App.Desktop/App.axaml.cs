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
