using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using LINKK.Desktop.ViewModels;

namespace LINKK.Desktop.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();

        // On macOS the system caption buttons (red/yellow/green traffic lights)
        // are drawn at the TOP-LEFT of the extended client area — right on top
        // of our brand. Inset the brand to clear them, and zero the right-hand
        // spacer that only matters for Windows' right-aligned caption buttons.
        if (OperatingSystem.IsMacOS())
        {
            BrandPanel.Margin = new Thickness(72, 0, 0, 0);
            CaptionSpacer.Width = 8;
        }
    }

    /// <summary>Drag the window from the integrated titlebar (brand + drag
    /// region). Only on a primary-button press so it doesn't fight clicks on
    /// the window controls. A double-click zooms the window (Normal ⇄ Maximized)
    /// — on macOS this matches the native title-bar "zoom" gesture, which is
    /// distinct from the green-button full-screen.</summary>
    private void TitlebarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        if (e.ClickCount == 2)
        {
            WindowState = WindowState == WindowState.Maximized
                ? WindowState.Normal
                : WindowState.Maximized;
            return;
        }

        BeginMoveDrag(e);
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
