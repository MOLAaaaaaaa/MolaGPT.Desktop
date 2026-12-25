using MolaGPT.App.Rendering;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;      // FindAncestorOfType

namespace MolaGPT.App.Views;

public partial class TitleBar : UserControl
{
    private readonly SlidingSegmentThumb _modeThumb;

    public TitleBar()
    {
        InitializeComponent();

        PART_ToggleTheme.Click += (_, _) => ThemeToggleRequested?.Invoke(this, EventArgs.Empty);
        PART_Minimize.Click += (_, _) => WithWindow(window => window.WindowState = WindowState.Minimized);
        PART_Maximize.Click += (_, _) => WithWindow(ToggleMaximize);
        // The tray host decides whether this means exit, hide or ask first.
        PART_Close.Click += (_, _) =>
        {
            if (CloseRequested is { } handler) handler(this, EventArgs.Empty);
            else WithWindow(w => w.Close());
        };

        PART_ModeChat.Click += (_, _) => ModeRequested?.Invoke(this, "chat");
        PART_ModeWork.Click += (_, _) => ModeRequested?.Invoke(this, "work");

        PART_Settings.Click += (_, _) => SettingsRequested?.Invoke(this, EventArgs.Empty);
        PART_About.Click += (_, _) => AboutRequested?.Invoke(this, EventArgs.Empty);
        PART_Login.Click += (_, _) => LoginRequested?.Invoke(this, EventArgs.Empty);
        PART_AgentStatus.Click += (_, _) => AgentStatusRequested?.Invoke(this, EventArgs.Empty);

        AddHandler(PointerPressedEvent, OnPointerPressed, handledEventsToo: false);

        _modeThumb = new SlidingSegmentThumb(PART_ModeThumb,
            () => PART_ModeChat.Classes.Contains("active") ? PART_ModeChat
                : PART_ModeWork.Classes.Contains("active") ? PART_ModeWork : null,
            PART_ModeChat, PART_ModeWork);

        // The glyph has to follow the window, not the button. Aero Snap, a drag
        // to the top edge, Win+Up and a double-click on the caption all change
        // WindowState without going through PART_Maximize, and updating it only
        // in the click handler left the icon lying about the current state.
        AttachedToVisualTree += (_, _) => TrackWindowState();
        DetachedFromVisualTree += (_, _) => UntrackWindowState();
    }

    private Window? _tracked;

    private void TrackWindowState()
    {
        UntrackWindowState();
        if (TopLevel.GetTopLevel(this) is not Window window) return;

        _tracked = window;
        _tracked.PropertyChanged += OnWindowPropertyChanged;
        SyncMaximizeGlyph(window.WindowState);
    }

    private void UntrackWindowState()
    {
        if (_tracked is null) return;
        _tracked.PropertyChanged -= OnWindowPropertyChanged;
        _tracked = null;
    }

    private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Window.WindowStateProperty && e.NewValue is WindowState state)
            SyncMaximizeGlyph(state);
    }

    private void SyncMaximizeGlyph(WindowState state)
    {
        var maximized = state == WindowState.Maximized;
        PART_MaximizeGlyph.Text = maximized ? "" : "";
        ToolTip.SetTip(PART_Maximize, maximized ? "还原" : "最大化");
    }

    /// <summary>Raised so the tray host can apply the configured close behavior.
    /// Unsubscribed, the button closes the window directly.</summary>
    public event EventHandler? CloseRequested;

    public event EventHandler<string>? ModeRequested;
    public event EventHandler? SettingsRequested;
    public event EventHandler? AboutRequested;
    public event EventHandler? LoginRequested;
    public event EventHandler? AgentStatusRequested;
    public event EventHandler? ThemeToggleRequested;

    /// <summary>
    /// Highlights the active segment. "Work" stays lit for BYOK too — the
    /// account-vs-own-key split is chosen in the model selector, not here, which
    /// is the same rule the WPF DataTriggers encoded.
    /// </summary>
    public void SetMode(bool chatActive, bool workActive)
    {
        PART_ModeChat.Classes.Set("active", chatActive);
        PART_ModeWork.Classes.Set("active", workActive);
        _modeThumb.Sync();
    }

    /// <summary>
    /// Account entry visibility. The switcher goes as a whole rather than
    /// losing its Chat half: a one-segment switch has nothing to switch to.
    /// 远程控制 stays: it keeps running while the account surfaces are hidden.
    /// </summary>
    public void SetAccountFeaturesVisible(bool visible)
    {
        PART_ModeSwitch.IsVisible = visible;
        PART_Login.IsVisible = visible;
    }

    public void SetSettingsNoticeVisible(bool visible) => PART_SettingsDot.IsVisible = visible;

    public void SetRemotePhoneConnected(bool connected)
    {
        PART_RemoteDot.IsVisible = connected;
        ToolTip.SetTip(PART_AgentStatus, connected ? "远程控制 · 设备已连接" : "远程控制");
    }

    public void SetAccountState(bool loggedIn, string? username)
    {
        var tip = loggedIn
            ? $"账户：{(string.IsNullOrWhiteSpace(username) ? "MolaGPT 用户" : username)}"
            : "登录 / 账户";
        ToolTip.SetTip(PART_Login, tip);
    }

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        // A press that lands on a control must not also drag the window.
        if (e.Source is not Control source) return;
        if (source.FindAncestorOfType<Button>(includeSelf: true) is not null) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        if (e.ClickCount == 2)
        {
            WithWindow(ToggleMaximize);
            e.Handled = true;
            return;
        }

        WithWindow(w => w.BeginMoveDrag(e));
    }

    private void ToggleMaximize(Window window) =>
        window.WindowState = window.WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;

    private void WithWindow(Action<Window> action)
    {
        if (TopLevel.GetTopLevel(this) is Window window) action(window);
    }
}
