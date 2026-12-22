namespace MolaGPT.Core.Tests;

/// <summary>A deterministic UTC clock and manually fired one-shot timers.</summary>
public sealed class FakeTimeProvider : TimeProvider
{
    private readonly object _gate = new();
    private long _nowMs;
    private readonly List<FakeTimer> _timers = new();

    public FakeTimeProvider(long startMs) => _nowMs = startMs;

    public long NowMs { get { lock (_gate) return _nowMs; } }
    public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeMilliseconds(NowMs);

    public void SetNow(long nowMs)
    {
        lock (_gate) _nowMs = nowMs;
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        if (period != Timeout.InfiniteTimeSpan) throw new InvalidOperationException("Tests use one-shot timers.");
        var timer = new FakeTimer(this, callback, state);
        lock (_gate) _timers.Add(timer);
        timer.Change(dueTime, period);
        return timer;
    }

    public FakeTimer LastTimer()
    {
        lock (_gate) return _timers[^1];
    }

    /// <summary>Move time forward, firing due callbacks in deadline order. Time jumps
    /// straight to each deadline so callbacks see the same clock as the deadline.</summary>
    public void Advance(long milliseconds)
    {
        if (milliseconds < 0) throw new ArgumentOutOfRangeException(nameof(milliseconds));
        long target;
        lock (_gate) target = _nowMs + milliseconds;
        while (true)
        {
            FakeTimer? next = null;
            lock (_gate)
            {
                foreach (var timer in _timers)
                {
                    if (timer.IsEnabled && timer.DueMs <= target && (next is null || timer.DueMs < next.DueMs))
                        next = timer;
                }
                if (next is not null)
                {
                    _nowMs = Math.Max(_nowMs, next.DueMs);
                    next.IsEnabled = false;
                }
            }
            if (next is null) break;
            next.Fire();
        }
        lock (_gate) _nowMs = target;
    }

    /// <summary>Invoke a callback immediately, including after disposal, to model an
    /// already queued callback racing a timeout, submit or newer group.</summary>
    public void FireNow(FakeTimer timer) => timer.Fire();

    public sealed class FakeTimer(FakeTimeProvider owner, TimerCallback callback, object? state) : ITimer
    {
        public TimerCallback Callback { get; } = callback;
        public object? State { get; } = state;
        public bool IsEnabled { get; internal set; }
        public bool Disposed { get; private set; }
        public long DueMs { get; internal set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            if (period != Timeout.InfiniteTimeSpan) throw new InvalidOperationException("Tests use one-shot timers.");
            lock (owner._gate)
            {
                if (Disposed) return false;
                IsEnabled = dueTime != Timeout.InfiniteTimeSpan;
                if (IsEnabled) DueMs = owner._nowMs + (long)Math.Ceiling(Math.Max(0, dueTime.TotalMilliseconds));
                return true;
            }
        }

        public void Fire() => Callback(State);

        public void Dispose()
        {
            lock (owner._gate)
            {
                Disposed = true;
                IsEnabled = false;
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
