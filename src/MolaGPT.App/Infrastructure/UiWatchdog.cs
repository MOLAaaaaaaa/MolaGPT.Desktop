using System.Diagnostics;
using Avalonia.Threading;
using MolaGPT.Desktop.Services;

namespace MolaGPT.App.Infrastructure;

/// <summary>Keep at most one dispatcher probe outstanding, even during a permanent stall.</summary>
internal sealed class UiWatchdog : IDisposable
{
    private readonly Timer _timer;
    private readonly Dispatcher _dispatcher;
    private readonly object _gate = new();
    private long _sent;
    private int _missed;
    private bool _disposed;
    private bool _visible = true;
    private bool _deepIdle;
    private int _seconds = 5;

    public UiWatchdog(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        var interval = TimeSpan.FromSeconds(_seconds);
        _timer = new Timer(Check, null, interval, interval);
    }

    public void SetVisible(bool visible)
    {
        lock (_gate)
        {
            _visible = visible;
            UpdateInterval();
        }
    }

    public void SetDeepIdle(bool idle)
    {
        lock (_gate)
        {
            _deepIdle = idle;
            UpdateInterval();
        }
    }

    private void UpdateInterval()
    {
        var seconds = _visible ? 5 : _deepIdle ? 60 : 30;
        if (_disposed || seconds == _seconds) return;
        _seconds = seconds;
        var interval = TimeSpan.FromSeconds(seconds);
        _timer.Change(interval, interval);
    }

    private void Check(object? state)
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (_sent != 0)
            {
                // Require two missed checks so a single sleep/resume gap is insufficient.
                if (++_missed == 2)
                    DiagnosticLog.Write("watchdog", $"UI unresponsive elapsedMs={Stopwatch.GetElapsedTime(_sent).TotalMilliseconds:F0}");
                return;
            }
            _sent = Stopwatch.GetTimestamp();
        }
        _dispatcher.Post(Respond, DispatcherPriority.Normal);
    }

    private void Respond()
    {
        lock (_gate)
        {
            if (!_disposed && _missed >= 2)
                DiagnosticLog.Write("watchdog", $"UI recovered elapsedMs={Stopwatch.GetElapsedTime(_sent).TotalMilliseconds:F0}");
            _sent = 0;
            _missed = 0;
        }
    }

    public void Dispose()
    {
        lock (_gate) _disposed = true;
        _timer.Dispose();
    }
}
