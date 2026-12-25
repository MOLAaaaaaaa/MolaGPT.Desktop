using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace MolaGPT.App.Rendering;

/// <summary>
/// Defers expensive thumbnail/image reads while the hosting <see cref="ScrollViewer"/>
/// is being scrolled rapidly. Uses one shared timer per scrolling surface so
/// first paint and slow reading start immediately, while flicking through a
/// long transcript or gallery skips transient off-screen rows.
/// </summary>
internal sealed class ScrollLoadDeferral
{
    private const long BaseDelayMs = 145;
    private const long MaxDelayMs = 240;
    private const long VelocityWindowMs = 80;
    private const double MinJumpPixels = 96;
    private const double WindowDistancePixels = 180;

    private static readonly AttachedProperty<ScrollLoadDeferral?> InstanceProperty =
        AvaloniaProperty.RegisterAttached<ScrollViewer, ScrollLoadDeferral?>(
            "Instance", typeof(ScrollLoadDeferral));

    private readonly Dictionary<object, Action> _waiting = new();
    private readonly DispatcherTimer _timer = new();
    private long _readyAtTick;
    private long _lastBurstTick;
    private long _windowStartTick;
    private double _windowDistance;

    private ScrollLoadDeferral(ScrollViewer scroll)
    {
        scroll.PropertyChanged += OnScrollPropertyChanged;
        _timer.Tick += OnTick;
    }

    public static ScrollLoadDeferral? For(Visual visual)
    {
        var scroll = visual.FindAncestorOfType<ScrollViewer>();
        if (scroll is null) return null;

        var deferral = scroll.GetValue(InstanceProperty);
        if (deferral is null)
        {
            deferral = new ScrollLoadDeferral(scroll);
            scroll.SetValue(InstanceProperty, deferral);
        }
        return deferral;
    }

    /// <summary>
    /// Returns true if the start callback was deferred until rapid scrolling slows down;
    /// false when the caller should start loading immediately.
    /// </summary>
    public bool Defer(object key, Action start)
    {
        var remaining = RemainingMs(Environment.TickCount64);
        if (remaining <= 0)
        {
            _waiting.Remove(key);
            return false;
        }

        _waiting[key] = start;
        if (!_timer.IsEnabled)
        {
            _timer.Interval = TimeSpan.FromMilliseconds(remaining);
            _timer.Start();
        }
        return true;
    }

    public void Cancel(object key)
    {
        if (_waiting.Remove(key) && _waiting.Count == 0)
            _timer.Stop();
    }

    private void OnScrollPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs change)
    {
        if (change.Property != ScrollViewer.OffsetProperty || sender is not ScrollViewer scroll)
            return;

        var delta = change.GetNewValue<Vector>() - change.GetOldValue<Vector>();
        var step = Math.Max(Math.Abs(delta.Y), Math.Abs(delta.X));
        if (step <= 0.5) return;

        var now = Environment.TickCount64;
        if (now - _windowStartTick > VelocityWindowMs)
        {
            _windowStartTick = now;
            _windowDistance = 0;
        }
        _windowDistance += step;

        var jumpThreshold = Math.Max(MinJumpPixels, scroll.Viewport.Height * 0.45);
        var fast = step > jumpThreshold || _windowDistance > WindowDistancePixels;
        if (!fast) return;

        // Extend slightly during continuous flicking so rapid wheel bursts settle cleanly.
        var delay = now - _lastBurstTick < 220 ? MaxDelayMs : BaseDelayMs;
        _lastBurstTick = now;
        var nextReady = now + delay;
        if (nextReady > _readyAtTick) _readyAtTick = nextReady;
    }

    private long RemainingMs(long now) => _readyAtTick - now;

    private void OnTick(object? sender, EventArgs e)
    {
        var remaining = RemainingMs(Environment.TickCount64);
        if (remaining > 0)
        {
            _timer.Interval = TimeSpan.FromMilliseconds(remaining);
            return;
        }

        _timer.Stop();
        if (_waiting.Count == 0) return;

        var pending = _waiting.Values.ToArray();
        _waiting.Clear();
        foreach (var start in pending) start();
    }
}
