using System.Runtime.InteropServices;
using Avalonia.Controls;

namespace MolaGPT.App.Infrastructure;

/// <summary>
/// Workstation lock and sleep, read from the main window only: session notifications are
/// per HWND, so registering every window would deliver each event several times.
/// </summary>
internal static class SessionEvents
{
    private const uint WmWtsSessionChange = 0x02B1;
    private const uint WmPowerBroadcast = 0x0218;
    private const int WtsSessionLock = 0x7;
    private const int WtsSessionUnlock = 0x8;
    private const int PbtApmSuspend = 0x4;
    private const int NotifyForThisSession = 0;

    public static void Attach(Window window, Action<bool> lockChanged, Action suspending, Action resumed)
    {
        IntPtr Hook(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (message == WmWtsSessionChange)
            {
                var code = wParam.ToInt64();
                if (code == WtsSessionLock) lockChanged(true);
                else if (code == WtsSessionUnlock) lockChanged(false);
            }
            else if (message == WmPowerBroadcast && wParam.ToInt64() == PbtApmSuspend)
            {
                suspending();
            }
            else if (message == WmPowerBroadcast && wParam.ToInt64() == 0x12) // PBT_APMRESUMEAUTOMATIC
            {
                resumed();
            }
            return IntPtr.Zero;
        }

        Win32Properties.AddWndProcHookCallback(window, Hook);
        var registered = IntPtr.Zero;
        window.Opened += (_, _) =>
        {
            if (registered != IntPtr.Zero || window.TryGetPlatformHandle()?.Handle is not { } handle || handle == IntPtr.Zero) return;
            if (WTSRegisterSessionNotification(handle, NotifyForThisSession)) registered = handle;
        };
        window.Closed += (_, _) =>
        {
            if (registered == IntPtr.Zero) return;
            WTSUnRegisterSessionNotification(registered);
            registered = IntPtr.Zero;
        };
    }

    [DllImport("wtsapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSRegisterSessionNotification(IntPtr hwnd, int flags);

    [DllImport("wtsapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSUnRegisterSessionNotification(IntPtr hwnd);
}
