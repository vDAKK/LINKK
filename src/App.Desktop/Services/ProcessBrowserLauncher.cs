using System.Diagnostics;
using LINKK.Infrastructure.Broker;

namespace LINKK.Desktop.Services;

public sealed class ProcessBrowserLauncher : IBrowserLauncher
{
    public void Open(Uri url) =>
        Process.Start(new ProcessStartInfo(url.ToString()) { UseShellExecute = true });
}
