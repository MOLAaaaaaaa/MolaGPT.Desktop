using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Native = MolaGPT.App.Selection.SelectionNative;

namespace MolaGPT.App.Views;

// Avalonia sets native focus on mouse down even after MA_NOACTIVATE.
// Dispatch button clicks without passing the gesture to the window's focus handler.
internal sealed class NonActivatingButtons(Window window)
{
    private Button? _pressedButton;

    public static void Attach(Window window)
    {
        var buttons = new NonActivatingButtons(window);
        Win32Properties.AddWndProcHookCallback(window, buttons.OnMessage);
        window.PropertyChanged += (_, change) =>
        {
            if (change.Property != Visual.IsVisibleProperty || window.IsVisible) return;
            buttons.ClearPressed();
            if (window.TryGetPlatformHandle() is { } handle && Native.GetCapture() == handle.Handle)
                Native.ReleaseCapture();
        };
    }

    private nint OnMessage(nint hwnd, uint msg, nint wp, nint lp, ref bool handled)
    {
        if (msg == 0x21) // WM_MOUSEACTIVATE
        {
            handled = true;
            return 3; // MA_NOACTIVATE
        }
        if (msg is 0x0201 or 0x0203) // WM_LBUTTONDOWN / WM_LBUTTONDBLCLK
        {
            ClearPressed();
            _pressedButton = HitButton(lp);
            if (_pressedButton is not null)
            {
                _pressedButton.Classes.Add("pressed");
                Native.SetCapture(hwnd);
            }
            handled = true;
        }
        else if (msg == 0x0202) // WM_LBUTTONUP
        {
            var button = _pressedButton;
            ClearPressed();
            if (Native.GetCapture() == hwnd) Native.ReleaseCapture();
            handled = true;
            if (button is not null && button == HitButton(lp))
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
        else if (msg is 0x001F or 0x0215) // WM_CANCELMODE / WM_CAPTURECHANGED
        {
            ClearPressed();
        }
        return 0;
    }

    private Button? HitButton(nint coordinates)
    {
        var point = new Point((short)(long)coordinates / window.RenderScaling,
            (short)((long)coordinates >> 16) / window.RenderScaling);
        var button = window.InputHitTest(point) is Visual hit
            ? hit as Button ?? hit.FindAncestorOfType<Button>()
            : null;
        return button is { IsEffectivelyEnabled: true } ? button : null;
    }

    private void ClearPressed()
    {
        _pressedButton?.Classes.Remove("pressed");
        _pressedButton = null;
    }
}
