using MolaGPT.Core.Chat.Tools;
using SkiaSharp;

namespace MolaGPT.App.Infrastructure;

internal static class ComputerClickPreview
{
    public static byte[]? Create(ToolResultImage image, int x, int y) => Render(image, x, y, false);
    public static byte[]? Full(ToolResultImage image, int x, int y) => Render(image, x, y, true);

    private static byte[]? Render(ToolResultImage image, int x, int y, bool full)
    {
        using var source = SKBitmap.Decode(Convert.FromBase64String(image.Base64Data));
        if (source is null || (uint)x >= source.Width || (uint)y >= source.Height) return null;
        // A dialog's title and current selection can be far from its action row.
        var smallWindow = full || (source.Width <= 640 && source.Height <= 800);
        var width = smallWindow ? source.Width : Math.Min(480, source.Width);
        var height = smallWindow ? source.Height : Math.Min(300, source.Height);
        var left = Math.Clamp(x - width / 2, 0, source.Width - width);
        var top = Math.Clamp(y - height / 2, 0, source.Height - height);
        x -= left;
        y -= top;
        using var crop = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(crop);
        canvas.DrawBitmap(source, -left, -top);
        using var ring = new SKPaint { Style = SKPaintStyle.Stroke, IsAntialias = true, StrokeWidth = 4, Color = SKColors.White };
        // Leave the centre clear for standard 16–24 px toolbar icons.
        canvas.DrawCircle(x, y, 23, ring);
        ring.Color = new SKColor(218, 50, 59);
        ring.StrokeWidth = 2;
        canvas.DrawCircle(x, y, 23, ring);
        using var png = crop.Encode(SKEncodedImageFormat.Png, 100);
        return png.ToArray();
    }

    public static bool Matches(ToolResultImage before, ToolResultImage after, int x, int y, bool wholeWindow)
    {
        using var a = SKBitmap.Decode(Convert.FromBase64String(before.Base64Data));
        using var b = SKBitmap.Decode(Convert.FromBase64String(after.Base64Data));
        if (a is null || b is null || a.Width != b.Width || a.Height != b.Height
            || (uint)x >= a.Width || (uint)y >= a.Height) return false;
        if (wholeWindow)
        {
            // Identical navigation buttons on different pages must remain usable.
            var differences = 0;
            for (var row = 0; row < a.Height; row += 8)
                for (var col = 0; col < a.Width; col += 8)
                    if (Changed(a.GetPixel(col, row), b.GetPixel(col, row)) && ++differences >= 12) return false;
        }
        static bool Changed(SKColor p, SKColor q) =>
            Math.Abs(p.Red - q.Red) + Math.Abs(p.Green - q.Green) + Math.Abs(p.Blue - q.Blue) > 72;
        var changed = 0;
        for (var row = Math.Max(y - 32, 0); row < Math.Min(y + 33, a.Height); row++)
            for (var col = Math.Max(x - 32, 0); col < Math.Min(x + 33, a.Width); col++)
            {
                var p = a.GetPixel(col, row);
                var q = b.GetPixel(col, row);
                // Tolerate JPEG noise and isolated pixel changes.
                if (Changed(p, q) && ++changed >= 12) return false;
            }
        return true;
    }
}
