using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MolaGPT.Core.Chat.Tools.ComputerUse;
using MolaGPT.Desktop.Services;
using Native = MolaGPT.App.Selection.SelectionNative;
using Path = System.IO.Path;
using Rectangle = System.Drawing.Rectangle;
using ShapePath = Avalonia.Controls.Shapes.Path;

namespace MolaGPT.App.Views;

/// <summary>Persistent controls for active desktop turns, independent of the selected chat.</summary>
internal sealed class ComputerUseOverlay : IDisposable
{
    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x20;
    private const int WsExToolWindow = 0x80;
    private const int WsExLayered = 0x80000;
    private const int WsExNoActivate = 0x08000000;
    private const uint LwaAlpha = 0x2;
    private const int DwmwaExtendedFrameBounds = 9;
    private const int DwmwaCloaked = 14;
    private const int DwmwaBorderColor = 34;
    private const uint SpiGetClientAreaAnimation = 0x1042;
    private const uint MonitorDefaultToNearest = 2;
    private const double BreathPeriodMs = 6000d;
    private const int MoveJitterThresholdPx = 12;

    private static readonly Geometry PauseGeometry = Geometry.Parse("M3.5,2 L3.5,11 M9.5,2 L9.5,11");
    private static readonly Geometry PlayGeometry = Geometry.Parse("M3.5,2 L10.5,6.5 L3.5,11 Z");
    private static readonly Geometry StopGeometry = Geometry.Parse("M2.5,2.5 H9.5 V9.5 H2.5 Z");

    internal sealed record TargetSnapshot(
        bool HasTarget,
        bool Exists,
        bool Visible,
        bool Minimized,
        Rectangle Bounds);

    internal readonly record struct ForegroundProbeState(
        uint TickCount32,
        uint LastInputTick,
        bool HoldingInput,
        TargetSnapshot Target);

    private sealed class ForegroundBorrow(
        ComputerUseTurn turn,
        ComputerUseOperation op,
        nint targetHwnd,
        int targetPid,
        nint borrowedFromHwnd,
        long startedMs)
    {
        public ComputerUseTurn Turn { get; } = turn;
        public ComputerUseOperation LastOp { get; set; } = op;
        public nint TargetHwnd { get; } = targetHwnd;
        public int TargetPid { get; } = targetPid;
        public nint BorrowedFromHwnd { get; } = borrowedFromHwnd;
        public long StartedMs { get; set; } = startedMs;
        public CancellationTokenSource? RestoreCts { get; set; }
    }

    private readonly ComputerUseRuntime _runtime;
    private readonly Func<string, bool> _stop;
    private readonly List<ComputerUseOperation> _turns = [];
    private readonly Dictionary<ComputerUseTurn, (CancellationTokenRegistration Ended, CancellationTokenRegistration Disabled)> _cancelRegs = [];
    private readonly ComputerUseLayer _frame = new(), _pointer = new();
    private readonly DispatcherTimer _timer = new();
    private readonly DispatcherTimer _pointerTimer = new() { Interval = TimeSpan.FromMilliseconds(8) };
    private readonly record struct PointerFrame(int X, int Y, float Scale, long Click, nint Target, bool Dark, Rectangle Monitor);
    private PointerFrame _pointerFrame;
    private readonly Action _frameReady;
    private bool _waitingForFrame, _frameFallback;
    private long _frameRequested, _lastBeat;
    private readonly Native.HookProc _mouse;
    private readonly object _borrowLock = new();
    // Multiple turns can yield concurrently before taking the desktop lock.
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<ComputerUseOperation, TargetSnapshot> _verified = new();
    private nint _hook;
    private ComputerUseOperation? _running;
    private ComputerUseOperation? _last;
    private ComputerUseOperation? _yielding;
    private ComputerUseOperation? _previewing;
    private double _previewProgress;
    private string? _receiptText;
    private long _receiptUntilMs;
    private ForegroundBorrow? _borrow;
    private long _clicked, _finished, _breathOrigin;
    private bool _layerFailed, _barLayered, _barClickThrough, _animateBreath = true;
    private Native.Point? _screenPoint;
    private (int X, int Y)? _pointerOffset;
    private Native.Rect _lastWork;
    private float _lastScale = 1f;
    private string? _barLabelText;
    private string? _barColorKey;
    private ThemeVariant? _barThemeVariant;
    private bool? _barPausedState;
    private Window? _bar;
    private Border? _barRoot;
    private Border? _previewTrack;
    private readonly ScaleTransform _previewScale = new(0, 1);
    private Button? _pressedButton;
    // Own-input tracking & foreground yield verification (shared between runtime and UI threads).
    private long _ignoredInputTime = -1;
    private int _physicalInputDuringOp;
    private bool _hasPhysicalOrigin;
    private Native.Point _physicalOrigin;
    private Native.Point _opStartCursor;
    private bool _hasOpStartCursor;
    private long _opStartPauseVersion;
    private ComputerUseOperation? _busyRejectedOp;
    private readonly Border _dot = new() { Width = 7, Height = 7, CornerRadius = new(4) };
    private readonly Border _dotHalo = new() { Width = 13, Height = 13, CornerRadius = new(7), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _label = new()
    {
        VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis,
        MaxWidth = 260,
        FontSize = 13,
        FontWeight = FontWeight.Medium
    };
    private readonly ShapePath _pauseIcon = new()
    {
        Width = 13, Height = 13, VerticalAlignment = VerticalAlignment.Center,
        StrokeThickness = 1.7, StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round,
        Data = PauseGeometry
    };
    private readonly TextBlock _pauseText = new() { Text = "暂停", VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _pause = new() { Classes = { "cu-btn", "outline" } };
    private bool _disposed;

    private const int DefaultIdleThresholdMs = 1500;
    private const int DefaultYieldPollMs = 100;
    private const int DefaultPreviewDurationMs = 900;
    private const int DefaultPreviewStepMs = 25;
    private const int DefaultBorrowSettleBeforeSendMs = 150;
    private const int DefaultBorrowMinHoldMs = 1100;
    private const int DefaultReceiptDurationMs = 1200;

    internal Func<ComputerUseOperation, ForegroundProbeState>? ProbeStateOverride { get; set; }
    internal Func<nint>? ForegroundWindowOverride { get; set; }
    internal Func<nint, bool>? ActivateWindowOverride { get; set; }
    internal int IdleThresholdMs { get; set; } = DefaultIdleThresholdMs;
    internal int YieldPollMs { get; set; } = DefaultYieldPollMs;
    internal int PreviewDurationMs { get; set; } = DefaultPreviewDurationMs;
    internal int PreviewStepMs { get; set; } = DefaultPreviewStepMs;
    internal int BorrowSettleBeforeSendMs { get; set; } = DefaultBorrowSettleBeforeSendMs;
    internal int BorrowMinHoldMs { get; set; } = DefaultBorrowMinHoldMs;
    internal int ReceiptDurationMs { get; set; } = DefaultReceiptDurationMs;

    public ComputerUseOverlay(ComputerUseRuntime runtime, Func<string, bool> stop)
    {
        _runtime = runtime;
        _stop = stop;
        _mouse = OnMouse;
        _pause.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _pauseIcon, _pauseText }
        };
        _timer.Tick += (_, _) => Refresh();
        _pointerTimer.Tick += (_, _) => StepPointer();
        _frameReady = () =>
        {
            _waitingForFrame = false;
            if (_disposed || !_pointer.Moving || _pointerTimer.IsEnabled) return;
            if (_frameFallback) _pointerTimer.Start();
            StepPointer();
        };
        runtime.WaitForForegroundAsync = WaitForForegroundAsync;
        runtime.IsForegroundBusy = IsForegroundBusy;
        runtime.BeforeOperationAsync = async op =>
        {
            PrepareOperationTracking(op);
            var settleMs = await Dispatcher.UIThread.InvokeAsync(() => BeginWithBorrow(op));
            if (settleMs > 0)
                await Task.Delay(settleMs, op.Turn.Ended).ConfigureAwait(false);
        };
        runtime.AfterOperation = (op, point, succeeded) =>
        {
            var receipt = CompleteOperationTracking(op, succeeded);
            Dispatcher.UIThread.Post(() => Finish(op, point, receipt, succeeded));
        };
    }

    internal async Task<bool> WaitForForegroundAsync(ComputerUseOperation op, CancellationToken ct)
    {
        if (!op.Foreground) return true;
        if (_disposed || Ended(op)) return false;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, op.Turn.Ended, op.Disabled);
        var token = linked.Token;
        var startPauseVersion = op.Turn.PauseVersion;

        if (op.Turn.Paused)
        {
            await WaitThroughPauseAsync(op, token).ConfigureAwait(false);
            DiagnosticLog.Write("computer-use", $"foreground-abort tool={op.Tool} reason=manual-pause-entry");
            return false;
        }

        var probe = CaptureProbeState(op);
        var initialTarget = probe.Target;
        if (initialTarget.HasTarget && !initialTarget.Exists)
        {
            DiagnosticLog.Write("computer-use", $"foreground-abort tool={op.Tool} reason=target-missing");
            return false;
        }

        var needsPreview = NeedsCrossWindowPreview(op);
        if (!IsUserActivelyBusy(probe) && (!needsPreview || PreviewDurationMs <= 0))
        {
            _verified.AddOrUpdate(op, initialTarget);
            return true;
        }

        // Wait quietly outside the desktop lock until the user stops interacting,
        // then run a short interruptible micro-preview before borrowing foreground focus.
        var enteredUi = false;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();

                if (IsUserActivelyBusy(probe))
                {
                    if (!enteredUi)
                    {
                        enteredUi = true;
                        DiagnosticLog.Write("computer-use", $"foreground-yield-start tool={op.Tool} holding={probe.HoldingInput}");
                    }
                    Dispatcher.UIThread.Post(() => UpdateYieldOrPreview(op, previewing: false, 0));

                    while (IsUserActivelyBusy(probe))
                    {
                        token.ThrowIfCancellationRequested();
                        await Task.Delay(Math.Max(10, YieldPollMs), token).ConfigureAwait(false);

                        if (op.Turn.Paused)
                        {
                            await WaitThroughPauseAsync(op, token).ConfigureAwait(false);
                            DiagnosticLog.Write("computer-use", $"foreground-abort tool={op.Tool} reason=manual-pause");
                            return false;
                        }
                        probe = CaptureProbeState(op);
                    }
                    DiagnosticLog.Write("computer-use", $"foreground-yield-done tool={op.Tool}");
                }

                if (TargetChanged(initialTarget, probe.Target) || op.Turn.PauseVersion != startPauseVersion)
                {
                    var reason = op.Turn.PauseVersion != startPauseVersion ? "pause-version" : "target-changed";
                    DiagnosticLog.Write("computer-use", $"foreground-abort tool={op.Tool} reason={reason}");
                    return false;
                }

                if (!needsPreview || PreviewDurationMs <= 0)
                {
                    _verified.AddOrUpdate(op, probe.Target);
                    return true;
                }

                enteredUi = true;
                var previewMs = Math.Max(50, PreviewDurationMs);
                var stepMs = Math.Clamp(PreviewStepMs, 10, 50);
                var previewStart = Stopwatch.GetTimestamp();
                var interrupted = false;

                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    if (op.Turn.Paused)
                    {
                        await WaitThroughPauseAsync(op, token).ConfigureAwait(false);
                        DiagnosticLog.Write("computer-use", $"foreground-abort tool={op.Tool} reason=manual-pause-preview");
                        return false;
                    }

                    probe = CaptureProbeState(op);
                    if (IsUserActivelyBusy(probe))
                    {
                        interrupted = true;
                        DiagnosticLog.Write("computer-use", $"foreground-preview-interrupted tool={op.Tool}");
                        break;
                    }

                    var elapsedMs = Stopwatch.GetElapsedTime(previewStart).TotalMilliseconds;
                    var progress = Math.Clamp(elapsedMs / previewMs, 0d, 1d);
                    Dispatcher.UIThread.Post(() => UpdateYieldOrPreview(op, previewing: true, progress));
                    if (elapsedMs >= previewMs) break;

                    await Task.Delay(stepMs, token).ConfigureAwait(false);
                }

                if (interrupted)
                {
                    needsPreview = NeedsCrossWindowPreview(op);
                    continue;
                }

                probe = CaptureProbeState(op);
                if (IsUserActivelyBusy(probe)) continue;
                if (TargetChanged(initialTarget, probe.Target) || op.Turn.PauseVersion != startPauseVersion)
                {
                    var reason = op.Turn.PauseVersion != startPauseVersion ? "pause-version" : "target-changed";
                    DiagnosticLog.Write("computer-use", $"foreground-abort tool={op.Tool} reason={reason}");
                    return false;
                }

                _verified.AddOrUpdate(op, probe.Target);
                return true;
            }
        }
        finally
        {
            if (enteredUi)
                Dispatcher.UIThread.Post(() => EndYield(op));
        }
    }

    internal bool IsForegroundBusy(ComputerUseOperation op)
    {
        if (!op.Foreground) return false;
        if (_disposed || Ended(op) || op.Turn.Paused)
        {
            _busyRejectedOp = op;
            DiagnosticLog.Write("computer-use", $"foreground-busy tool={op.Tool} reason=paused-or-ended");
            return true;
        }

        var probe = CaptureProbeState(op);
        if (IsUserActivelyBusy(probe))
        {
            _busyRejectedOp = op;
            DiagnosticLog.Write("computer-use", $"foreground-busy tool={op.Tool} reason=user-input holding={probe.HoldingInput}");
            return true;
        }

        if (_verified.TryGetValue(op, out var prev) && TargetChanged(prev, probe.Target))
        {
            _busyRejectedOp = op;
            DiagnosticLog.Write("computer-use", $"foreground-busy tool={op.Tool} reason=target-changed");
            return true;
        }

        return false;
    }

    private async Task WaitThroughPauseAsync(ComputerUseOperation op, CancellationToken ct)
    {
        Dispatcher.UIThread.Post(() => BeginYield(op));
        try
        {
            await op.Turn.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            Dispatcher.UIThread.Post(() => EndYield(op));
        }
    }

    private void PrepareOperationTracking(ComputerUseOperation op)
    {
        Volatile.Write(ref _physicalInputDuringOp, 0);
        Volatile.Write(ref _opStartPauseVersion, op.Turn.PauseVersion);
        _busyRejectedOp = null;
        if (op.Foreground && IsKeyboardInjectionTool(op.Tool) && Native.GetCursorPos(out var pt))
        {
            _opStartCursor = pt;
            _hasOpStartCursor = true;
        }
        else
        {
            _hasOpStartCursor = false;
        }
    }

    private string? CompleteOperationTracking(ComputerUseOperation op, bool succeeded)
    {
        if (!op.Foreground) return null;
        _verified.Remove(op);
        var wasRejected = ReferenceEquals(_busyRejectedOp, op);
        _busyRejectedOp = null;
        if (wasRejected || op.Turn.Paused || Ended(op) || op.Turn.PauseVersion != Volatile.Read(ref _opStartPauseVersion))
        {
            _hasOpStartCursor = false;
            CancelOrRestoreBorrowOnAbort(op, restoreImmediately: wasRejected || Ended(op));
            return null;
        }

        var sawPhysicalMouse = Interlocked.Exchange(ref _physicalInputDuringOp, 0) != 0;
        if (!sawPhysicalMouse && _hasOpStartCursor && Native.GetCursorPos(out var endPt))
        {
            var dx = endPt.X - _opStartCursor.X;
            var dy = endPt.Y - _opStartCursor.Y;
            if (dx * dx + dy * dy >= MoveJitterThresholdPx * MoveJitterThresholdPx)
                sawPhysicalMouse = true;
        }
        _hasOpStartCursor = false;

        if (IsInputInjectionTool(op.Tool))
        {
            if (sawPhysicalMouse)
                Volatile.Write(ref _ignoredInputTime, -1);
            else if (ProbeStateOverride is { } custom)
                Volatile.Write(ref _ignoredInputTime, custom(op).LastInputTick);
            else if (TryReadLastInputTick(out var tick))
                Volatile.Write(ref _ignoredInputTime, tick);
        }

        ForegroundBorrow? borrow;
        lock (_borrowLock)
        {
            borrow = _borrow is { } active && ReferenceEquals(active.LastOp, op) ? active : null;
        }
        if (borrow is not null)
        {
            if (sawPhysicalMouse)
            {
                // User already grabbed the mouse during this op: never yank focus back.
                ClearBorrow(borrow);
            }
            else
            {
                var elapsed = Math.Max(0L, Environment.TickCount64 - borrow.StartedMs);
                var remaining = Math.Max(0, BorrowMinHoldMs - (int)elapsed);
                ScheduleBorrowRestore(borrow, remaining);
            }
            return succeeded ? BuildReceiptText(op) : null;
        }

        return succeeded && op.Tool != "bring_to_front" ? BuildReceiptText(op) : null;
    }

    private bool NeedsCrossWindowPreview(ComputerUseOperation op)
    {
        if (op.WindowId is null or <= 0) return true;
        var targetHwnd = (nint)op.WindowId.Value;
        lock (_borrowLock)
        {
            if (_borrow is { } active && active.Turn == op.Turn && active.TargetHwnd == targetHwnd)
                return false;
        }
        var fg = ReadForegroundWindow();
        return fg == 0 || !IsWindowBelongingTo(fg, op.Pid, op.WindowId);
    }

    private int BeginWithBorrow(ComputerUseOperation op)
    {
        var settleMs = 0;
        if (op.Foreground && !_disposed && !Ended(op))
        {
            if (op.Tool != "bring_to_front" && op.WindowId is > 0)
            {
                var targetHwnd = (nint)op.WindowId.Value;
                ForegroundBorrow? existing;
                lock (_borrowLock) existing = _borrow;

                if (existing is not null && existing.Turn == op.Turn && existing.TargetHwnd == targetHwnd)
                {
                    CancelRestoreTimer(existing);
                    existing.LastOp = op;
                    existing.StartedMs = Environment.TickCount64;
                }
                else
                {
                    if (existing is not null) ClearBorrow(existing);
                    var currentFg = ReadForegroundWindow();
                    if (currentFg != 0 && !IsWindowBelongingTo(currentFg, op.Pid, op.WindowId))
                    {
                        if (ActivateWindow(targetHwnd, op.Pid))
                        {
                            lock (_borrowLock)
                            {
                                _borrow = new ForegroundBorrow(
                                    op.Turn, op, targetHwnd, op.Pid ?? 0, currentFg, Environment.TickCount64);
                            }
                            settleMs = Math.Max(0, BorrowSettleBeforeSendMs);
                        }
                    }
                }
            }
            else
            {
                // Explicit bring_to_front (or non-window foreground): clear any pending return.
                ForegroundBorrow? existing;
                lock (_borrowLock) existing = _borrow;
                if (existing is not null) ClearBorrow(existing);
            }
        }

        Begin(op);
        return settleMs;
    }

    private void ScheduleBorrowRestore(ForegroundBorrow borrow, int delayMs)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(borrow.Turn.Ended, borrow.LastOp.Disabled);
        var token = cts.Token;
        lock (_borrowLock)
        {
            if (!ReferenceEquals(_borrow, borrow)) { cts.Dispose(); return; }
            borrow.RestoreCts?.Cancel();
            borrow.RestoreCts?.Dispose();
            borrow.RestoreCts = cts;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < delayMs)
                {
                    if (token.IsCancellationRequested || _disposed) break;
                    if (ShouldAbortBorrowRestore(borrow))
                    {
                        TakeBorrow(timer: cts);
                        return;
                    }
                    var chunk = (int)Math.Min(50, Math.Max(10, delayMs - sw.ElapsedMilliseconds));
                    await Task.Delay(chunk, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // If cancelled because a subsequent foreground op extended this borrow, keep it alive.
                lock (_borrowLock)
                {
                    if (!ReferenceEquals(_borrow, borrow) || !ReferenceEquals(borrow.RestoreCts, cts))
                        return;
                }
            }

            if (_disposed || ShouldAbortBorrowRestore(borrow)) { TakeBorrow(timer: cts); return; }

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var (taken, _) = TakeBorrow(timer: cts);
                if (taken is null) return;

                if (TryRestoreTakenBorrow(taken, requireNoNewUserInput: true))
                {
                    // Drop the foreground window frame right as focus returns to the user's window,
                    // while keeping the brief green receipt visible for clarity.
                    if (_running is null && ReferenceEquals(_last, taken.LastOp))
                    {
                        _finished = 0;
                        if (!string.IsNullOrWhiteSpace(_receiptText))
                            _receiptUntilMs = Math.Max(_receiptUntilMs, Environment.TickCount64 + Math.Min(900, ReceiptDurationMs));
                    }
                    Refresh();
                }
            });
        });
    }

    private void CancelOrRestoreBorrowOnAbort(ComputerUseOperation op, bool restoreImmediately)
    {
        var (borrow, wasInHold) = TakeBorrow(op: op);
        if (borrow is not null && restoreImmediately && !_disposed)
            Dispatcher.UIThread.Post(() => TryRestoreTakenBorrow(borrow, requireNoNewUserInput: wasInHold));
    }

    private void CancelRestoreTimer(ForegroundBorrow borrow)
    {
        lock (_borrowLock)
        {
            borrow.RestoreCts?.Cancel();
            borrow.RestoreCts?.Dispose();
            borrow.RestoreCts = null;
        }
    }

    private void ClearBorrow(ForegroundBorrow? target = null) => TakeBorrow(target: target);

    private (ForegroundBorrow? Borrow, bool WasInHold) TakeBorrow(
        ForegroundBorrow? target = null,
        ComputerUseOperation? op = null,
        CancellationTokenSource? timer = null)
    {
        lock (_borrowLock)
        {
            var b = _borrow;
            if (b is null) return (null, false);
            if (target is not null && !ReferenceEquals(b, target)) return (null, false);
            if (op is not null && !ReferenceEquals(b.LastOp, op)) return (null, false);
            // A same-window follow-up reuses the borrow, but replaces its timer.
            if (timer is not null && !ReferenceEquals(b.RestoreCts, timer)) return (null, false);
            var wasInHold = b.RestoreCts is not null;
            _borrow = null;
            b.RestoreCts?.Cancel();
            b.RestoreCts?.Dispose();
            b.RestoreCts = null;
            return (b, wasInHold);
        }
    }

    private bool TryRestoreTakenBorrow(ForegroundBorrow borrow, bool requireNoNewUserInput)
    {
        if (_disposed || borrow.Turn.Paused) return false;
        if (requireNoNewUserInput)
        {
            if (ShouldAbortBorrowRestore(borrow)) return false;
        }
        else
        {
            var holding = ProbeStateOverride is { } custom
                ? custom(borrow.LastOp).HoldingInput
                : IsAnyMouseOrModifierHeld();
            if (holding) return false;
            var fg = ReadForegroundWindow();
            if (fg == 0 || !IsWindowBelongingTo(fg, borrow.TargetPid, borrow.TargetHwnd)) return false;
        }
        ActivateWindow(borrow.BorrowedFromHwnd, targetPid: null);
        return true;
    }

    private bool ShouldAbortBorrowRestore(ForegroundBorrow borrow)
    {
        if (ProbeStateOverride is { } custom)
        {
            var probe = custom(borrow.LastOp);
            if (probe.HoldingInput || HasNewUserInput(probe.LastInputTick)) return true;
        }
        else
        {
            if (IsAnyMouseOrModifierHeld()) return true;
            if (TryReadLastInputTick(out var tick) && HasNewUserInput(tick)) return true;
        }

        var fg = ReadForegroundWindow();
        return fg == 0 || !IsWindowBelongingTo(fg, borrow.TargetPid, borrow.TargetHwnd);
    }

    private nint ReadForegroundWindow() =>
        ForegroundWindowOverride is { } custom ? custom() : Native.GetForegroundWindow();

    private bool ActivateWindow(nint targetHwnd, int? targetPid)
    {
        if (ActivateWindowOverride is { } custom)
            return custom(targetHwnd);

        if (targetHwnd == 0 || !IsWindow(targetHwnd) || !IsWindowVisible(targetHwnd) || IsIconic(targetHwnd))
            return false;
        if (IsWindowBelongingTo(Native.GetForegroundWindow(), targetPid, targetHwnd))
            return true;

        if (Native.SetForegroundWindow(targetHwnd) && IsWindowBelongingTo(Native.GetForegroundWindow(), targetPid, targetHwnd))
            return true;

        var fg = Native.GetForegroundWindow();
        var fgTid = fg != 0 ? Native.GetWindowThreadProcessId(fg, out _) : 0;
        var curTid = Native.GetCurrentThreadId();
        var attached = false;
        try
        {
            if (fgTid != 0 && fgTid != curTid)
                attached = AttachThreadInput(curTid, fgTid, true);
            BringWindowToTop(targetHwnd);
            Native.SetForegroundWindow(targetHwnd);
        }
        finally
        {
            if (attached) AttachThreadInput(curTid, fgTid, false);
        }
        return IsWindowBelongingTo(Native.GetForegroundWindow(), targetPid, targetHwnd);
    }

    private static bool IsWindowBelongingTo(nint hwnd, int? pid, long? windowId)
    {
        if (hwnd == 0) return false;
        if (windowId is > 0)
        {
            var target = (nint)windowId.Value;
            if (hwnd == target || Native.IsWindowOrPopup(hwnd, target)) return true;
        }
        if (pid is > 0)
        {
            Native.GetWindowThreadProcessId(hwnd, out var actualPid);
            if (actualPid == (uint)pid.Value) return true;
        }
        return false;
    }

    private static string CleanAppLabel(string? app) =>
        string.IsNullOrWhiteSpace(app) ? string.Empty : Path.GetFileNameWithoutExtension(app);

    private static string BuildPreviewText(ComputerUseOperation op)
    {
        var app = CleanAppLabel(op.App);
        if (op.Tool == "bring_to_front")
            return app.Length == 0 ? "即将切换目标窗口…" : $"即将切换到 {app}…";
        var verb = IsKeyboardInjectionTool(op.Tool) ? "输入" : "操作";
        return app.Length == 0 ? $"即将短暂切到目标窗口{verb}…" : $"即将切到 {app} {verb}…";
    }

    private static string BuildReceiptText(ComputerUseOperation op)
    {
        var app = CleanAppLabel(op.App);
        if (IsKeyboardInjectionTool(op.Tool))
            return app.Length == 0 ? "已完成输入" : $"已向 {app} 输入";
        return app.Length == 0 ? "已完成操作" : $"已在 {app} 完成操作";
    }

    private bool IsUserActivelyBusy(ForegroundProbeState probe)
    {
        if (probe.HoldingInput) return true;
        if (!HasNewUserInput(probe.LastInputTick)) return false;
        var idleMs = unchecked(probe.TickCount32 - probe.LastInputTick);
        return idleMs < (uint)Math.Max(0, IdleThresholdMs);
    }

    private bool HasNewUserInput(uint lastInputTick)
    {
        var ignored = Volatile.Read(ref _ignoredInputTime);
        return ignored < 0 || (uint)ignored != lastInputTick;
    }

    internal void RecordIgnoredInputTick()
    {
        if (TryReadLastInputTick(out var tick))
            Volatile.Write(ref _ignoredInputTime, tick);
    }

    private ForegroundProbeState CaptureProbeState(ComputerUseOperation op)
    {
        if (ProbeStateOverride is { } custom)
            return custom(op);

        var tick32 = unchecked((uint)Environment.TickCount);
        var lastInput = TryReadLastInputTick(out var raw) ? raw : tick32;
        var holding = IsAnyMouseOrModifierHeld();
        var target = CaptureTarget(op.Pid, op.WindowId);
        return new ForegroundProbeState(tick32, lastInput, holding, target);
    }

    private static TargetSnapshot CaptureTarget(int? targetPid, long? targetWindowId)
    {
        if (targetWindowId is null or <= 0)
            return new TargetSnapshot(false, false, false, false, Rectangle.Empty);

        var hwnd = (nint)targetWindowId.Value;
        Native.GetWindowThreadProcessId(hwnd, out var pid);
        var exists = pid != 0 && (targetPid is null || targetPid <= 0 || pid == (uint)targetPid.Value);
        if (!exists)
            return new TargetSnapshot(true, false, false, false, Rectangle.Empty);

        var minimized = IsIconic(hwnd);
        var visible = IsWindowVisible(hwnd) && !minimized && !IsWindowCloaked(hwnd);
        var bounds = visible && TryGetVisibleWindowRect(hwnd, out var rect) ? rect : Rectangle.Empty;
        return new TargetSnapshot(true, true, visible, minimized, bounds);
    }

    private static bool TargetChanged(TargetSnapshot before, TargetSnapshot after) =>
        before.HasTarget && (before.Exists != after.Exists
            || before.Visible != after.Visible
            || before.Minimized != after.Minimized
            || before.Bounds != after.Bounds);

    private static bool IsInputInjectionTool(string tool) =>
        tool is "click" or "double_click" or "right_click" or "drag" or "scroll"
            or "type_text" or "press_key" or "hotkey";

    private static bool IsKeyboardInjectionTool(string tool) =>
        tool is "type_text" or "press_key" or "hotkey";

    private static bool IsAnyMouseOrModifierHeld() =>
        IsKeyDown(0x01) || IsKeyDown(0x02) || IsKeyDown(0x04) // L/R/M mouse buttons
        || IsKeyDown(0x10) || IsKeyDown(0x11) || IsKeyDown(0x12) // Shift / Ctrl / Alt
        || IsKeyDown(0x5B) || IsKeyDown(0x5C);                // LWin / RWin

    private static bool IsKeyDown(int vk) => (Native.GetAsyncKeyState(vk) & 0x8000) != 0;

    private static bool TryReadLastInputTick(out uint tick)
    {
        var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        if (GetLastInputInfo(ref info))
        {
            tick = info.Time;
            return true;
        }
        tick = 0;
        return false;
    }

    private void BeginYield(ComputerUseOperation op) =>
        UpdateYieldOrPreview(op, previewing: false, 0);

    private void UpdateYieldOrPreview(ComputerUseOperation op, bool previewing, double progress)
    {
        if (_disposed || Ended(op)) return;
        _turns.RemoveAll(x => x.Turn == op.Turn);
        _turns.Add(op);
        EnsureCancelRegistrations(op);
        _yielding = previewing ? null : op;
        _previewing = previewing ? op : null;
        _previewProgress = previewing ? Math.Clamp(progress, 0d, 1d) : 0d;
        _receiptText = null;
        _receiptUntilMs = 0;
        Refresh();
        _timer.Start();
    }

    private void EndYield(ComputerUseOperation op)
    {
        if (_disposed) return;
        if (ReferenceEquals(_yielding, op)) _yielding = null;
        if (ReferenceEquals(_previewing, op))
        {
            _previewing = null;
            _previewProgress = 0d;
        }
        Refresh();
    }

    private void Begin(ComputerUseOperation op)
    {
        if (_disposed || Ended(op)) return;
        StopHook();
        var wasEmpty = _turns.Count == 0;
        _turns.RemoveAll(x => x.Turn == op.Turn);
        _turns.Add(op);
        EnsureCancelRegistrations(op);
        if (_last?.Turn != op.Turn || _last.WindowId != op.WindowId || _last.Pid != op.Pid)
        {
            _screenPoint = null;
            _pointerOffset = null;
            _clicked = 0;
        }
        if (op.ElementOffset is { } center)
        {
            _pointerOffset = center;
            _screenPoint = null;
            _clicked = 0;
        }
        _running = op;
        _last = op;
        _yielding = null;
        _previewing = null;
        _previewProgress = 0d;
        _receiptText = null;
        _receiptUntilMs = 0;
        _layerFailed = false;
        if (wasEmpty || _breathOrigin == 0)
        {
            _breathOrigin = Environment.TickCount64;
            _animateBreath = IsClientAreaAnimationEnabled();
        }
        if (op.Foreground && op.Tool is "click" or "double_click" or "right_click" or "drag" or "scroll")
        {
            _clicked = 0;
            _hasPhysicalOrigin = false;
            // Only observe pointer events during this one approved foreground mouse call.
            _hook = Native.SetWindowsHookEx(14, _mouse, Native.GetModuleHandle(null), 0);
        }
        Refresh();
        _timer.Start();
    }

    private void Finish(ComputerUseOperation op, (int X, int Y)? point, string? receiptText, bool succeeded)
    {
        if (_running != op) return;
        StopHook();
        _running = null;
        _finished = Environment.TickCount64;
        if (!string.IsNullOrWhiteSpace(receiptText))
        {
            _receiptText = receiptText;
            _receiptUntilMs = _finished + Math.Max(0, ReceiptDurationMs);
        }
        if (point is { } hit && (!op.Foreground || _clicked == 0))
        {
            _screenPoint = new Native.Point { X = hit.X, Y = hit.Y };
            _clicked = _finished;
        }
        else if (succeeded && (!op.Foreground || _clicked == 0) && op.Tool is "click" or "double_click" or "right_click")
        {
            // UIA actions can succeed without moving the mouse or reporting a screen point.
            _pointerOffset = op.ElementOffset;
            _screenPoint = null;
            _clicked = _pointerOffset.HasValue ? _finished : 0;
        }
        Refresh();
    }

    private nint OnMouse(int code, nint message, nint data)
    {
        if (code >= 0 && message is 0x200 or 0x201 or 0x204 or 0x207 or 0x20A or 0x20E)
        {
            var e = Marshal.PtrToStructure<Native.MouseData>(data);
            var isClick = message is 0x201 or 0x204 or 0x207;
            if ((e.Flags & 1) != 0)
            {
                if (_clicked == 0 || _running?.Tool == "drag" || isClick || message is 0x20A or 0x20E)
                {
                    _screenPoint = e.Pt;
                    if (isClick) _clicked = Environment.TickCount64;
                }
            }
            else if (isClick || message is 0x20A or 0x20E)
            {
                Volatile.Write(ref _physicalInputDuringOp, 1);
            }
            else if (!_hasPhysicalOrigin)
            {
                _physicalOrigin = e.Pt;
                _hasPhysicalOrigin = true;
            }
            else
            {
                var dx = e.Pt.X - _physicalOrigin.X;
                var dy = e.Pt.Y - _physicalOrigin.Y;
                if (dx * dx + dy * dy >= MoveJitterThresholdPx * MoveJitterThresholdPx)
                    Volatile.Write(ref _physicalInputDuringOp, 1);
            }
        }
        return Native.CallNextHookEx(_hook, code, message, data);
    }

    private void StopHook()
    {
        if (_hook != 0) Native.UnhookWindowsHookEx(_hook);
        _hook = 0;
        SetBarClickThrough(false);
    }

    private void EnsureCancelRegistrations(ComputerUseOperation op)
    {
        if (_cancelRegs.ContainsKey(op.Turn)) return;
        var ended = op.Turn.Ended.Register(() => Dispatcher.UIThread.Post(Refresh));
        var disabled = op.Disabled.Register(() => Dispatcher.UIThread.Post(Refresh));
        _cancelRegs[op.Turn] = (ended, disabled);
    }

    private void PruneEndedTurns()
    {
        for (var i = _turns.Count - 1; i >= 0; i--)
        {
            var turn = _turns[i].Turn;
            if (!Ended(_turns[i])) continue;
            _turns.RemoveAt(i);
            if (_cancelRegs.Remove(turn, out var reg))
            {
                reg.Ended.Dispose();
                reg.Disabled.Dispose();
            }
        }
    }

    private static bool Ended(ComputerUseOperation op) =>
        op.Turn.Ended.IsCancellationRequested || op.Disabled.IsCancellationRequested;

    private void Refresh()
    {
        if (_disposed) return;
        PruneEndedTurns();
        if (_running is not null && Ended(_running)) { StopHook(); _running = null; }
        if (_yielding is not null && Ended(_yielding)) _yielding = null;
        if (_previewing is not null && Ended(_previewing)) { _previewing = null; _previewProgress = 0d; }
        if (_turns.Count == 0)
        {
            _timer.Stop();
            _pointerTimer.Stop();
            StopHook();
            var (endedBorrow, wasInHold) = TakeBorrow();
            if (endedBorrow is not null)
                TryRestoreTakenBorrow(endedBorrow, requireNoNewUserInput: wasInHold);
            _last = null;
            _yielding = null;
            _previewing = null;
            _previewProgress = 0d;
            _receiptText = null;
            _receiptUntilMs = 0;
            _clicked = _finished = _breathOrigin = 0;
            _screenPoint = null;
            _pointerOffset = null;
            _frame.Dispose();
            _pointer.Dispose();
            _bar?.Hide();
            return;
        }

        var op = _turns[^1];
        var paused = op.Turn.Paused;
        var previewing = !paused && _previewing is not null && _previewing.Turn == op.Turn && _running is null;
        var yielding = !paused && !previewing && _yielding is not null && _yielding.Turn == op.Turn && _running is null;
        var now = Environment.TickCount64;
        var receipt = !paused && !previewing && !yielding && _running is null
            && !string.IsNullOrWhiteSpace(_receiptText) && now < _receiptUntilMs
            ? _receiptText : null;
        var active = !yielding && !previewing && (_running == op || (_last == op && now - _finished < 1800));

        var hwnd = (nint)(op.WindowId ?? 0);
        if (hwnd != 0)
        {
            Native.GetWindowThreadProcessId(hwnd, out var pid);
            if (pid != op.Pid || !IsWindowVisible(hwnd) || IsIconic(hwnd) || IsWindowCloaked(hwnd))
                hwnd = 0;
        }

        var anchorHwnd = hwnd == 0 ? Native.GetForegroundWindow() : hwnd;
        var info = new Native.MonitorInfo { Size = (uint)Marshal.SizeOf<Native.MonitorInfo>() };
        var screen = Native.MonitorFromWindow(anchorHwnd, MonitorDefaultToNearest);
        if (!Native.GetMonitorInfo(screen, ref info)) return;
        var monitor = info.Monitor;
        var scale = GetMonitorScale(screen, anchorHwnd);

        _bar ??= CreateBar();
        var barChanged = UpdateBarContent(op, active, paused, yielding, previewing, _previewProgress, receipt);
        EnsureBarLayered(_bar);
        var monitorChanged = _lastWork.Left != info.Work.Left || _lastWork.Top != info.Work.Top
            || _lastWork.Right != info.Work.Right || _lastWork.Bottom != info.Work.Bottom
            || Math.Abs(_lastScale - scale) > 0.01f;
        _lastWork = info.Work;
        _lastScale = scale;

        // Make the toolbar click-through during foreground mouse injection instead of hiding it,
        // so simulated clicks pass straight through without causing toolbar flicker.
        var wantClickThrough = _hook != 0;
        if (wantClickThrough && !_barLayered)
        {
            _bar.Hide();
        }
        else
        {
            if (!_bar.IsVisible)
            {
                _bar.UpdateLayout();
                var initW = _bar.Bounds.Width > 0 ? _bar.Bounds.Width : _barRoot!.DesiredSize.Width;
                if (initW > 0) _bar.Position = ComputeBarPosition(info.Work, initW, scale);
                _bar.Show();
            }
            else if (barChanged || monitorChanged)
            {
                if (barChanged) _bar.UpdateLayout();
                PositionBar();
            }
            EnsureBarLayered(_bar);
            SetBarClickThrough(wantClickThrough);
        }

        var showFrame = false;
        var showPointer = false;
        if (!_layerFailed)
        {
            try
            {
                var breath = _animateBreath ? ComputeBreath(now, _breathOrigin) : 0.5f;
                var winRect = Rectangle.Empty;
                var hasWindow = hwnd != 0 && TryGetVisibleWindowRect(hwnd, out winRect);
                if (paused || !active)
                {
                    _frame.Hide();
                }
                else if (op.Foreground && (hwnd == 0 || op.Tool == "bring_to_front"))
                {
                    _frame.Frame(Rectangle.FromLTRB(monitor.Left, monitor.Top, monitor.Right, monitor.Bottom), 0, scale, breath);
                    showFrame = true;
                }
                else if (hasWindow)
                {
                    // Background ops and transient foreground window borrows hug the target window
                    // cleanly without flashing a full-screen edge glow.
                    var clip = IsZoomed(hwnd)
                        ? Rectangle.FromLTRB(monitor.Left, monitor.Top, monitor.Right, monitor.Bottom)
                        : GetVirtualScreenRect();
                    var framed = Rectangle.Intersect(winRect, clip);
                    if (framed.Width >= 8 && framed.Height >= 8)
                    {
                        _frame.Frame(framed, hwnd, scale, breath);
                        showFrame = true;
                    }
                    else
                    {
                        _frame.Hide();
                    }
                }
                else
                {
                    _frame.Hide();
                }

                showPointer = hasWindow && TryShowPointer(op, hwnd, winRect, showFrame);
                if (!showPointer && _bar.IsVisible)
                {
                    // Park by the toolbar when the target is unknown or covered. Never fake a click.
                    DrawPointer(new Native.Point
                    {
                        X = _bar.Position.X + (int)(12 * scale),
                        Y = _bar.Position.Y + (int)((_bar.Bounds.Height + 3) * scale)
                    }, 0);
                }
                else if (!showPointer)
                {
                    _pointerTimer.Stop();
                    _pointer.Hide();
                }
            }
            catch (Exception ex)
            {
                DisableLayers(ex);
            }
        }

        _timer.Interval = TimeSpan.FromMilliseconds(
            _hook != 0 || previewing ? 20
            : showFrame && _animateBreath ? 33
            : paused ? 250
            : 150);
    }

    // Keep the last position through reads and model waits, independently of the frame.
    private bool TryShowPointer(ComputerUseOperation op, nint hwnd, Rectangle bounds, bool showFrame)
    {
        if (_last?.Turn != op.Turn || _last.WindowId != op.WindowId || _last.Pid != op.Pid) return false;
        if (_screenPoint is { } hit)
        {
            _pointerOffset = (hit.X - bounds.Left, hit.Y - bounds.Top);
            _screenPoint = null;
        }
        if (_pointerOffset is not { } offset) return false;
        var pt = new Native.Point { X = bounds.Left + offset.X, Y = bounds.Top + offset.Y };
        if (!bounds.Contains(pt.X, pt.Y) || Native.GetAncestor(Native.WindowFromPoint(pt), 2) != hwnd)
            return false;

        DrawPointer(pt, showFrame && op.Tool != "bring_to_front" ? _frame.TopLayer : hwnd);
        return true;
    }

    private void DrawPointer(Native.Point pt, nint target)
    {
        var monitor = MonitorFromPoint(pt, MonitorDefaultToNearest);
        var info = new Native.MonitorInfo { Size = (uint)Marshal.SizeOf<Native.MonitorInfo>() };
        var work = Native.GetMonitorInfo(monitor, ref info) ? info.Monitor : _lastWork;
        var frame = new PointerFrame(pt.X, pt.Y, GetMonitorScale(monitor, target), _clicked, target,
            _label.ActualThemeVariant == ThemeVariant.Dark, Rectangle.FromLTRB(work.Left, work.Top, work.Right, work.Bottom));
        if (_pointer.PointerAnimating && frame == _pointerFrame)
        {
            // A display change can stall the compositor. Keep the UI thread independent of it.
            if (_waitingForFrame && Stopwatch.GetElapsedTime(_frameRequested).TotalMilliseconds > 50)
                _pointerTimer.Start();
            return;
        }
        _pointerFrame = frame;
        PaintPointer();
    }

    private void PaintPointer()
    {
        var f = _pointerFrame;
        var wasMoving = _pointer.Moving;
        _pointer.Pointer(f.X, f.Y, f.Scale, f.Click, f.Target, _animateBreath, f.Dark, f.Monitor);
        if (!wasMoving && _pointer.Moving) _pointerTimer.Stop();
        if (!_pointer.PointerAnimating) _pointerTimer.Stop();
        else if (!_pointer.Moving) _pointerTimer.Start();
        else if (!_waitingForFrame && !_pointerTimer.IsEnabled)
        {
            _waitingForFrame = true;
            _frameRequested = Stopwatch.GetTimestamp();
            ThreadPool.UnsafeQueueUserWorkItem(static overlay => overlay.WaitForFrame(), this, preferLocal: false);
        }
    }

    // Only one wait is outstanding. Skip alternate beats on fast displays, without
    // changing the system timer resolution or keeping a worker alive between actions.
    private void WaitForFrame()
    {
        var start = Stopwatch.GetTimestamp();
        var ok = DwmFlush() == 0;
        // Measure between beats, not just the remaining wait after UI work.
        var beat = Stopwatch.GetTimestamp();
        if (ok && (Stopwatch.GetElapsedTime(_lastBeat, beat).TotalMilliseconds < 6.5
            || Stopwatch.GetElapsedTime(start, beat).TotalMilliseconds < 1))
        {
            ok = DwmFlush() == 0;
            beat = Stopwatch.GetTimestamp();
        }
        _lastBeat = beat;
        _frameFallback = !ok || Stopwatch.GetElapsedTime(start, beat).TotalMilliseconds < 1;
        Dispatcher.UIThread.Post(_frameReady);
    }

    private void StepPointer()
    {
        if (_disposed || !_pointer.PointerAnimating || _turns.Count == 0 || Ended(_turns[^1]))
        {
            _pointerTimer.Stop();
            return;
        }
        try { PaintPointer(); }
        catch (Exception ex) { DisableLayers(ex); }
    }

    private void DisableLayers(Exception ex)
    {
        DiagnosticLog.Write("computer-use", ex.Message);
        _pointerTimer.Stop();
        _frame.Dispose();
        _pointer.Dispose();
        _layerFailed = true;
    }

    private bool UpdateBarContent(
        ComputerUseOperation op,
        bool active,
        bool paused,
        bool yielding,
        bool previewing = false,
        double previewProgress = 0d,
        string? receiptText = null)
    {
        var pauseReason = paused ? op.Turn.PauseReason : null;
        string text;
        if (paused)
            text = string.IsNullOrWhiteSpace(pauseReason) ? "计算机使用已暂停" : "已暂停 · " + pauseReason;
        else if (previewing)
            text = BuildPreviewText(op);
        else if (yielding)
            text = "等待你完成操作";
        else if (!string.IsNullOrWhiteSpace(receiptText))
            text = receiptText;
        else if (!active)
            text = "MolaGPT · 计算机使用";
        else if (op.Foreground)
        {
            var app = CleanAppLabel(op.App);
            if (op.Tool == "bring_to_front")
                text = app.Length == 0 ? "正在切换目标窗口" : $"正在切换到 {app}";
            else if (IsKeyboardInjectionTool(op.Tool))
                text = app.Length == 0 ? "MolaGPT 正在输入" : $"正在向 {app} 输入";
            else
                text = app.Length == 0 ? "MolaGPT 正在操作电脑" : $"正在操作 {app}";
        }
        else if (op.Tool is "list_apps" or "list_windows")
            text = "MolaGPT 正在查看窗口";
        else
        {
            var app = CleanAppLabel(op.App);
            text = app.Length == 0 ? "MolaGPT 正在后台操作" : "MolaGPT 正在后台操作 " + app;
        }

        var color = paused || yielding || previewing ? "Brush.Warning.Foreground"
            : !string.IsNullOrWhiteSpace(receiptText) ? "Brush.Success.Foreground"
            : !active ? "Brush.Text.Muted"
            : op.Foreground ? "Brush.Primary" : "Brush.Success.Foreground";
        var haloVisible = (active || yielding || previewing) && !paused && string.IsNullOrWhiteSpace(receiptText);

        var changed = false;
        if (!string.Equals(_barLabelText, text, StringComparison.Ordinal))
        {
            _barLabelText = text;
            _label.Text = text;
            changed = true;
        }
        var theme = _label.ActualThemeVariant;
        if (!string.Equals(_barColorKey, color, StringComparison.Ordinal) || !ReferenceEquals(_barThemeVariant, theme))
        {
            _barColorKey = color;
            _barThemeVariant = theme;
            if (_label.TryFindResource(color, theme, out var brush))
                _dot.Background = _dotHalo.Background = (IBrush?)brush;
        }
        if (_dotHalo.IsVisible != haloVisible)
        {
            _dotHalo.IsVisible = haloVisible;
        }
        if (_previewTrack is not null)
        {
            if (_previewTrack.IsVisible != previewing)
                _barRoot!.Classes.Set("preview", previewing);
            _previewTrack.IsVisible = previewing;
            if (previewing)
                _previewScale.ScaleX = Math.Clamp(previewProgress, 0d, 1d);
        }
        if (_barPausedState != paused || (paused && _pauseIcon.Fill != _pauseIcon.Stroke))
        {
            _barPausedState = paused;
            _pauseIcon.Data = paused ? PlayGeometry : PauseGeometry;
            _pauseIcon.Fill = paused ? _pauseIcon.Stroke : null;
            _pauseIcon.StrokeThickness = paused ? 1 : 1.7;
            _pauseText.Text = paused ? "继续" : "暂停";
            changed = true;
        }
        return changed;
    }

    internal static float ComputeBreath(long nowMs, long originMs)
    {
        var elapsed = Math.Max(0L, nowMs - originMs);
        var phase = (elapsed % BreathPeriodMs) / BreathPeriodMs;
        return (float)(0.5 - 0.5 * Math.Cos(phase * Math.PI * 2d));
    }

    internal static PixelPoint ComputeBarPosition(Native.Rect work, double logicalWidth, float scale)
    {
        scale = Math.Clamp(scale, 0.75f, 4f);
        var physW = (int)Math.Round(logicalWidth * scale);
        var marginX = (int)Math.Round(8 * scale);
        var centeredX = work.Left + (work.Right - work.Left - physW) / 2;
        var maxX = Math.Max(work.Left, work.Right - physW - marginX);
        var minX = Math.Min(work.Left + marginX, maxX);
        var x = Math.Clamp(centeredX, minX, maxX);
        var y = work.Top + (int)Math.Round(18 * scale);
        return new PixelPoint(x, y);
    }

    private Window CreateBar()
    {
        using var stream = AssetLoader.Open(new Uri("avares://MolaGPT.Desktop/Assets/app-logo.png"));
        var logo = new Image
        {
            Source = new Bitmap(stream),
            Width = 26,
            Height = 26,
            VerticalAlignment = VerticalAlignment.Center
        };
        RenderOptions.SetBitmapInterpolationMode(logo, BitmapInterpolationMode.HighQuality);
        var stopIcon = new ShapePath
        {
            Width = 12,
            Height = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Data = StopGeometry
        };
        var stop = new Button
        {
            Classes = { "cu-btn", "outline", "cu-stop" },
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { stopIcon, new TextBlock { Text = "停止", VerticalAlignment = VerticalAlignment.Center } }
            }
        };
        _pause.Click += (_, _) =>
        {
            if (_turns.LastOrDefault() is not { } op || Ended(op)) return;
            if (op.Turn.Paused)
            {
                RecordIgnoredInputTick();
                op.Turn.Resume();
            }
            else
            {
                op.Turn.Pause();
            }
            Refresh();
        };
        stop.Click += (_, _) =>
        {
            if (_turns.LastOrDefault() is not { } op || Ended(op)) return;
            op.Turn.Stop();
            if (op.Turn.ConversationId is { } id) _stop(id);
            Refresh();
        };

        var divider = new Border
        {
            Classes = { "cu-divider" },
            Width = 1,
            Height = 20,
            Margin = new Thickness(2, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 7,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _pause, stop }
        };
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            Margin = new Thickness(12, 6, 8, 6),
            VerticalAlignment = VerticalAlignment.Center,
            Children = { logo, new Grid { Width = 13, Children = { _dotHalo, _dot } }, _label, divider, actions }
        };
        _previewTrack = new Border
        {
            Height = 3,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Bottom,
            IsVisible = false,
            IsHitTestVisible = false,
            RenderTransform = _previewScale,
            RenderTransformOrigin = new RelativePoint(0, 0.5, RelativeUnit.Relative)
        };
        _previewTrack.Bind(Border.BackgroundProperty, new DynamicResourceExtension("Brush.ComputerPreview.Progress"));
        _barRoot = new Border
        {
            Classes = { "cu-bar" },
            Transitions = new Transitions
            {
                new BrushTransition { Property = Border.BackgroundProperty, Duration = TimeSpan.FromMilliseconds(160) },
                new BrushTransition { Property = Border.BorderBrushProperty, Duration = TimeSpan.FromMilliseconds(160) }
            },
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            ClipToBounds = true,
            Child = new Grid { Children = { panel, _previewTrack } }
        };

        var bar = new Window
        {
            Title = "MolaGPT · 计算机使用",
            SizeToContent = SizeToContent.WidthAndHeight,
            ShowActivated = false,
            ShowInTaskbar = false,
            Topmost = true,
            CanResize = false,
            WindowDecorations = WindowDecorations.None,
            Content = _barRoot
        };

        bar.Bind(TemplatedControl.BackgroundProperty, new DynamicResourceExtension("Brush.Bg.Elevated"));
        _label.Classes.Add("cu-label");
        _pauseIcon.Bind(ShapePath.StrokeProperty, new DynamicResourceExtension("Brush.Text.Primary"));
        stopIcon.Bind(ShapePath.FillProperty, new DynamicResourceExtension("Brush.Danger.Foreground"));
        _dotHalo.Opacity = 0.18;
        AddBarStyles(bar);
        Win32Properties.AddWindowStylesCallback(bar, (style, ex) =>
            (style, ex | WsExNoActivate | WsExToolWindow | WsExLayered));
        Win32Properties.AddWndProcHookCallback(bar, OnBarMessage);
        Win32Properties.SetWindowCornerPreference(bar, Win32Properties.WindowCornerPreference.Round);

        bar.Opened += (_, _) =>
        {
            EnsureBarLayered(bar);
            if (bar.TryGetPlatformHandle() is { } handle)
            {
                uint borderColor = 0xFFFFFFFE; // DWMWA_COLOR_NONE, the themed border is drawn by Avalonia
                DwmSetWindowAttributeColor(handle.Handle, DwmwaBorderColor, ref borderColor, sizeof(uint));
            }
            if (_barClickThrough) ApplyBarClickThrough(bar, true);
            PositionBar();
        };
        bar.ScalingChanged += (_, _) => Dispatcher.UIThread.Post(PositionBar);
        bar.PropertyChanged += (_, change) =>
        {
            if (change.Property == Visual.BoundsProperty && bar.IsVisible)
            {
                PositionBar();
                return;
            }
            if (change.Property != Visual.IsVisibleProperty || bar.IsVisible) return;
            ClearPressed();
            if (bar.TryGetPlatformHandle() is { } handle && Native.GetCapture() == handle.Handle)
                Native.ReleaseCapture();
        };
        bar.Closing += (_, e) => { if (!_disposed && e.CloseReason == WindowCloseReason.WindowClosing) e.Cancel = true; };
        return bar;
    }

    private void PositionBar()
    {
        if (_bar is null || _lastWork.Right <= _lastWork.Left) return;
        var logicalW = _bar.Bounds.Width > 0 ? _bar.Bounds.Width : _barRoot?.DesiredSize.Width ?? 0;
        if (logicalW <= 0) return;
        var pos = ComputeBarPosition(_lastWork, logicalW, _lastScale);
        if (_bar.Position != pos) _bar.Position = pos;
    }

    private static void AddBarStyles(Window bar)
    {
        bar.Styles.Add(new Style(x => x.OfType<Border>().Class("cu-bar"))
        {
            Setters =
            {
                new Setter(Border.BackgroundProperty, new DynamicResourceExtension("Brush.Bg.Elevated")),
                new Setter(Border.BorderBrushProperty, new DynamicResourceExtension("Brush.Border"))
            }
        });
        bar.Styles.Add(new Style(x => x.OfType<Border>().Class("cu-bar").Class("preview"))
        {
            Setters =
            {
                new Setter(Border.BackgroundProperty, new DynamicResourceExtension("Brush.ComputerPreview.Surface")),
                new Setter(Border.BorderBrushProperty, new DynamicResourceExtension("Brush.ComputerPreview.Border"))
            }
        });
        bar.Styles.Add(new Style(x => x.OfType<Border>().Class("cu-divider"))
        {
            Setters = { new Setter(Border.BackgroundProperty, new DynamicResourceExtension("Brush.Divider")) }
        });
        bar.Styles.Add(new Style(x => x.OfType<Border>().Class("preview").Descendant().OfType<Border>().Class("cu-divider"))
        {
            Setters = { new Setter(Border.BackgroundProperty, new DynamicResourceExtension("Brush.ComputerPreview.Border")) }
        });
        bar.Styles.Add(new Style(x => x.OfType<TextBlock>().Class("cu-label"))
        {
            Setters = { new Setter(TextBlock.ForegroundProperty, new DynamicResourceExtension("Brush.Text.Primary")) }
        });
        bar.Styles.Add(new Style(x => x.OfType<Border>().Class("preview").Descendant().OfType<TextBlock>().Class("cu-label"))
        {
            Setters = { new Setter(TextBlock.ForegroundProperty, new DynamicResourceExtension("Brush.Warning.Foreground")) }
        });
        bar.Styles.Add(new Style(x => x.OfType<Button>().Class("cu-btn"))
        {
            Setters =
            {
                new Setter(Layoutable.MinHeightProperty, 30d),
                new Setter(Layoutable.HeightProperty, 30d),
                new Setter(TemplatedControl.PaddingProperty, new Thickness(11, 0)),
                new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(8)),
                new Setter(TemplatedControl.FontSizeProperty, 13d),
                new Setter(TemplatedControl.FontWeightProperty, FontWeight.Medium),
                new Setter(Animatable.TransitionsProperty, null)
            }
        });
        bar.Styles.Add(new Style(x => x.OfType<Button>().Class("cu-stop"))
        {
            Setters =
            {
                new Setter(TemplatedControl.ForegroundProperty, new DynamicResourceExtension("Brush.Danger.Foreground")),
                new Setter(TemplatedControl.BackgroundProperty, new DynamicResourceExtension("Brush.Danger.Surface")),
                new Setter(TemplatedControl.BorderBrushProperty, new DynamicResourceExtension("Brush.Danger.Border"))
            }
        });
        bar.Styles.Add(new Style(x => x.OfType<Button>().Class("cu-btn").Class("pressed"))
        {
            Setters = { new Setter(Visual.OpacityProperty, 0.72d) }
        });
    }

    private nint OnBarMessage(nint hwnd, uint msg, nint wp, nint lp, ref bool handled)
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
        if (_bar is null) return null;
        var point = new Point((short)(long)coordinates / _bar.RenderScaling,
            (short)((long)coordinates >> 16) / _bar.RenderScaling);
        var button = _bar.InputHitTest(point) is Visual hit
            ? hit as Button ?? hit.FindAncestorOfType<Button>()
            : null;
        return button is { IsEffectivelyEnabled: true } ? button : null;
    }

    private void ClearPressed()
    {
        _pressedButton?.Classes.Remove("pressed");
        _pressedButton = null;
    }

    private void EnsureBarLayered(Window bar)
    {
        if (_barLayered || bar.TryGetPlatformHandle() is not { } handle) return;
        var ex = GetWindowLongW(handle.Handle, GwlExStyle);
        if ((ex & WsExLayered) == 0)
            SetWindowLongW(handle.Handle, GwlExStyle, ex | WsExLayered);
        _barLayered = SetLayeredWindowAttributes(handle.Handle, 0, 255, LwaAlpha);
    }

    private void SetBarClickThrough(bool enabled)
    {
        if (_barClickThrough == enabled) return;
        _barClickThrough = enabled;
        if (_bar is not null) ApplyBarClickThrough(_bar, enabled);
    }

    private void ApplyBarClickThrough(Window bar, bool enabled)
    {
        if (!_barLayered || bar.TryGetPlatformHandle() is not { } handle) return;
        var ex = GetWindowLongW(handle.Handle, GwlExStyle);
        var next = enabled ? ex | WsExTransparent : ex & ~WsExTransparent;
        if (next != ex) SetWindowLongW(handle.Handle, GwlExStyle, next);
    }

    private static float GetMonitorScale(nint monitor, nint fallbackHwnd)
    {
        if (monitor != 0 && GetDpiForMonitor(monitor, 0, out var dpiX, out _) == 0 && dpiX >= 72)
            return dpiX / 96f;
        var winDpi = fallbackHwnd != 0 ? Native.GetDpiForWindow(fallbackHwnd) : 0;
        return winDpi >= 72 ? winDpi / 96f : 1f;
    }

    private static bool TryGetVisibleWindowRect(nint hwnd, out Rectangle rect)
    {
        if (DwmGetWindowAttributeRect(hwnd, DwmwaExtendedFrameBounds, out var dwm, Marshal.SizeOf<Native.Rect>()) == 0
            && dwm.Right > dwm.Left && dwm.Bottom > dwm.Top)
        {
            rect = Rectangle.FromLTRB(dwm.Left, dwm.Top, dwm.Right, dwm.Bottom);
            return true;
        }
        if (Native.GetWindowRect(hwnd, out var raw) && raw.Right > raw.Left && raw.Bottom > raw.Top)
        {
            rect = Rectangle.FromLTRB(raw.Left, raw.Top, raw.Right, raw.Bottom);
            return true;
        }
        rect = Rectangle.Empty;
        return false;
    }

    private static bool IsWindowCloaked(nint hwnd) =>
        DwmGetWindowAttributeInt(hwnd, DwmwaCloaked, out var cloaked, sizeof(int)) == 0 && cloaked != 0;

    private static Rectangle GetVirtualScreenRect() =>
        new(GetSystemMetrics(76), GetSystemMetrics(77), GetSystemMetrics(78), GetSystemMetrics(79));

    private static bool IsClientAreaAnimationEnabled() =>
        !SystemParametersInfoW(SpiGetClientAreaAnimation, 0, out var enabled, 0) || enabled;

    public void Dispose()
    {
        _disposed = true;
        _runtime.WaitForForegroundAsync = null;
        _runtime.IsForegroundBusy = null;
        _runtime.BeforeOperationAsync = null;
        _runtime.AfterOperation = null;
        ClearBorrow();
        _timer.Stop();
        _pointerTimer.Stop();
        StopHook();
        foreach (var (_, reg) in _cancelRegs)
        {
            reg.Ended.Dispose();
            reg.Disabled.Dispose();
        }
        _cancelRegs.Clear();
        _turns.Clear();
        _bar?.Close();
        _frame.Dispose();
        _pointer.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint Size;
        public uint Time;
    }

    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LastInputInfo info);
    [DllImport("dwmapi.dll")] private static extern int DwmFlush();
    [DllImport("user32.dll")] private static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(nint hwnd);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);

    [DllImport("user32.dll")] private static extern int GetWindowLongW(nint hwnd, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLongW(nint hwnd, int index, int value);
    [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(nint hwnd, uint key, byte alpha, uint flags);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsZoomed(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern nint MonitorFromPoint(Native.Point pt, uint flags);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern bool SystemParametersInfoW(uint action, uint param, out bool value, uint flags);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(nint monitor, int dpiType, out uint dpiX, out uint dpiY);
    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")] private static extern int DwmGetWindowAttributeRect(nint hwnd, int attribute, out Native.Rect value, int size);
    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")] private static extern int DwmGetWindowAttributeInt(nint hwnd, int attribute, out int value, int size);
    [DllImport("dwmapi.dll", EntryPoint = "DwmSetWindowAttribute")] private static extern int DwmSetWindowAttributeColor(nint hwnd, int attribute, ref uint value, int size);
}
