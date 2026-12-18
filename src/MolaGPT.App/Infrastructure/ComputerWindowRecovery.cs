using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using MolaGPT.Core.Chat.Tools.ComputerUse;

namespace MolaGPT.App.Infrastructure;

internal sealed class ComputerWindowRecovery(Func<uint, bool> hasNewUserInput)
{
    private const int ShowNoActivate = 4, Hide = 0, MinimizeNoActivate = 7;
    private const int Topmost = 0x8, ToolWindow = 0x80, NoActivate = 0x08000000, AppWindow = 0x40000, MinimizeBox = 0x20000;

    public RestoredWindow? Restore(string path, string name, ComputerUseTurn turn)
    {
        var target = Find(path, name);
        if (target is not { } t || turn.Ended.IsCancellationRequested || turn.Paused) return null;
        var hwnd = t.Window;
        var visible = IsWindowVisible(hwnd);
        if (visible && !IsIconic(hwnd)) return new(t.Pid, hwnd, "visible");
        var input = LastInput();
        var thread = GetWindowThreadProcessId(hwnd, out var owner);
        var title = Title(hwnd);
        if (thread == 0 || owner != t.Pid || title.Length == 0 || (!visible && !name.Equals(title, StringComparison.OrdinalIgnoreCase))) return null;

        // Invoking a tray icon lets the app activate itself asynchronously. Show the
        // existing window behind other windows without borrowing keyboard focus.
        if (turn.Ended.IsCancellationRequested || turn.Paused || !OwnedBy(hwnd, t.Pid)
            || input != LastInput() || IsWindowVisible(hwnd) != visible) return null;
        if (IsIconic(hwnd))
        {
            // Restoring a visible iconic window can reactivate its input queue even
            // with SW_SHOWNOACTIVATE. Queue both changes on the owner thread.
            if (visible && !ShowWindowAsync(hwnd, Hide)) return null;
            if (!ShowWindowAsync(hwnd, ShowNoActivate))
            {
                if (visible && OwnedBy(hwnd, t.Pid)) ShowWindowAsync(hwnd, MinimizeNoActivate);
                return null;
            }
        }
        const uint noSize = 0x1, noMove = 0x2, noActivate = 0x10, show = 0x40, asyncPos = 0x4000;
        if (!SetWindowPos(hwnd, 1 /* HWND_BOTTOM */, 0, 0, 0, 0,
                noSize | noMove | noActivate | show | asyncPos)) return null;

        // Do not hide a window the user may have taken over, or a recycled handle.
        turn.Ended.Register(() =>
        {
            if (input is not null && LastInput() is { } last && (last == input || !hasNewUserInput(last))
                && GetForegroundWindow() != hwnd
                && OwnedBy(hwnd, t.Pid) && IsWindowVisible(hwnd) && !IsIconic(hwnd)
                && GetWindowThreadProcessId(hwnd, out _) == thread && Title(hwnd) == title)
                ShowWindowAsync(hwnd, visible ? MinimizeNoActivate : Hide);
        });
        return new(t.Pid, hwnd, visible ? "minimized" : "shown");
    }

    private static (int Pid, nint Window)? Find(string path, string name)
    {
        var ids = new HashSet<int>();
        using var current = Process.GetCurrentProcess();
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(path)))
        {
            using (process)
            {
                try
                {
                    if (process.Id != current.Id && process.SessionId == current.SessionId
                        && string.Equals(path, process.MainModule?.FileName, StringComparison.OrdinalIgnoreCase))
                        ids.Add(process.Id);
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                {
                    // Exited or inaccessible processes are not candidates.
                }
            }
        }
        if (ids.Count == 0) return null;
        var candidates = new List<(int Pid, nint Window, bool Exact)>();
        if (!EnumWindows((hwnd, _) =>
        {
            GetWindowThreadProcessId(hwnd, out var pid);
            if (!ids.Contains(pid) || GetWindow(hwnd, 4) != 0 || !IsWindowEnabled(hwnd)) return true;
            var style = GetWindowLongW(hwnd, -16);
            var extended = GetWindowLongW(hwnd, -20);
            if ((extended & (ToolWindow | NoActivate | Topmost)) != 0
                || ((style & MinimizeBox) == 0 && (extended & AppWindow) == 0)
                || DwmGetWindowAttribute(hwnd, 14, out var cloaked, sizeof(int)) != 0 || cloaked != 0) return true;
            var title = Title(hwnd);
            if (title.Length == 0) return true;
            var exact = name.Equals(title, StringComparison.OrdinalIgnoreCase);
            // A hidden utility window can be the application's only HWND during startup.
            // Require a registered identity for hidden windows, even when there is just one.
            if (exact || IsWindowVisible(hwnd)) candidates.Add((pid, hwnd, exact));
            return true;
        }, 0)) return null;
        if (candidates.Any(c => c.Exact)) candidates.RemoveAll(c => !c.Exact);
        return candidates.Count == 1 ? (candidates[0].Pid, candidates[0].Window) : null;
    }

    internal static (long Window, string Title)? BlockingDialog(int pid, long window)
    {
        var owner = (nint)window;
        if (!OwnedBy(owner, pid) || IsWindowEnabled(owner)) return null;
        var dialog = GetWindow(owner, 6); // GW_ENABLEDPOPUP
        if (dialog == 0 || dialog == owner || !OwnedBy(dialog, pid) || !IsWindowVisible(dialog)
            || !IsWindowEnabled(dialog)) return null;
        return (dialog, Title(dialog));
    }

    private static string Title(nint hwnd)
    {
        var title = new StringBuilder(512);
        return GetWindowTextW(hwnd, title, title.Capacity) > 0 ? title.ToString() : string.Empty;
    }

    private static bool OwnedBy(nint hwnd, int pid) => GetWindowThreadProcessId(hwnd, out var owner) != 0 && owner == pid;

    private static uint? LastInput()
    {
        var input = new LastInputInfo { Size = 8 };
        return GetLastInputInfo(ref input) ? input.Tick : null;
    }

    [StructLayout(LayoutKind.Sequential)] private struct LastInputInfo { public uint Size, Tick; }
    private delegate bool EnumProc(nint hwnd, nint parameter);
    [DllImport("user32")] private static extern bool EnumWindows(EnumProc proc, nint parameter);
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(nint hwnd, out int pid);
    [DllImport("user32")] private static extern nint GetWindow(nint hwnd, int command);
    [DllImport("user32")] private static extern int GetWindowLongW(nint hwnd, int index);
    [DllImport("user32", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern int GetWindowTextW(nint hwnd, StringBuilder title, int length);
    [DllImport("user32")] private static extern bool IsWindowEnabled(nint hwnd);
    [DllImport("user32")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32")] private static extern nint GetForegroundWindow();
    [DllImport("user32")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32")] private static extern bool ShowWindowAsync(nint hwnd, int command);
    [DllImport("user32")] private static extern bool GetLastInputInfo(ref LastInputInfo input);
    [DllImport("dwmapi")] private static extern int DwmGetWindowAttribute(nint hwnd, int attr, out int value, int size);
}
