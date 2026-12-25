using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.VisualTree;
using System.Runtime.InteropServices;

namespace MolaGPT.App.Views;

/// <summary>
/// Shared native shell for every MolaGPT window.
/// </summary>
public class MolaWindow : Window
{
    public static readonly StyledProperty<NotificationHost?> NotificationContentProperty =
        AvaloniaProperty.Register<MolaWindow, NotificationHost?>(nameof(NotificationContent));

    public NotificationHost? NotificationContent
    {
        get => GetValue(NotificationContentProperty);
        set => SetValue(NotificationContentProperty, value);
    }

    /// <summary>
    /// Whether in-app notification banners can be layered over this window.
    /// Windows whose client area is a native child HWND (such as WebView2)
    /// return false so notifications stay visible on the main window instead
    /// of being hidden behind the native surface.
    /// </summary>
    public virtual bool SupportsNotificationOverlay => true;

    private const double HighDensityRenderScaling = 2d;
    private const uint WmNcCalcSize = 0x0083;
    private const uint WmNcPaint = 0x0085;
    private const uint WmNcActivate = 0x0086;
    private const int SmCxSizeFrame = 32;
    private const int SmCySizeFrame = 33;
    private const int SmCxPaddedBorder = 92;
    private const uint WsCaption = 0x00C00000;
    private const uint WsSysMenu = 0x00080000;

    /// <summary>
    /// Windows 11 (build 22000) is where DWM gained the rounded frame renderer that
    /// draws a window's border and drop shadow even when its non-client area is gone.
    /// </summary>
    private static readonly bool HasDwmFrameRenderer =
        OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);

    /// <summary>
    /// Raised whenever any MolaGPT window comes to the front.
    ///
    /// Coming back to the app does not necessarily activate the main window —
    /// Windows restores whichever window was last in front, which is often
    /// Settings. Anything that needs to know "the user is back" has to watch
    /// all of them, and every window in the app derives from this type.
    /// </summary>
    public static event EventHandler? AnyWindowActivated;

    static MolaWindow()
    {
        // White text on the dusty-rose primary fill picks up yellow-green/magenta ClearType
        // fringes and gamma-bloats under Hinting=None. Grayscale + Light hinting keeps every
        // primary button crisp without tinting below 2x.
        TemplatedControl.TemplateAppliedEvent.AddClassHandler<Button>((button, _) =>
            ApplyPrimaryTextRasterization(button, TopLevel.GetTopLevel(button)?.RenderScaling ?? 1d));
    }

    private static void ApplyPrimaryTextRasterization(Button button, double renderScaling)
    {
        if (!button.Classes.Contains("primary") && !button.Classes.Contains("pillprimary")) return;
        TextOptions.SetTextRenderingMode(button, TextRenderingMode.Antialias);
        TextOptions.SetTextHintingMode(button, renderScaling >= HighDensityRenderScaling
            ? TextHintingMode.None
            : TextHintingMode.Light);
    }

    public MolaWindow()
    {
        Classes.Add("molawindow");
        Activated += (_, _) => AnyWindowActivated?.Invoke(this, EventArgs.Empty);
        ApplyTextRasterization(this);
        ScalingChanged += HandleScalingChanged;
        WindowDecorations = WindowDecorations.BorderOnly;
        ExtendClientAreaToDecorationsHint = true;
        TransparencyLevelHint = [WindowTransparencyLevel.None];

        Win32Properties.AddWindowStylesCallback(this, PreserveNativeTransitionStyles);
        Win32Properties.AddWndProcHookCallback(this, HandleWindowMessage);
        Win32Properties.SetWindowCornerPreference(this, Win32Properties.WindowCornerPreference.Round);
    }

    // Hinting stays off across densities so curves and diagonals render smoothly
    // rather than snapping into hard 1px strokes. Below 2x, ClearType subpixel
    // antialiasing plus DirectWrite's Adobe CFF stem darkening keep Regular weight
    // solid without fattening it; at 2x and above, grayscale and unaligned
    // baselines render the raw outlines directly.
    internal static (TextRenderingMode Rendering, TextHintingMode Hinting, BaselinePixelAlignment Baseline)
        SelectTextRasterization(double renderScaling)
        => renderScaling >= HighDensityRenderScaling
            ? (TextRenderingMode.Antialias, TextHintingMode.None, BaselinePixelAlignment.Unaligned)
            : (TextRenderingMode.SubpixelAntialias, TextHintingMode.None, BaselinePixelAlignment.Aligned);

    private void HandleScalingChanged(object? sender, EventArgs e)
    {
        ApplyTextRasterization(this);
        foreach (var button in this.GetVisualDescendants().OfType<Button>())
            ApplyPrimaryTextRasterization(button, RenderScaling);
    }

    internal static void ApplyTextRasterization(Window window)
        => ApplyTextRasterization(window, window.RenderScaling);

    private static void ApplyTextRasterization(Window window, double renderScaling)
    {
        var options = SelectTextRasterization(renderScaling);
        TextOptions.SetTextRenderingMode(window, options.Rendering);
        TextOptions.SetTextHintingMode(window, options.Hinting);
        TextOptions.SetBaselinePixelAlignment(window, options.Baseline);
    }

    private static (uint style, uint exStyle) PreserveNativeTransitionStyles(uint style, uint exStyle)
        => (style | WsCaption | WsSysMenu, exStyle);

    internal event Action<uint, IntPtr>? NativeMessageReceived;

    private IntPtr HandleWindowMessage(
        IntPtr hwnd,
        uint message,
        IntPtr wParam,
        IntPtr lParam,
        ref bool handled)
    {
        NativeMessageReceived?.Invoke(message, wParam);

        // Windows 10 has no DWM frame renderer of its own: the border and the drop
        // shadow are whatever DefWindowProc paints in response to WM_NCPAINT, and the
        // focused/unfocused shadow depth comes from WM_NCACTIVATE. Avalonia swallows
        // both whenever decorations aren't Full (WindowImpl.HasFullDecorations), which
        // leaves the window completely flat there — no shadow, no 1px border.
        //
        // Windows 11 draws the frame itself (the rounded-corner path, which is the only
        // reason the window has a shadow today), so nothing about it changes here.
        if (!HasDwmFrameRenderer && (message == WmNcPaint || message == WmNcActivate))
        {
            handled = true;

            // WM_NCACTIVATE goes through with lParam = -1: that still lets DefWindowProc
            // flip the frame's active state — which is what deepens the shadow on focus —
            // while telling it not to repaint the border region itself. Repainting it is
            // what leaves a stray caption bar over the client area on Windows 10.
            var forward = message == WmNcActivate ? new IntPtr(-1) : lParam;
            return DefWindowProc(hwnd, message, wParam, forward);
        }

        if (message != WmNcCalcSize || wParam == IntPtr.Zero)
            return IntPtr.Zero;

        if (IsZoomed(hwnd))
        {
            var dpi = GetDpiForWindow(hwnd);
            var frameX = GetSystemMetricsForDpi(SmCxSizeFrame, dpi)
                         + GetSystemMetricsForDpi(SmCxPaddedBorder, dpi);
            var frameY = GetSystemMetricsForDpi(SmCySizeFrame, dpi)
                         + GetSystemMetricsForDpi(SmCxPaddedBorder, dpi);
            var parameters = Marshal.PtrToStructure<NcCalcSizeParams>(lParam);
            parameters.NewClientRect.Left += frameX;
            parameters.NewClientRect.Top += frameY;
            parameters.NewClientRect.Right -= frameX;
            parameters.NewClientRect.Bottom -= frameY;
            Marshal.StructureToPtr(parameters, lParam, false);
        }

        handled = true;
        return IntPtr.Zero;
    }

    [DllImport("user32.dll", EntryPoint = "DefWindowProcW")]
    private static extern IntPtr DefWindowProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsZoomed(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int index, uint dpi);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NcCalcSizeParams
    {
        public NativeRect NewClientRect;
        public NativeRect OldWindowRect;
        public NativeRect OldClientRect;
        public IntPtr WindowPosition;
    }
}
