using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using AssetLoader = Avalonia.Platform.AssetLoader;
using SkiaSharp;
using Native = MolaGPT.App.Selection.SelectionNative;

namespace MolaGPT.App.Views;

// Per-pixel alpha is independent of Avalonia's opaque low-latency swap chain.
// WS_EX_TRANSPARENT on a layered window passes input through to other processes.
internal sealed class ComputerUseLayer : IDisposable
{
    private const uint Styles = 0x80000 | 0x20 | 0x80 | 0x08000000; // layered, transparent, tool, no activate
    private const uint UlwAlpha = 2;
    private const int SwHide = 0;
    private const int WsExTopmost = 8;

    private static readonly Color Rose = Color.FromArgb(214, 77, 109);
    private static readonly Color EdgeRose = Color.FromArgb(234, 120, 144);
    private static readonly Color GlowRose = Color.FromArgb(239, 101, 135);
    private static readonly Color BackRose = Color.FromArgb(212, 103, 128);
    private static readonly Color ShadowTint = Color.FromArgb(46, 85, 32, 50);

    private nint _handle;
    private nint _glowHandle;
    private Rectangle _bounds;
    private bool _foreground;
    private float _scale;
    private byte _glowAlpha;
    private bool _glowVisible;

    private int _pointerX;
    private int _pointerY;
    private float _pointerScale;
    private bool _pointerHadRipple;
    private Point _from, _destination;
    private PointF _control;
    private long _moveStart, _lastClick, _rippleStart, _hoverChanged;
    private int _duration;
    private bool _hovered, _tipDark;
    private float _tipAlpha, _fadeFrom;
    private Bitmap? _tip;
    private float _tipScale;
    private bool _cachedDark;

    public bool PointerAnimating { get; private set; }
    public bool Moving { get; private set; }

    public nint TopLayer => _glowVisible ? _glowHandle : _handle;

    public void Frame(Rectangle bounds, nint target, float scale, float breath)
    {
        var foreground = target == 0;
        scale = Math.Clamp(scale, 0.75f, 4f);
        breath = Math.Clamp(breath, 0f, 1f);
        if (bounds.Width < 8 || bounds.Height < 8)
        {
            Hide();
            return;
        }

        var geometryChanged = _bounds != bounds
            || _foreground != foreground
            || Math.Abs(_scale - scale) > 0.01f;

        if (geometryChanged)
        {
            var halfMin = Math.Min(bounds.Width, bounds.Height) / 2;
            var borderWidth = Math.Min(Math.Max(2, (int)Math.Round((foreground ? 4f : 3f) * scale)), halfMin);
            var glintWidth = foreground && halfMin > borderWidth + 1 ? Math.Max(1, (int)Math.Round(scale)) : 0;
            var innerStart = borderWidth + glintWidth;

            // Base layer: crisp border, foreground inner white highlight, and minimum inset glow.
            var baseGlowDepth = Math.Min(
                Math.Max(1, (int)Math.Round((foreground ? 22f : 6f) * scale)),
                Math.Max(0, halfMin - innerStart));

            Draw(ref _handle, bounds, g =>
            {
                g.CompositingMode = CompositingMode.SourceCopy;
                var borderColor = foreground ? Color.FromArgb(242, EdgeRose) : Color.FromArgb(236, BackRose);
                for (var i = 0; i < borderWidth; i++)
                {
                    using var pen = new Pen(borderColor);
                    g.DrawRectangle(pen, i, i, bounds.Width - 1 - 2 * i, bounds.Height - 1 - 2 * i);
                }

                if (glintWidth > 0)
                {
                    using var glint = new Pen(Color.FromArgb(148, 255, 255, 255));
                    for (var i = borderWidth; i < innerStart; i++)
                        g.DrawRectangle(glint, i, i, bounds.Width - 1 - 2 * i, bounds.Height - 1 - 2 * i);
                }

                var maxBaseAlpha = foreground ? 132d : 64d;
                for (var step = 0; step < baseGlowDepth; step++)
                {
                    var t = 1d - (double)step / baseGlowDepth;
                    var alpha = (int)Math.Round(maxBaseAlpha * t * t);
                    if (alpha <= 0) break;
                    var i = innerStart + step;
                    using var pen = new Pen(Color.FromArgb(alpha, foreground ? GlowRose : BackRose));
                    g.DrawRectangle(pen, i, i, bounds.Width - 1 - 2 * i, bounds.Height - 1 - 2 * i);
                }
            });

            // Breathing bloom layer: rendered once per geometry change, then modulated via
            // UpdateLayeredWindow(hdcSrc=0) so DWM animates alpha with zero per-frame redraws.
            var bloomDepth = Math.Min(
                Math.Max(0, (int)Math.Round((foreground ? 44f : 14f) * scale)),
                Math.Max(0, halfMin - innerStart));

            if (bloomDepth > 0)
            {
                var initialAlpha = ComputeGlowAlpha(foreground, breath);
                Draw(ref _glowHandle, bounds, g =>
                {
                    g.CompositingMode = CompositingMode.SourceCopy;
                    var peakAlpha = foreground ? 156d : 82d;
                    for (var step = 0; step < bloomDepth; step++)
                    {
                        var t = 1d - (double)step / bloomDepth;
                        var alpha = (int)Math.Round(peakAlpha * Math.Pow(t, 1.85));
                        if (alpha <= 0) break;
                        var i = innerStart + step;
                        using var pen = new Pen(Color.FromArgb(alpha, foreground ? GlowRose : BackRose));
                        g.DrawRectangle(pen, i, i, bounds.Width - 1 - 2 * i, bounds.Height - 1 - 2 * i);
                    }
                }, initialAlpha);
                _glowAlpha = initialAlpha;
                _glowVisible = true;
            }
            else
            {
                HideGlow();
            }

            _bounds = bounds;
            _foreground = foreground;
            _scale = scale;
        }
        else if (_glowVisible && _glowHandle != 0)
        {
            var nextAlpha = ComputeGlowAlpha(foreground, breath);
            if (nextAlpha != _glowAlpha)
            {
                var blend = PackBlend(nextAlpha);
                if (!UpdateLayeredWindowAlpha(_glowHandle, 0, 0, 0, 0, 0, 0, ref blend, UlwAlpha))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                _glowAlpha = nextAlpha;
            }
        }

        PositionLayer(_handle, target);
        if (_glowVisible) PositionLayer(_glowHandle, foreground ? 0 : _handle);
    }

    private bool AdvancePointer(ref int x, ref int y, float scale, bool animate, long now)
    {
        var destination = new Point(x, y);
        if (!animate || _bounds.IsEmpty)
        {
            _destination = destination;
            _duration = 0;
            return false;
        }
        if (destination != _destination)
        {
            // Retarget from the last painted frame, including mid-flight changes.
            _from = new Point(_pointerX, _pointerY);
            _destination = destination;
            var dx = (float)x - _from.X;
            var dy = (float)y - _from.Y;
            var distance = MathF.Sqrt(dx * dx + dy * dy);
            var bend = Math.Min(0.105f, 52 * scale / Math.Max(1, distance)) * (dx < 0 ? -1 : 1);
            _control = new PointF(_from.X + dx / 2 + dy * bend, _from.Y + dy / 2 - dx * bend);
            _moveStart = now;
            _duration = distance > 2 * scale
                ? (int)Math.Clamp(92 + distance / scale * 0.41f, 120, 350) : 0;
            _rippleStart = 0;
        }
        var moving = now - _moveStart < _duration;
        if (moving)
        {
            var t = (now - _moveStart) / (float)_duration;
            var k = t * t * (3 - 2 * t);
            var j = 1 - k;
            x = (int)MathF.Round(j * j * _from.X + 2 * j * k * _control.X + k * k * x);
            y = (int)MathF.Round(j * j * _from.Y + 2 * j * k * _control.Y + k * k * y);
        }
        return moving;
    }

    private float HoverAlpha(int x, int y, float scale, bool animate, long now)
    {
        // The layered window stays click-through. Poll only while the overlay is visible.
        var hasCursor = Native.GetCursorPos(out var cursor);
        var dx = (cursor.X - x) / scale - 7;
        var dy = (cursor.Y - y) / scale - 11;
        var hover = hasCursor && dx * dx + dy * dy < 17 * 17;
        if (hover != _hovered)
        {
            _hovered = hover;
            _hoverChanged = now;
            _fadeFrom = _tipAlpha;
        }
        var fade = animate ? Math.Min(1f, (now - _hoverChanged) / 100f) : 1f;
        return _fadeFrom * (1 - fade) + (hover ? fade : 0);
    }

    public void Pointer(int x, int y, float scale, long clicked, nint target, bool animate, bool dark, Rectangle work)
    {
        scale = Math.Clamp(scale, 0.75f, 4f);
        var now = (long)Stopwatch.GetElapsedTime(0).TotalMilliseconds;
        Moving = AdvancePointer(ref x, ref y, scale, animate && target != 0, now);
        if (target == 0) _rippleStart = 0;
        if (!Moving && clicked != _lastClick)
        {
            _lastClick = clicked;
            _rippleStart = target != 0 && clicked != 0 ? now : 0;
        }
        var progress = _rippleStart == 0 ? -1f : (now - _rippleStart) / 440f;
        var hasRipple = progress is >= 0f and < 1f;
        var alpha = HoverAlpha(x, y, scale, animate, now);
        PointerAnimating = Moving || hasRipple || alpha != (_hovered ? 1f : 0f);
        if (!_bounds.IsEmpty && !hasRipple && !_pointerHadRipple && _tipAlpha == alpha
            && _tipDark == dark && _pointerScale == scale)
        {
            if (_pointerX == x && _pointerY == y)
            {
                PositionLayer(_handle, target);
                return;
            }
            // The compositor retains the triangle. Only its position changes during a glide.
            var dx = x - _pointerX;
            var dy = y - _pointerY;
            if (alpha == 0 && SetWindowPos(_handle, 0, _bounds.X + dx, _bounds.Y + dy,
                    0, 0, 0x215)) // NOSIZE | NOZORDER | NOACTIVATE | NOOWNERZORDER
            {
                _bounds.Offset(dx, dy);
                _pointerX = x;
                _pointerY = y;
                PositionLayer(_handle, target);
                return;
            }
        }

        DrawPointerBitmap(x, y, scale, dark, work, alpha, progress, hasRipple);
        PositionLayer(_handle, target);
        _pointerX = x;
        _pointerY = y;
        _pointerScale = scale;
        _pointerHadRipple = hasRipple;
        _tipAlpha = alpha;
        _tipDark = dark;
    }

    // Allocate the drawing closure only when the pixels actually change.
    private void DrawPointerBitmap(int x, int y, float scale, bool dark, Rectangle work,
        float alpha, float progress, bool hasRipple)
    {
        var r = (int)Math.Ceiling(34 * scale);
        var bounds = new Rectangle(x - r, y - r, 2 * r, 2 * r);
        var tip = Rectangle.Empty;
        if (alpha > 0)
        {
            if (_tip == null || _tipScale != scale || _cachedDark != dark)
            {
                _tip?.Dispose();
                _tip = RenderTip(scale, dark);
                _tipScale = scale;
                _cachedDark = dark;
            }
            var left = x + (int)Math.Round(28 * scale);
            if (left + _tip.Width > work.Right) left = x - _tip.Width - (int)Math.Round(12 * scale);
            var top = Math.Clamp(y - (int)Math.Round(5 * scale), work.Top, work.Bottom - _tip.Height);
            tip = new Rectangle(left, top, _tip.Width, _tip.Height);
            bounds = Rectangle.Union(bounds, tip);
        }
        Draw(ref _handle, bounds, g =>
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TranslateTransform(x - bounds.Left, y - bounds.Top);
            g.ScaleTransform(scale, scale);

            if (hasRipple)
            {
                var ease = 1f - (1f - progress) * (1f - progress) * (1f - progress);
                var radius = 6f + 22f * ease;
                var alpha = Math.Clamp((int)Math.Round(240f * (1f - progress)), 0, 255);
                using var ripple = new Pen(Color.FromArgb(alpha, Rose), 2f);
                g.DrawEllipse(ripple, -radius, -radius, radius * 2f, radius * 2f);
            }

            PointF[] triangle = [new(0f, 0f), new(17.5f, 13.5f), new(3.5f, 20.5f)];

            // Soft drop shadow so the white border stays legible over pure white windows.
            using (var shadow = new SolidBrush(ShadowTint))
            {
                g.TranslateTransform(0.6f, 2.2f);
                g.FillPolygon(shadow, triangle);
                g.TranslateTransform(0f, -0.9f);
                g.FillPolygon(shadow, triangle);
                g.TranslateTransform(-0.6f, -1.3f);
            }

            using var fill = new SolidBrush(Rose);
            using var outline = new Pen(Color.White, 2.1f) { LineJoin = LineJoin.Round };
            g.FillPolygon(fill, triangle);
            g.DrawPolygon(outline, triangle);
            if (!tip.IsEmpty)
            {
                g.ResetTransform();
                tip.Offset(-bounds.Left, -bounds.Top);
                if (alpha == 1) g.DrawImageUnscaled(_tip!, tip.Location);
                else
                {
                    using var attributes = new ImageAttributes();
                    attributes.SetColorMatrix(new ColorMatrix { Matrix33 = alpha });
                    g.DrawImage(_tip!, tip, 0, 0, tip.Width, tip.Height, GraphicsUnit.Pixel, attributes);
                }
            }
        });

        _bounds = bounds;
    }

    private static Bitmap RenderTip(float scale, bool dark)
    {
        static SKTypeface Typeface(string fileName) => SKTypeface.FromStream(AssetLoader.Open(
            new Uri($"avares://MolaGPT.Desktop/Assets/Fonts/{fileName}")));
        using var geist = Typeface("Geist-Medium.ttf");
        using var noto = Typeface("NotoSansSC-Medium.otf");
        var size = MathF.Round(13 * scale);
        using var latin = new SKFont(geist, size) { Hinting = SKFontHinting.Slight };
        using var cjk = new SKFont(noto, size) { Hinting = SKFontHinting.Slight };
        const string brand = "MolaGPT";
        const string action = "正在操作";
        var padding = MathF.Round(11 * scale);
        var second = padding + MathF.Round(latin.MeasureText(brand) + 4 * scale);
        var width = (int)MathF.Ceiling(second + cjk.MeasureText(action) + padding);
        var height = (int)MathF.Round(31 * scale);
        var baseline = MathF.Round(height / 2f + size * 0.36f);
        var bitmap = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
        var pixels = bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, bitmap.PixelFormat);
        try
        {
            using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul),
                pixels.Scan0, pixels.Stride);
            var canvas = surface.Canvas;
            canvas.Clear(SKColors.Transparent);
            using var paint = new SKPaint { IsAntialias = true, Color = dark ? new SKColor(43, 43, 50) : new SKColor(37, 40, 46) };
            var rect = new SKRect(0.5f, 0.5f, width - 0.5f, height - 0.5f);
            canvas.DrawRoundRect(rect, 7 * scale, 7 * scale, paint);
            if (dark)
            {
                using var border = new SKPaint { IsAntialias = true, IsStroke = true, StrokeWidth = 1f, Color = new SKColor(255, 255, 255, 48) };
                canvas.DrawRoundRect(rect, 7 * scale, 7 * scale, border);
            }
            paint.Color = dark ? new SKColor(237, 237, 239) : SKColors.White;
            canvas.DrawText(brand, padding, baseline, SKTextAlign.Left, latin, paint);
            canvas.DrawText(action, second, baseline, SKTextAlign.Left, cjk, paint);
        }
        finally { bitmap.UnlockBits(pixels); }
        return bitmap;
    }

    private static byte ComputeGlowAlpha(bool foreground, float breath)
    {
        var min = foreground ? 22f : 16f;
        var max = foreground ? 255f : 165f;
        return (byte)Math.Clamp((int)Math.Round(min + (max - min) * breath), 0, 255);
    }

    private static uint PackBlend(byte constantAlpha) =>
        0x01000000u | ((uint)constantAlpha << 16); // AC_SRC_ALPHA | SourceConstantAlpha

    // Stack each background layer directly above its target, below all occluding windows.
    // Show and position in one call so a new layer never flashes over the foreground app.
    private static void PositionLayer(nint layer, nint target)
    {
        const uint flags = 0x1 | 0x2 | 0x10 | 0x40 | 0x200; // no size/move/activation, show, no owner reorder
        static bool Topmost(nint hwnd) => (GetWindowLongW(hwnd, -20) & WsExTopmost) != 0;
        var topmost = target == 0 || Topmost(target);
        var above = target == 0 ? -1 : GetWindow(target, 3); // GW_HWNDPREV
        if (above == layer && Topmost(layer) == topmost)
        {
            if (!IsWindowVisible(layer)) SetWindowPos(layer, 0, 0, 0, 0, 0, flags | 0x4); // SWP_NOZORDER
            return;
        }
        if (target == 0 && Topmost(layer) && IsWindowVisible(layer)) return;

        if (!topmost && Topmost(layer))
        {
            SetWindowPos(layer, -2, 0, 0, 0, 0, flags & ~0x40u); // HWND_NOTOPMOST
            above = GetWindow(target, 3);
        }
        if (above == layer || above == 0 || (above != -1 && Topmost(above) != topmost))
            above = topmost ? -1 : 0;
        if (!SetWindowPos(layer, above, 0, 0, 0, 0, flags))
            ShowWindow(layer, SwHide);
    }

    private void Draw(ref nint handle, Rectangle bounds, Action<Graphics> paint, byte constantAlpha = 255)
    {
        var wasCreated = handle == 0;
        if (wasCreated)
            handle = CreateWindowExW(Styles, "STATIC", "", 0x80000000, 0, 0, 0, 0, 0, 0, 0, 0);

        using var bitmap = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(bitmap))
            paint(g);
        var image = bitmap.GetHbitmap(Color.FromArgb(0));
        var dc = CreateCompatibleDC(0);
        var old = SelectObject(dc, image);
        try
        {
            var origin = Point.Empty;
            var position = bounds.Location;
            var size = bounds.Size;
            var blend = PackBlend(constantAlpha);
            if (!UpdateLayeredWindow(handle, 0, ref position, ref size, dc, ref origin, 0, ref blend, UlwAlpha))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        finally
        {
            SelectObject(dc, old);
            DeleteObject(image);
            DeleteDC(dc);
        }
    }

    private void HideGlow()
    {
        if (_glowHandle != 0 && _glowVisible)
            ShowWindow(_glowHandle, SwHide);
        _glowVisible = false;
        _glowAlpha = 0;
    }

    public void Hide()
    {
        if (_handle != 0 && !_bounds.IsEmpty)
            ShowWindow(_handle, SwHide);
        HideGlow();
        _bounds = Rectangle.Empty;
        ResetPointer();
    }

    public void Dispose()
    {
        _tip?.Dispose();
        _tip = null;
        if (_handle != 0) DestroyWindow(_handle);
        if (_glowHandle != 0) DestroyWindow(_glowHandle);
        _handle = 0;
        _glowHandle = 0;
        _bounds = Rectangle.Empty;
        _glowVisible = false;
        _glowAlpha = 0;
        ResetPointer();
    }

    private void ResetPointer()
    {
        _lastClick = _rippleStart = 0;
        _pointerHadRipple = false;
        Moving = PointerAnimating = _hovered = false;
        _tipAlpha = _fadeFrom = 0;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint CreateWindowExW(uint ex, string cls, string name, uint style, int x, int y, int w, int h, nint owner, nint menu, nint instance, nint param);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool UpdateLayeredWindow(nint hwnd, nint dst, ref Point pos, ref Size size, nint src, ref Point origin, uint key, ref uint blend, uint flags);
    [DllImport("user32.dll", EntryPoint = "UpdateLayeredWindow", SetLastError = true)] private static extern bool UpdateLayeredWindowAlpha(nint hwnd, nint dst, nint pos, nint size, nint src, nint origin, uint key, ref uint blend, uint flags);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint hwnd, uint cmd);
    [DllImport("user32.dll")] private static extern int GetWindowLongW(nint hwnd, int index);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int cmd);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hwnd);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);
}
