using System.IO;
using SkiaSharp;

// One-shot generator for the LINKK app icon. Renders the chain-link badge
// (matching Assets/linkk-logo.svg) at every size needed by the OS shells:
//   * Window.Icon (Avalonia)            → linkk-logo.png 512x512
//   * macOS .icns app bundle            → 16/32/128/256/512 + @2x retina sizes
//   * Windows .ico app bundle           → 16/32/48/64/128/256
//
// Why not depend on Avalonia.Svg.Skia and load the SVG at runtime? We pinned
// the LINKK logo motif (rounded badge + two interlocking links), so a tiny
// dependency-free generator that knows the geometry by heart is more
// predictable than wiring an SVG renderer + asset loader for one icon.

var assetsDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "App.Desktop", "Assets"));
Directory.CreateDirectory(assetsDir);

// === Window.Icon (high-res PNG) ===
SaveLogoPng(Path.Combine(assetsDir, "linkk-logo.png"), 512);

// === macOS .iconset bundle ===
// Apple's iconutil takes a folder named *.iconset with very specific filenames.
// After this generator runs, post-process with:  iconutil -c icns linkk-logo.iconset
var iconset = Path.Combine(assetsDir, "linkk-logo.iconset");
Directory.CreateDirectory(iconset);
SaveLogoPng(Path.Combine(iconset, "icon_16x16.png"), 16);
SaveLogoPng(Path.Combine(iconset, "icon_16x16@2x.png"), 32);
SaveLogoPng(Path.Combine(iconset, "icon_32x32.png"), 32);
SaveLogoPng(Path.Combine(iconset, "icon_32x32@2x.png"), 64);
SaveLogoPng(Path.Combine(iconset, "icon_128x128.png"), 128);
SaveLogoPng(Path.Combine(iconset, "icon_128x128@2x.png"), 256);
SaveLogoPng(Path.Combine(iconset, "icon_256x256.png"), 256);
SaveLogoPng(Path.Combine(iconset, "icon_256x256@2x.png"), 512);
SaveLogoPng(Path.Combine(iconset, "icon_512x512.png"), 512);
SaveLogoPng(Path.Combine(iconset, "icon_512x512@2x.png"), 1024);

// === Windows .ico (multi-size container) ===
// ICO is a tiny header + per-size entries. We embed PNGs (modern Windows
// understands PNG-encoded ICO entries — keeps the file small and crisp at
// every scale).
var sizes = new[] { 16, 32, 48, 64, 128, 256 };
WriteIco(Path.Combine(assetsDir, "linkk-logo.ico"), sizes);

Console.WriteLine($"Wrote logo assets under {assetsDir}");
Console.WriteLine("Next step (macOS .icns): iconutil -c icns linkk-logo.iconset");

static void SaveLogoPng(string path, int size)
{
    using var img = RenderLogo(size);
    using var data = img.Encode(SKEncodedImageFormat.Png, 100);
    using var fs = File.Create(path);
    data.SaveTo(fs);
}

static SKImage RenderLogo(int size)
{
    var info = new SKImageInfo(size, size, SKColorType.Rgba8888, SKAlphaType.Premul);
    using var surface = SKSurface.Create(info);
    var canvas = surface.Canvas;
    canvas.Clear(SKColors.Transparent);

    // === Apple's macOS app-icon template proportions ===
    // Reference: 1024-canvas with an 824-squircle centred — 100px inset on
    // every side (~9.77%). Apple does the drop shadow at render time, and
    // the inset is what keeps every Dock icon visually aligned. Without it,
    // our badge looks oversized next to standard apps in the Dock.
    // Squircle corner radius is ~22.5% of the inner edge.
    float inset = size * 100f / 1024f;
    float innerEdge = size - 2 * inset;
    float innerRadius = innerEdge * 185f / 824f;

    // === Rounded badge — diagonal indigo→violet gradient, matching App.axaml's
    //     BrandGradient (#6366F1 → #8B5CF6). Drawn inset, not edge-to-edge. ===
    var badgeRect = new SKRect(inset, inset, size - inset, size - inset);
    using (var paint = new SKPaint
    {
        IsAntialias = true,
        Shader = SKShader.CreateLinearGradient(
            new SKPoint(inset, inset),
            new SKPoint(size - inset, size - inset),
            new[] { new SKColor(0x63, 0x66, 0xF1), new SKColor(0x8B, 0x5C, 0xF6) },
            new[] { 0f, 1f },
            SKShaderTileMode.Clamp),
    })
    {
        canvas.DrawRoundRect(badgeRect, innerRadius, innerRadius, paint);
    }

    // === Two interlocking chain links — white stroke. Geometry is in the same
    //     64-unit reference as the SVG; we scale onto innerEdge (not the full
    //     canvas), then translate by the inset so the artwork lives inside
    //     the squircle. ===
    float scale = innerEdge / 64f;
    float strokeWidth = scale * 4.5f;
    using (var stroke = new SKPaint
    {
        IsAntialias = true,
        Style = SKPaintStyle.Stroke,
        StrokeWidth = strokeWidth,
        StrokeCap = SKStrokeCap.Round,
        Color = SKColors.White,
    })
    {
        float linkRx = 10f * scale;
        var leftLink = new SKRect(
            inset + 11 * scale, inset + 22 * scale,
            inset + (11 + 24) * scale, inset + (22 + 20) * scale);
        var rightLink = new SKRect(
            inset + 29 * scale, inset + 22 * scale,
            inset + (29 + 24) * scale, inset + (22 + 20) * scale);
        canvas.DrawRoundRect(leftLink, linkRx, linkRx, stroke);
        canvas.DrawRoundRect(rightLink, linkRx, linkRx, stroke);
    }

    return surface.Snapshot();
}

// Minimal ICO writer — wraps PNG-encoded entries in the ICONDIR / ICONDIRENTRY
// header structure. Modern Windows (Vista+) reads PNG ICO entries natively, so
// this gives crisp icons at every size without BMP-DIB dance. Spec:
// https://en.wikipedia.org/wiki/ICO_(file_format)
static void WriteIco(string path, int[] sizes)
{
    var pngs = sizes.Select(s =>
    {
        using var img = RenderLogo(s);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        return (Size: s, Bytes: data.ToArray());
    }).ToArray();

    using var fs = File.Create(path);
    using var bw = new BinaryWriter(fs);

    // ICONDIR header (6 bytes)
    bw.Write((ushort)0);          // reserved
    bw.Write((ushort)1);          // type = 1 (icon)
    bw.Write((ushort)pngs.Length);

    // ICONDIRENTRY for each entry (16 bytes each)
    int offset = 6 + pngs.Length * 16;
    foreach (var (size, bytes) in pngs)
    {
        bw.Write((byte)(size >= 256 ? 0 : size)); // width  (0 = 256)
        bw.Write((byte)(size >= 256 ? 0 : size)); // height (0 = 256)
        bw.Write((byte)0);                        // colour palette count (0 = no palette)
        bw.Write((byte)0);                        // reserved
        bw.Write((ushort)1);                      // colour planes
        bw.Write((ushort)32);                     // bits per pixel
        bw.Write((uint)bytes.Length);
        bw.Write((uint)offset);
        offset += bytes.Length;
    }

    foreach (var (_, bytes) in pngs)
    {
        bw.Write(bytes);
    }
}
