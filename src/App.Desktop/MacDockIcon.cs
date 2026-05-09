using System.Runtime.InteropServices;
using Avalonia.Platform;

namespace LINKK.Desktop;

/// <summary>
/// macOS-only helper: pushes the LINKK logo into the Dock and the macOS app
/// switcher (⌘Tab) by calling <c>NSApplication.setApplicationIconImage:</c>
/// at startup. Avalonia's <c>Window.Icon</c> only feeds the Windows taskbar /
/// in-window decoration — it does NOT touch the macOS Dock when the process
/// runs outside a packaged <c>.app</c> bundle (i.e. <c>dotnet run</c> in dev).
/// Without this helper, the Dock shows the generic terminal/.NET icon.
/// </summary>
internal static class MacDockIcon
{
    private const string ObjC = "/usr/lib/libobjc.dylib";

    [DllImport(ObjC)]
    private static extern IntPtr objc_getClass(string name);

    [DllImport(ObjC)]
    private static extern IntPtr sel_registerName(string name);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr objc_msgSend(IntPtr receiver, IntPtr selector);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr objc_msgSend_ptr(IntPtr receiver, IntPtr selector, IntPtr arg);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr objc_msgSend_bytes(IntPtr receiver, IntPtr selector, IntPtr bytes, ulong length);

    public static void Apply(Uri assetUri)
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        try
        {
            // Load the Avalonia resource as raw PNG bytes.
            using var stream = AssetLoader.Open(assetUri);
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            var pngBytes = ms.ToArray();

            // NSData *data = [NSData dataWithBytes:pngBytes length:length];
            var nsData = objc_getClass("NSData");
            var dataWithBytes = sel_registerName("dataWithBytes:length:");
            var bytesPtr = Marshal.AllocHGlobal(pngBytes.Length);
            try
            {
                Marshal.Copy(pngBytes, 0, bytesPtr, pngBytes.Length);
                var data = objc_msgSend_bytes(nsData, dataWithBytes, bytesPtr, (ulong)pngBytes.Length);
                if (data == IntPtr.Zero)
                {
                    return;
                }

                // NSImage *image = [[NSImage alloc] initWithData:data];
                var nsImage = objc_getClass("NSImage");
                var alloc = objc_msgSend(nsImage, sel_registerName("alloc"));
                var image = objc_msgSend_ptr(alloc, sel_registerName("initWithData:"), data);
                if (image == IntPtr.Zero)
                {
                    return;
                }

                // [[NSApplication sharedApplication] setApplicationIconImage:image];
                var nsApp = objc_getClass("NSApplication");
                var sharedApp = objc_msgSend(nsApp, sel_registerName("sharedApplication"));
                objc_msgSend_ptr(sharedApp, sel_registerName("setApplicationIconImage:"), image);
            }
            finally
            {
                Marshal.FreeHGlobal(bytesPtr);
            }
        }
        catch
        {
            // Best-effort: a missing AppKit / Avalonia asset shouldn't crash
            // the app. Worst case the Dock keeps the generic icon.
        }
    }
}
