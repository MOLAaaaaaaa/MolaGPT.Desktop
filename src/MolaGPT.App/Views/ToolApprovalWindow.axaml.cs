using Avalonia;
using Avalonia.Controls;
using Native = MolaGPT.App.Selection.SelectionNative;
using Avalonia.Input;

namespace MolaGPT.App.Views;

public partial class ToolApprovalWindow : MolaContentWindow
{
    public ToolApprovalWindow(string title)
    {
        InitializeComponent();
        Title = title;
        PART_Title.Text = title;

        PART_Close.Click += (_, _) => Close();
        KeyDown += OnKeyDown;
    }

    internal Task ShowComputerApprovalAsync(Window owner)
    {
        var foreground = Native.GetForegroundWindow();
        if (foreground == 0 || Native.GetWindowThreadProcessId(foreground, out var pid) == 0
            || pid == Environment.ProcessId)
            return ShowDialog(owner);

        ShowActivated = false;
        Topmost = true;
        Win32Properties.AddWindowStylesCallback(this, (style, ex) => (style, ex | 0x08000000)); // WS_EX_NOACTIVATE
        NonActivatingButtons.Attach(this);

        // A modal dialog reactivates its owner on close. Await the decision without activating either window.
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Closed += (_, _) => closed.TrySetResult();
        Show(owner);
        return closed.Task;
    }

    public void SetBody(Control body) => PART_Body.Content = body;

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        Close();
        e.Handled = true;
    }
}
