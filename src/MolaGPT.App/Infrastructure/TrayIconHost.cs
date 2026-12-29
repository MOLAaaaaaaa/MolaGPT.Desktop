using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using System.ComponentModel;
using System.Runtime.InteropServices;
using MolaGPT.App.Views;
using MolaGPT.ViewModels;

namespace MolaGPT.App.Infrastructure;

/// <summary>
/// System tray icon, ported from MolaGPT.Desktop/Services/TrayIconService.cs.
///
/// The WPF version drove WinForms' NotifyIcon, which is why that file was one of
/// the eight in Desktop/Services that could not move as-is. Avalonia has a
/// first-class <see cref="TrayIcon"/>, so the port is a straight swap and the
/// WinForms framework reference goes away with it.
///
/// Behaviour kept from the original: left-click restores the window, closing the
/// window hides to tray rather than exiting, and only the menu's 退出 actually
/// shuts the app down.
/// </summary>
internal sealed class TrayIconHost : IDisposable
{
    private readonly SettingsViewModel _settings;
    private readonly Action? _onWake;
    private readonly TrayIcon _icon = new();
    private readonly NativeMenu _menu = new();
    private readonly NativeMenuItem _selectionPause;
    private Window? _window;
    private bool _allowExit;
    private bool _closePromptOpen;
    private bool _disposed;

    public event EventHandler? SettingsRequested;
    public event EventHandler? UpdateCheckRequested;
    public event EventHandler? AboutRequested;

    static TrayIconHost()
    {
        // 托盘菜单装在 Avalonia 另开的无边框窗口里，低延迟交换链画不出透明圆角，
        // 所以圆角和描边交给 DWM。Windows 11 之前没有这个属性，菜单保持直角和自带描边。
        TemplatedControl.TemplateAppliedEvent.AddClassHandler<MenuFlyoutPresenter>((presenter, _) =>
        {
            if (presenter.Parent is not Window window) return;
            MolaWindow.ApplyTextRasterization(window);
            window.ScalingChanged -= HandleMenuScalingChanged;
            window.ScalingChanged += HandleMenuScalingChanged;
            presenter.ActualThemeVariantChanged -= HandleMenuThemeChanged;
            presenter.ActualThemeVariantChanged += HandleMenuThemeChanged;
            RoundMenuWindow(window, presenter);
        });
    }

    private static void HandleMenuScalingChanged(object? sender, EventArgs e)
    {
        if (sender is Window window) MolaWindow.ApplyTextRasterization(window);
    }

    private static void HandleMenuThemeChanged(object? sender, EventArgs e)
    {
        if (sender is MenuFlyoutPresenter { Parent: Window window } presenter)
            RoundMenuWindow(window, presenter);
    }

    private static void RoundMenuWindow(Window window, MenuFlyoutPresenter presenter)
    {
        var hwnd = window.TryGetPlatformHandle()!.Handle;
        var round = DwmWindowCornerRound;
        if (DwmSetWindowAttribute(hwnd, DwmWindowCornerPreference, ref round, sizeof(int)) != 0) return;

        var variant = presenter.ActualThemeVariant;
        var border = ((ISolidColorBrush)presenter.FindResource(variant, "Brush.Border")!).Color;
        if (border.A < 255 && presenter.FindResource(variant, "Brush.Bg.Elevated") is ISolidColorBrush surface)
        {
            var bg = surface.Color;
            var a = border.A / 255.0;
            border = Color.FromRgb(
                (byte)Math.Round(border.R * a + bg.R * (1 - a)),
                (byte)Math.Round(border.G * a + bg.G * (1 - a)),
                (byte)Math.Round(border.B * a + bg.B * (1 - a)));
        }
        var colorRef = border.R | border.G << 8 | border.B << 16;
        DwmSetWindowAttribute(hwnd, DwmBorderColor, ref colorRef, sizeof(int));
        presenter.BorderThickness = default;
    }

    private const int DwmWindowCornerPreference = 33;
    private const int DwmBorderColor = 34;
    private const int DwmWindowCornerRound = 2;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    public TrayIconHost(SettingsViewModel settings, Action? onWake = null)
    {
        _settings = settings;
        _onWake = onWake;
        _icon.ToolTipText = "MolaGPT";
        _icon.Icon = LoadIcon();
        _icon.Clicked += (_, _) => ShowWindow();

        _menu.Add(Item("打开 MolaGPT", ShowWindow));
        _selectionPause = Item("暂停划词 1 小时", () => _settings.SelectionPausedUntil =
            _settings.SelectionPausedUntil is null ? DateTimeOffset.Now.AddHours(1) : null);
        _menu.Add(_selectionPause);
        UpdateSelectionPause();
        _menu.Add(Item("设置", () =>
        {
            ShowWindow();
            SettingsRequested?.Invoke(this, EventArgs.Empty);
        }));
        _menu.Add(Item("检查更新", () =>
        {
            ShowWindow();
            UpdateCheckRequested?.Invoke(this, EventArgs.Empty);
        }));
        _menu.Add(Item("关于", () =>
        {
            ShowWindow();
            AboutRequested?.Invoke(this, EventArgs.Empty);
        }));
        _menu.Add(new NativeMenuItemSeparator());
        _menu.Add(Item("退出", Exit));
        _icon.Menu = _menu;
    }

    private static NativeMenuItem Item(string header, Action action)
    {
        var item = new NativeMenuItem(header);
        item.Click += (_, _) => action();
        return item;
    }

    public void Attach(Window window)
    {
        _window = window;
        window.Closing += OnClosing;
        _settings.PropertyChanged += OnSettingsChanged;
        UpdateVisibility();
    }

    private void UpdateSelectionPause()
    {
        _selectionPause.IsVisible = _settings.SelectionEnabled;
        _selectionPause.Header = _settings.SelectionPausedUntil is { } until
            ? $"恢复划词（暂停至 {until:HH:mm}）"
            : "暂停划词 1 小时";
    }

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SettingsViewModel.SelectionEnabled) or nameof(SettingsViewModel.SelectionPausedUntil))
            UpdateSelectionPause();
        if (e.PropertyName != nameof(SettingsViewModel.EnableTrayIcon)) return;
        UpdateVisibility();
        if (!_settings.EnableTrayIcon && _window?.IsVisible == false) ShowWindow();
    }

    private void UpdateVisibility() => _icon.IsVisible = _settings.EnableTrayIcon && !_allowExit;

    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_allowExit || _disposed) return;

        if (!_settings.EnableTrayIcon || _settings.TrayCloseBehavior == TrayCloseBehavior.Exit)
        {
            e.Cancel = true;
            Exit();
            return;
        }

        if (_settings.TrayCloseBehavior == TrayCloseBehavior.MinimizeToTray)
        {
            e.Cancel = true;
            _window?.Hide();
            return;
        }

        e.Cancel = true;
        if (_closePromptOpen || _window is null) return;

        _closePromptOpen = true;
        try
        {
            var choice = await new TrayClosePromptWindow().ShowDialog<TrayCloseBehavior?>(_window);
            if (choice is null) return;

            _settings.TrayCloseBehavior = choice.Value;
            if (choice == TrayCloseBehavior.MinimizeToTray) _window.Hide();
            else Exit();
        }
        finally
        {
            _closePromptOpen = false;
        }
    }

    private void ShowWindow()
    {
        _onWake?.Invoke();
        if (_window is null) return;
        if (!_window.IsVisible) _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    private void Exit()
    {
        _allowExit = true;
        _icon.IsVisible = false;
        if (Application.Current?.ApplicationLifetime
            is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.TryShutdown();
        }
    }

    private static WindowIcon? LoadIcon()
    {
        try
        {
            // The .ico ships as an Avalonia resource; AppContext.BaseDirectory
            // is not used here because the asset is embedded, not copied.
            using var stream = AssetLoader.Open(new Uri("avares://MolaGPT.Desktop/Assets/app.ico"));
            return new WindowIcon(stream);
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_window is not null) _window.Closing -= OnClosing;
        _settings.PropertyChanged -= OnSettingsChanged;
        _icon.IsVisible = false;
        _icon.Dispose();
    }
}
