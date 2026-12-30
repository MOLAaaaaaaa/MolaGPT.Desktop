using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using MolaGPT.App.Infrastructure;
using MolaGPT.App.Views;
using MolaGPT.Core.Chat;
using MolaGPT.Core.Chat.Agents.Pi;
using MolaGPT.Core.Chat.Providers;
using MolaGPT.Core.Models;
using MolaGPT.Core.Net;
using MolaGPT.Core.Runtime;
using MolaGPT.ViewModels;
using MolaGPT.Desktop.Services;
using static MolaGPT.App.Selection.SelectionNative;
using Point = MolaGPT.App.Selection.SelectionNative.Point;
using Rect = MolaGPT.App.Selection.SelectionNative.Rect;

namespace MolaGPT.App.Selection;

internal enum SelectionPopupCorner { BottomRight, BottomLeft, TopRight, TopLeft }

internal sealed class SelectionAssistantService : IDisposable
{
    private sealed record Options(bool HotkeyOnly, bool Fullscreen, bool Clipboard, bool GameMode,
        SelectionPopupCorner PopupCorner, string? HotkeyAction, HashSet<string> Excluded, HashSet<string> Games);
    /// <summary>A request to read the selection. <see cref="Action"/> runs straight away once the
    /// text is read (a hotkey set to an action, or a toolbar action on a deferred selection);
    /// without it the toolbar is shown.</summary>
    private sealed record Capture(Point Point, nint Window, bool Explicit, bool OverText, string? Action, long Version, long Time);
    /// <summary>划选松手后工具栏至少等这么久再出现；快捷键取词不等。</summary>
    private const int ToolbarDelayMs = 200;
    private readonly SettingsViewModel _settings;
    private readonly ProviderRegistry _providers;
    private readonly IHttpClientFactory _http;
    private readonly Window _mainWindow;
    private readonly IActivityTracker _activity;
    private GlobalSelectionHook? _hook;
    private AutoResetEvent? _signal;
    private Capture? _pending;
    private readonly object _signalGate = new();
    private long _version;
    private long _toolbarVersion;
    private Action? _undo;
    private volatile bool _toolbarVisible;
    private volatile bool _gameForeground;
    private volatile Options _options = new(false, true, true, false, SelectionPopupCorner.BottomRight, null, [], []);
    private SelectionToolbarWindow? _toolbar;
    private SelectionResultWindow? _result;
    private SelectionResultWindow? _gameHiddenResult;
    private SelectionText? _selection;
    /// <summary>The selection the answer window was opened for: where 「替换原文」 writes.</summary>
    private SelectionText? _resultSelection;
    private IDisposable? _toolbarCleanup;
    private IDisposable? _resultLease;
    private IDisposable? _resumeTimer;
    private bool _disposed;

    public SelectionAssistantService(SettingsViewModel settings, ProviderRegistry providers,
        IHttpClientFactory http, Window mainWindow, IActivityTracker? activity = null)
    {
        _settings = settings; _providers = providers; _http = http; _mainWindow = mainWindow;
        _activity = activity ?? NullActivityTracker.Instance;
        settings.PropertyChanged += SettingsChanged;
        ApplySettings();
    }

    private void SettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SettingsViewModel.SelectionEnabled)
            or nameof(SettingsViewModel.SelectionHotkeyOnly) or nameof(SettingsViewModel.SelectionHotkeyKey)
            or nameof(SettingsViewModel.SelectionHotkeyModifiers)) ApplySettings();
        else if (e.PropertyName is nameof(SettingsViewModel.SelectionExcludedApps)
            or nameof(SettingsViewModel.SelectionGameMode) or nameof(SettingsViewModel.SelectionGameProcesses)
            or nameof(SettingsViewModel.SelectionPauseFullscreen) or nameof(SettingsViewModel.SelectionClipboardFallback)
            or nameof(SettingsViewModel.SelectionPopupPosition) or nameof(SettingsViewModel.SelectionHotkeyAction))
        { UpdateOptions(); Dismiss(); _hook?.RefreshForeground(); }
        else if (e.PropertyName is nameof(SettingsViewModel.SelectionPausedUntil)) ApplyPause();
    }

    private void UpdateOptions() => _options = new(_settings.SelectionHotkeyOnly, _settings.SelectionPauseFullscreen,
        _settings.SelectionClipboardFallback, _settings.SelectionGameMode,
        ParsePopupCorner(_settings.SelectionPopupPosition),
        ParseHotkeyAction(_settings.SelectionHotkeyAction),
        _settings.SelectionExcludedApps.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(x => Path.GetFileNameWithoutExtension(x.Trim())).ToHashSet(StringComparer.OrdinalIgnoreCase),
        _settings.SelectionGameProcesses.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(x => Path.GetFileNameWithoutExtension(x.Trim())).ToHashSet(StringComparer.OrdinalIgnoreCase));

    private static SelectionPopupCorner ParsePopupCorner(string value) => value switch
    {
        SettingsViewModel.SelectionPopupPositionBottomLeft => SelectionPopupCorner.BottomLeft,
        SettingsViewModel.SelectionPopupPositionTopRight => SelectionPopupCorner.TopRight,
        SettingsViewModel.SelectionPopupPositionTopLeft => SelectionPopupCorner.TopLeft,
        _ => SelectionPopupCorner.BottomRight
    };

    private static string? ParseHotkeyAction(string value) => value switch
    {
        SettingsViewModel.SelectionHotkeyActionTranslate => "翻译",
        SettingsViewModel.SelectionHotkeyActionExplain => "解释",
        SettingsViewModel.SelectionHotkeyActionAsk => "问 AI",
        _ => null
    };

    private bool Paused => _settings.SelectionPausedUntil is { } until && until > DateTimeOffset.Now;

    private bool IsGameForeground(nint hwnd)
    {
        var options = _options;
        if (!options.GameMode || hwnd == 0 || IsOwn(hwnd)) return false;
        try
        {
            GetWindowThreadProcessId(hwnd, out var pid);
            using var process = Process.GetProcessById((int)pid);
            return options.Games.Contains(process.ProcessName);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        { return false; }
    }

    private void ApplySettings()
    {
        Stop();
        UpdateOptions();
        _settings.SelectionHotkeyStatus = null;
        if (_disposed || !_settings.SelectionEnabled) return;
        var signal = new AutoResetEvent(false);
        _signal = signal;
        var clipboardOwner = _mainWindow.TryGetPlatformHandle()?.Handle ?? 0;
        var hook = new GlobalSelectionHook(_options.HotkeyOnly || Paused, (uint)_settings.SelectionHotkeyModifiers,
            (uint)_settings.SelectionHotkeyKey,
            (point, hwnd, explicitTrigger, overText) =>
            {
                if (_signal == signal) QueueCapture(point, hwnd, explicitTrigger, overText, explicitTrigger ? _options.HotkeyAction : null);
            },
            () => { if (_signal == signal) InvalidateCapture(); },
            () => { if (_signal == signal) Dismiss(); },
            result => { if (_signal == signal) Dispatcher.UIThread.Post(() => CloseOnOutsidePress(result)); },
            IsGameForeground,
            game => { if (_signal == signal) SetGameForeground(game); },
            status => Dispatcher.UIThread.Post(() => { if (_signal == signal) _settings.SelectionHotkeyStatus = status; }));
        _hook = hook;
        var worker = new Thread(() => RunWorker(signal, hook, clipboardOwner)) { IsBackground = true, Name = "Selection UIA" };
        worker.SetApartmentState(ApartmentState.MTA);
        worker.Start();
        ApplyPause();
    }

    /// <summary>A pause stops automatic popups only; the hotkey keeps working.</summary>
    private void ApplyPause()
    {
        _resumeTimer?.Dispose();
        _resumeTimer = null;
        var paused = Paused;
        _hook?.SetHotkeyOnly(_options.HotkeyOnly || paused);
        if (paused)
        {
            HideToolbar();
            _resumeTimer = DispatcherTimer.RunOnce(() => _settings.SelectionPausedUntil = null,
                _settings.SelectionPausedUntil!.Value - DateTimeOffset.Now);
        }
        else if (_settings.SelectionPausedUntil is not null) _settings.SelectionPausedUntil = null;
    }

    private void SetGameForeground(bool game)
    {
        _gameForeground = game;
        Dispatcher.UIThread.Post(() =>
        {
            if (_gameForeground != game) return;
            if (game)
            {
                HideToolbar();
                if (_result is { IsVisible: true } result)
                {
                    if (!result.IsPinned) { result.Close(); return; }
                    _gameHiddenResult = result;
                    result.Hide();
                    ReleaseResultLease();
                }
            }
            else if (_gameHiddenResult is { } result)
            {
                _gameHiddenResult = null;
                if (_result != result) return;
                var activated = result.ShowActivated;
                result.ShowActivated = false;
                result.Show();
                AcquireResultLease();
                result.ShowActivated = activated;
            }
        });
    }

    private void QueueCapture(Point point, nint hwnd, bool explicitTrigger, bool overText, string? action)
    {
        if (hwnd == 0 || IsOwn(hwnd)) return;
        var version = Interlocked.Increment(ref _version);
        Interlocked.Exchange(ref _pending, new(point, hwnd, explicitTrigger, overText, action, version, Environment.TickCount64));
        lock (_signalGate) _signal?.Set();
    }

    private void RunWorker(AutoResetEvent signal, GlobalSelectionHook hook, nint clipboardOwner)
    {
        UiaSelectionReader? reader = null;
        var initialized = false;
        try
        {
            Marshal.ThrowExceptionForHR(CoInitializeEx(0, 0));
            initialized = true;
            while (_signal == signal)
            {
                signal.WaitOne();
                if (_signal != signal) break;
                var request = Interlocked.Exchange(ref _pending, null);
                if (request is null) continue;
                var deadline = Environment.TickCount64 + (request.Explicit ? 1100 : 450);
                bool Relevant() => _signal == signal && Volatile.Read(ref _version) == request.Version
                    && GetForegroundWindow() == request.Window;
                bool Current() => Relevant() && Environment.TickCount64 <= deadline;
                if (!Current()) continue;
                var options = _options;
                if (!request.Explicit && options.Fullscreen && IsFullscreen(request.Window)) continue;
                using var captureLease = request.Explicit ? _activity.Acquire("selection-capture") : null;
                try
                {
                    GetWindowThreadProcessId(request.Window, out var pid);
                    using var process = Process.GetProcessById((int)pid);
                    var app = process.ProcessName;
                    if (options.GameMode && options.Games.Contains(app)) continue;
                    // Explicit hotkeys may read excluded applications, but never automatically.
                    if (!request.Explicit && options.Excluded.Contains(app)) continue;
                    // Non-text gestures in system lists are usually row selection or drag-and-drop.
                    if (!request.Explicit && !request.OverText && app is "Taskmgr" or "explorer") continue;
                    var started = Environment.TickCount64;
                    // Mouse-up precedes selection updates in some providers. Hotkeys must release modifiers before copy.
                    Thread.Sleep(45);
                    while (request.Explicit && Current() && (GetAsyncKeyState(0x11) < 0 || GetAsyncKeyState(0x12) < 0
                        || GetAsyncKeyState(0x10) < 0 || GetAsyncKeyState(0x5B) < 0 || GetAsyncKeyState(0x5C) < 0)) Thread.Sleep(10);
                    if (!Current()) continue;
                    reader ??= new UiaSelectionReader();
                    var text = reader.Read(request.Window, request.Point, Current, out var kind);
                    var clipboard = "-";
                    var unread = "没有读到选中的文字。";
                    if (text is null && kind == SelectionReadKind.NoTextPattern && options.Clipboard && Current())
                    {
                        if (request.Explicit)
                        {
                            var copied = ClipboardSelectionReader.Read(request.Window, clipboardOwner, Current, () => hook.CopyEpoch, out var rich);
                            clipboard = copied is not null ? "ok" : rich ? "rich" : "miss";
                            if (copied is not null) text = new(copied, request.Point);
                            // Copying would replace them, and only text could be put back.
                            else if (rich) unread = "剪贴板里有纯文字以外的内容，为免覆盖，没有复制选中的文字。";
                        }
                        else if (request.OverText)
                        {
                            // Only a copy can read this source. Offer the toolbar anyway and copy
                            // once an action is chosen, never on the selection gesture itself.
                            text = new("", request.Point);
                            clipboard = "deferred";
                        }
                    }
                    DiagnosticLog.Write("selection", $"capture app={app} trigger={(request.Explicit ? "explicit" : "auto")} " +
                        $"uia={kind} clipboard={clipboard} {Environment.TickCount64 - started}ms");
                    if (!Relevant()) continue;
                    if (text is null && !Current())
                    {
                        if (request.Explicit) Dispatcher.UIThread.Post(() =>
                        {
                            if (Relevant()) ShowUnread(request.Point, "读取选区超时。");
                        });
                        continue;
                    }
                    var result = text is null ? null : text with
                    {
                        Window = request.Window, ProcessId = pid, ProcessName = app, Explicit = request.Explicit
                    };
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!Relevant()) return;
                        if (result is null)
                        {
                            if (request.Explicit) ShowUnread(request.Point, unread);
                        }
                        else if (request.Action is { } action) RunAction(action, result);
                        else
                        {
                            var wait = request.Explicit ? 0 : request.Time + ToolbarDelayMs - Environment.TickCount64;
                            if (wait <= 0) ShowToolbar(result);
                            else DispatcherTimer.RunOnce(() => { if (Relevant()) ShowToolbar(result); }, TimeSpan.FromMilliseconds(wait));
                        }
                    });
                }
                catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException)
                {
                    DiagnosticLog.Write("selection", $"取词失败：{ex.GetType().Name} 0x{ex.HResult:X8}");
                    if (request.Explicit && Relevant()) Dispatcher.UIThread.Post(() =>
                    {
                        if (Relevant()) ShowUnread(request.Point,
                            ex is InvalidOperationException ? ex.Message : "无法读取此应用的选区。");
                    });
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not AccessViolationException)
        {
            DiagnosticLog.Write("selection", $"取词线程已停止：{ex.GetType().Name} 0x{ex.HResult:X8}\n{ex.StackTrace}");
            Dispatcher.UIThread.Post(() =>
            {
                if (_hook != hook) return;
                HideToolbar();
                _settings.SelectionHotkeyStatus = "取词服务已停止，请关闭后重新启用划词助手。";
            });
        }
        finally
        {
            reader?.Dispose();
            if (initialized) CoUninitialize();
            var stopHook = false;
            lock (_signalGate)
            {
                if (_signal == signal) { _signal = null; stopHook = true; }
                signal.Dispose();
            }
            if (stopHook) hook.Dispose();
        }
    }

    private void ShowToolbar(SelectionText selection)
    {
        _selection = selection;
        Interlocked.Increment(ref _toolbarVersion);
        if (_toolbar is null)
        {
            _toolbar = new SelectionToolbarWindow();
            _toolbar.ActionRequested += OnToolbarAction;
        }
        _toolbar.ShowActions();
        PresentToolbar(_toolbar, selection);
    }

    private void PresentToolbar(SelectionToolbarWindow toolbar, SelectionText selection)
    {
        PlaceToolbar(toolbar, selection);
        _toolbarCleanup?.Dispose();
        _toolbarCleanup = null;
        toolbar.Show();
        _toolbarVisible = true;
        _hook?.SetToolbarVisible(true);
    }

    /// <summary>Says what an option just did where it was clicked, with a way back. A banner
    /// would wait in the queue until MolaGPT is in front again.</summary>
    private void ShowDone(SelectionText selection, string result, Action undo)
    {
        if (_toolbar is not { } toolbar) return;
        _undo = undo;
        var version = Interlocked.Increment(ref _toolbarVersion);
        toolbar.ShowDone(_settings.SelectionHasHotkeyError ? result
            : $"{result}，按 {_settings.SelectionHotkeyLabel} 仍可使用");
        PresentToolbar(toolbar, selection);
        DispatcherTimer.RunOnce(() =>
        {
            if (Volatile.Read(ref _toolbarVersion) == version) HideToolbar();
        }, TimeSpan.FromSeconds(6));
    }

    private void OnToolbarAction(string action)
    {
        var selection = _selection;
        if (selection is { Explicit: false } && _toolbar is { } toolbar && action is "选项" or "返回")
        {
            // The hotkey works in every application, so these options only exist for automatic popups.
            if (action == "选项") toolbar.ShowOptions(AppLabel(selection));
            else toolbar.ShowActions();
            PlaceToolbar(toolbar, selection);
            return;
        }
        HideToolbar();
        switch (action)
        {
            case "选项" or "设置":
                OpenSelectionSettings();
                return;
            case "排除应用":
                if (selection is not null) ExcludeApp(selection);
                return;
            case "暂停":
                var until = DateTimeOffset.Now.AddHours(1);
                _settings.SelectionPausedUntil = until;
                if (selection is not null)
                    ShowDone(selection, $"{until:HH:mm} 前不再自动弹出", () => _settings.SelectionPausedUntil = null);
                return;
            case "撤销":
                var undo = _undo;
                _undo = null;
                undo?.Invoke();
                if (selection is not null) ShowToolbar(selection);
                return;
        }
        if (selection is null) return;
        if (!selection.Deferred) RunAction(action, selection);
        // The toolbar never takes focus, so the source still holds the selection to copy.
        else if (action != "复制") QueueCapture(selection.Anchor, selection.Window, true, false, action);
        else if (!ClipboardSelectionReader.SendCopy()) ShowUnread(selection.Anchor, "复制失败，请重试。");
    }

    /// <summary>The name the application shows for itself, such as "Microsoft Word"; its process
    /// name when that cannot be read (an elevated process, or one that has exited).</summary>
    private static string AppLabel(SelectionText selection)
    {
        try
        {
            using var process = Process.GetProcessById((int)selection.ProcessId);
            var description = process.MainModule?.FileVersionInfo.FileDescription;
            if (!string.IsNullOrWhiteSpace(description)) return description.Trim();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception) { }
        return selection.ProcessName;
    }

    private void ExcludeApp(SelectionText selection)
    {
        var processName = selection.ProcessName;
        if (processName.Length == 0) return;
        var list = _settings.SelectionExcludedApps;
        if (list.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Any(x => string.Equals(Path.GetFileNameWithoutExtension(x.Trim()), processName, StringComparison.OrdinalIgnoreCase)))
            return;
        var entry = processName + ".exe";
        _settings.SelectionExcludedApps = string.IsNullOrWhiteSpace(list) ? entry : list.TrimEnd() + "\n" + entry;
        ShowDone(selection, $"{AppLabel(selection)} 中不再自动弹出", () => _settings.SelectionExcludedApps = list);
    }

    private IReadOnlyList<SelectionModelChoice> BuildModelChoices(out SelectionModelChoice? selected)
    {
        var list = new List<SelectionModelChoice>();
        foreach (var provider in _providers.Providers.OfType<PiWorkProvider>())
            foreach (var model in provider.Models)
                list.Add(new(provider.Id, model.Id, model.DisplayName, provider.DisplayName, model));
        var chosen = _settings.SelectedSelectionModel;
        selected = chosen is { ProviderId: { } p, ModelId: { } m }
            ? list.FirstOrDefault(x => x.ProviderId == p && x.ModelId == m)
            : null;
        return list;
    }

    private void OpenSelectionSettings()
    {
        if (_mainWindow is MainWindow mw) mw.OpenSelectionSettings();
    }

    private string Language => string.IsNullOrWhiteSpace(_settings.SelectionLanguage) ? "简体中文" : _settings.SelectionLanguage.Trim();

    private async void RunAction(string action, SelectionText selection)
    {
        HideToolbar();
        if (action == "复制")
        {
            try { if (_toolbar?.Clipboard is { } clipboard) await clipboard.SetTextAsync(selection.Text); }
            catch (Exception ex)
            {
                DiagnosticLog.Write("selection", $"复制失败：{ex.GetType().Name} 0x{ex.HResult:X8}");
                ShowUnread(selection.Anchor, "复制失败，请重试。");
            }
            return;
        }
        if (_result is { IsPinned: true, IsVisible: true } pinnedWindow)
        {
            _resultSelection = selection;
            pinnedWindow.LoadSelection(selection.Text, action, Language, selection.Editable);
            pinnedWindow.Activate();
            return;
        }
        var window = OpenResult(selection, action);
        window.CanReplace = selection.Editable;
        var bounds = selection.Bounds ?? new Rect
        {
            Left = selection.Anchor.X, Top = selection.Anchor.Y, Right = selection.Anchor.X, Bottom = selection.Anchor.Y
        };
        window.PlaceNear(new PixelRect(bounds.Left, bounds.Top, bounds.Right - bounds.Left, bounds.Bottom - bounds.Top),
            new PixelPoint(selection.Anchor.X, selection.Anchor.Y));
        window.Show();
        AcquireResultLease();
    }

    /// <summary>Nothing could be read: an empty question window that says why, rather than a dead end.</summary>
    private void ShowUnread(Point point, string reason)
    {
        HideToolbar();
        if (_result is { IsVisible: true, IsPinned: true } pinned) { pinned.Activate(); return; }
        var window = OpenResult(new SelectionText("", point), "问 AI");
        window.ShowNotice(reason);
        window.PlaceNear(new PixelRect(point.X, point.Y, 0, 0), new PixelPoint(point.X, point.Y));
        window.Show();
        AcquireResultLease();
    }

    private SelectionResultWindow OpenResult(SelectionText selection, string action)
    {
        _result?.Close();
        _resultSelection = selection;
        var models = BuildModelChoices(out var selectedModel);
        var window = new SelectionResultWindow(selection.Text, action, Language, models, selectedModel, async (messages, reqOptions, onDelta, ct) =>
        {
            using var streamLease = _activity.Acquire("selection-stream");
            var providerId = reqOptions.ProviderId ?? _settings.SelectedSelectionModel?.ProviderId;
            var modelId = reqOptions.ModelId ?? _settings.SelectedSelectionModel?.ModelId;
            var found = providerId is not null && modelId is not null ? _providers.FindModel(providerId, modelId) : null;
            if (found is null || found.Value.Provider is not IOneShotTarget targetProvider
                || targetProvider.DescribeOneShot(found.Value.Model.Id) is not { } target)
                throw new InvalidOperationException("请在下方选择模型，或在设置 → 划词助手中配置可用模型。");
            if (messages.Sum(x => x.AsText().Length) > 48000)
                throw new InvalidOperationException("本次问答内容较长，可以在 MolaGPT 中继续。");
            var clientName = MolaGptProviderIds.IsMolaGptAccount(found.Value.Provider.Id) ? HttpClientNames.MolaGpt : HttpClientNames.Byok;
            using var http = _http.CreateClient(clientName);
            var model = found.Value.Model;
            return await new OneShotCompletionClient(http).CompleteStreamAsync(
                target,
                model,
                messages,
                onDelta: onDelta,
                maxTokens: 4096,
                useThinking: reqOptions.UseThinking,
                reasoningEffort: reqOptions.ReasoningEffort,
                ct: ct);
        });
        _result = window;
        window.LanguageChanged += lang => _settings.SelectionLanguage = lang;
        window.ModelChanged += choice =>
        {
            _settings.RefreshSelectionModels();
            var match = _settings.SelectionModels.FirstOrDefault(x => x.ProviderId == choice.ProviderId && x.ModelId == choice.ModelId);
            if (match is not null) _settings.SelectedSelectionModel = match;
        };
        window.SettingsRequested += OpenSelectionSettings;
        window.ReplaceRequested += answer => Replace(window, answer);
        window.ContinueRequested += handoff =>
        {
            if (_mainWindow is not MainWindow main) return;
            main.ContinueSelection(handoff);
            window.Close();
        };
        window.Closed += (_, _) =>
        {
            if (_result != window) return;
            _resultSelection = null;
            ReleaseResultLease();
        };
        return window;
    }

    private void CloseOnOutsidePress(nint hwnd)
    {
        if (_result is { IsVisible: true, IsPinned: false, IsBusy: false } result
            && result.TryGetPlatformHandle()?.Handle == hwnd) result.Close();
    }

    /// <summary>「替换原文」: back to the source, and paste over the selection only if it is
    /// still the text that was read. Anything else leaves the answer on the clipboard.</summary>
    private void Replace(SelectionResultWindow window, string answer)
    {
        if (_resultSelection is not { WriteTarget: not null, Window: not 0 } selection)
        {
            window.ReplaceFinished("原文已不可用。");
            return;
        }
        var owner = _mainWindow.TryGetPlatformHandle()?.Handle ?? 0;
        // Allowed now, while the click on our window makes us the foreground process.
        SetForegroundWindow(selection.Window);
        var thread = new Thread(() =>
        {
            bool replaced;
            string message;
            try { replaced = WriteBack(selection, answer, owner, out message); }
            catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException)
            {
                DiagnosticLog.Write("selection", $"替换失败：{ex.GetType().Name} 0x{ex.HResult:X8}");
                replaced = false;
                message = "无法替换原文。";
            }
            Dispatcher.UIThread.Post(() =>
            {
                if (replaced && !window.IsPinned) window.Close();
                else window.ReplaceFinished(message);
            });
        }) { IsBackground = true, Name = "Selection write-back" };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
    }

    private static bool WriteBack(SelectionText selection, string answer, nint owner, out string message)
    {
        Marshal.ThrowExceptionForHR(CoInitializeEx(0, 0));
        try
        {
            if (!ClipboardSelectionReader.SetText(owner, answer, out var sequence))
            {
                message = "无法写入剪贴板。";
                return false;
            }
            var deadline = Environment.TickCount64 + 800;
            while (GetForegroundWindow() != selection.Window && Environment.TickCount64 < deadline) Thread.Sleep(15);
            var focus = GetForegroundFocus(selection.Window);
            if (focus == 0)
            {
                message = "没能切回原应用，结果已复制。";
                return false;
            }
            bool Current() => GetForegroundFocus(selection.Window) == focus && Environment.TickCount64 < deadline + 600;
            message = "原文选区已变化，结果已复制。";
            try
            {
                using var reader = new UiaSelectionReader();
                var now = reader.Read(selection.Window, selection.Anchor, Current, out _, focusedOnly: true);
                if (selection.WriteTarget is not { } original || now?.WriteTarget is not { } target
                    || now.Text != selection.Text || !original.FocusId.AsSpan().SequenceEqual(target.FocusId))
                    return false;
                original.Range.Compare(target.Range, out var sameRange);
                if (!sameRange || !Current()) return false;
            }
            catch (COMException) { return false; } // The original range or provider is gone.
            catch (InvalidOperationException) { return false; } // The current selection exceeds the read limit.
            if (ClipboardSelectionReader.SendPaste(selection.Window, focus, sequence))
            {
                message = "已替换原文。";
                return true;
            }
            message = GetClipboardSequenceNumber() == sequence ? "无法替换原文，结果已复制。" : "剪贴板已变化，无法替换原文。";
            return false;
        }
        finally { CoUninitialize(); }
    }

    private void PlaceToolbar(Window window, SelectionText selection)
    {
        var anchor = selection.Anchor;
        var screen = window.Screens.ScreenFromPoint(new PixelPoint(anchor.X, anchor.Y));
        if (screen is null) return;
        // A hidden window measures as zero, which put a toolbar meant to sit above the line
        // on top of it: measure what the window holds instead.
        var content = (Control)window.Content!;
        content.Measure(Size.Infinity);
        var width = (int)Math.Ceiling(content.DesiredSize.Width * screen.Scaling);
        var height = (int)Math.Ceiling(content.DesiredSize.Height * screen.Scaling);
        var area = screen.WorkingArea;
        var bounds = selection.Bounds ?? new Rect { Left = anchor.X, Top = anchor.Y, Right = anchor.X, Bottom = anchor.Y };
        var margin = (int)Math.Round(8 * screen.Scaling);
        var corner = _options.PopupCorner;
        var x = corner is SelectionPopupCorner.BottomLeft or SelectionPopupCorner.TopLeft
            ? bounds.Left
            : bounds.Right - width;
        var top = bounds.Top - height - margin;
        var bottom = bounds.Bottom + margin;
        var y = corner is SelectionPopupCorner.TopLeft or SelectionPopupCorner.TopRight
            ? (top >= area.Y ? top : bottom)
            : (bottom + height <= area.Bottom ? bottom : top);
        x = Math.Clamp(x, area.X, Math.Max(area.X, area.Right - width));
        y = Math.Clamp(y, area.Y, Math.Max(area.Y, area.Bottom - height));
        window.Position = new(x, y);
    }

    private void InvalidateCapture()
    {
        Interlocked.Exchange(ref _pending, null);
        Interlocked.Increment(ref _version);
    }

    private void Dismiss()
    {
        InvalidateCapture();
        if (!_toolbarVisible) return;
        var version = Volatile.Read(ref _toolbarVersion);
        Dispatcher.UIThread.Post(() =>
        {
            if (Volatile.Read(ref _toolbarVersion) == version) HideToolbar();
        });
    }

    private void Stop()
    {
        Interlocked.Increment(ref _version);
        lock (_signalGate)
        {
            var signal = Interlocked.Exchange(ref _signal, null);
            signal?.Set();
        }
        _hook?.Dispose(); _hook = null;
        Interlocked.Exchange(ref _pending, null);
        HideToolbar();
        _selection = null;
        _result?.Close(); _result = null;
        _resultSelection = null;
        ReleaseResultLease();
        _gameHiddenResult = null;
        _gameForeground = false;
    }

    public void Dispose()
    {
        _disposed = true;
        _settings.PropertyChanged -= SettingsChanged;
        _resumeTimer?.Dispose();
        Stop();
        _toolbarCleanup?.Dispose();
        _toolbar?.Close();
    }

    private void HideToolbar()
    {
        _toolbar?.Hide();
        _toolbarVisible = false;
        _hook?.SetToolbarVisible(false);
        if (_toolbar is null || _toolbarCleanup is not null || _disposed) return;
        _toolbarCleanup = DispatcherTimer.RunOnce(() =>
        {
            _toolbarCleanup = null;
            if (_toolbarVisible || _toolbar is null) return;
            _toolbar.Close();
            _toolbar = null;
        }, TimeSpan.FromMinutes(2));
    }

    private void AcquireResultLease()
    {
        _resultLease ??= _activity.Acquire("selection-result");
        _hook?.SetResultWindow(_result?.TryGetPlatformHandle()?.Handle ?? 0);
    }

    private void ReleaseResultLease()
    {
        Interlocked.Exchange(ref _resultLease, null)?.Dispose();
        _hook?.SetResultWindow(0);
    }
}
