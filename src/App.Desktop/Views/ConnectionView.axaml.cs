using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace LINKK.Desktop.Views;

public partial class ConnectionView : UserControl
{
    public ConnectionView()
    {
        InitializeComponent();
    }

    /// <summary>Open the Entra admin centre's app-registrations page in the
    /// system browser so the user can follow the tutorial steps. Best-effort —
    /// silently ignored if the OS can't launch a browser.</summary>
    private void OpenEntraPortal(object? sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(
                "https://entra.microsoft.com/#view/Microsoft_AAD_RegisteredApps/ApplicationsListBlade")
            { UseShellExecute = true });
        }
        catch
        {
            // best-effort; the user can navigate manually.
        }
    }
}
