using Avalonia.Controls;
using Avalonia.Input;
using LINKK.Desktop.ViewModels;

namespace LINKK.Desktop.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
    }

    /// <summary>Click outside the About card → dismiss the popup.</summary>
    private void AboutBackdropTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is ShellViewModel vm)
        {
            vm.CloseAboutCommand.Execute(null);
        }
    }

    /// <summary>Click inside the About card MUST NOT propagate to the
    /// backdrop (which would close the popup mid-interaction).</summary>
    private void AboutCardTapped(object? sender, TappedEventArgs e) => e.Handled = true;

    private void ShortcutsBackdropTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is ShellViewModel vm)
        {
            vm.CloseShortcutsHelpCommand.Execute(null);
        }
    }

    private void ShortcutsCardTapped(object? sender, TappedEventArgs e) => e.Handled = true;
}
