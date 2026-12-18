namespace MolaGPT.Core.Chat.Tools.ComputerUse;

/// <summary>One Pi turn. Pausing blocks further desktop calls, never the shared driver.</summary>
public sealed class ComputerUseTurn : IDisposable
{
    private readonly CancellationTokenSource _end;
    private TaskCompletionSource? _resume;
    private string? _pauseReason;
    private long _pauseVersion;
    private bool _disposed;
    internal volatile WindowFrame? LastFrame;
    internal ZoomRegion? Zoom;
    // Keep only recent, unresolved pointer actions, never a persistent screenshot history.
    private readonly Queue<(WindowFrame Frame, int X, int Y, bool Dialog)> _clicks = new();

    internal void RememberClick(WindowFrame frame, (int X, int Y) point, bool dialog)
    {
        lock (_clicks)
        {
            if (Ended.IsCancellationRequested) return;
            if (_clicks.Count >= 4) _clicks.Dequeue();
            _clicks.Enqueue((frame, point.X, point.Y, dialog));
        }
    }

    internal string? RepeatedClick(WindowFrame frame, int x, int y, Func<ToolResultImage, ToolResultImage, int, int, bool, bool> matches)
    {
        var dialogs = 0;
        lock (_clicks)
        {
            foreach (var last in _clicks)
            {
                if (last.Frame.Pid != frame.Pid || last.Frame.Window != frame.Window
                    || last.Frame.PauseVersion != frame.PauseVersion || last.Frame.Title != frame.Title
                    || Math.Abs((long)x - last.X) > 4 || Math.Abs((long)y - last.Y) > 4
                    || !matches(last.Frame.Image, frame.Image, x, y, true)) continue;
                if (!last.Dialog)
                    return "未执行。相同画面下已尝试过该位置。请检查其他窗口或使用控件定位，不要在附近试点。";
                if (++dialogs >= 2)
                    return "未执行。此操作已反复打开对话框又返回原处。请停止重复打开和取消，缺少必要信息时直接询问用户。";
            }
        }
        return null;
    }

    private readonly Dictionary<(int Pid, long Window), (string Code, int Count)> _refusals = new();

    internal bool HasRepeatedRefusal(int pid, long window)
    {
        lock (_refusals) return _refusals.GetValueOrDefault((pid, window)).Count >= 3;
    }

    internal void RecordRefusal(int pid, long window, string code)
    {
        lock (_refusals)
        {
            var previous = _refusals.GetValueOrDefault((pid, window));
            _refusals[(pid, window)] = (code, previous.Code == code ? previous.Count + 1 : 1);
        }
    }

    internal void ClearRefusals(int pid, long window)
    {
        lock (_refusals) _refusals.Remove((pid, window));
    }

    public ComputerUseTurn(string? conversationId, CancellationToken cancellation)
    {
        ConversationId = conversationId;
        _end = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        Ended = _end.Token;
    }
    public string? ConversationId { get; }
    public CancellationToken Ended { get; }
    public bool Paused => Volatile.Read(ref _resume) is not null;
    public string? PauseReason => Volatile.Read(ref _pauseReason);
    public long PauseVersion => Volatile.Read(ref _pauseVersion);

    public void Pause() => Pause(null);

    public void Pause(string? reason)
    {
        if (Interlocked.CompareExchange(ref _resume,
                new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), null) is null)
        {
            Volatile.Write(ref _pauseReason, reason);
            Interlocked.Increment(ref _pauseVersion);
        }
        else if (!string.IsNullOrWhiteSpace(reason))
        {
            Volatile.Write(ref _pauseReason, reason);
        }
    }

    public void Resume()
    {
        Volatile.Write(ref _pauseReason, null);
        if (Interlocked.Exchange(ref _resume, null) is { } gate)
        {
            Interlocked.Increment(ref _pauseVersion);
            gate.TrySetResult();
        }
    }

    public void Stop()
    {
        lock (_end)
        {
            if (_disposed) return;
            if (!Ended.IsCancellationRequested) _end.Cancel();
        }
        Volatile.Read(ref _resume)?.TrySetCanceled();
    }

    public async Task WaitAsync(CancellationToken ct)
    {
        while (Volatile.Read(ref _resume) is { } gate)
            await gate.Task.WaitAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
    }

    public void Dispose()
    {
        lock (_end)
        {
            if (_disposed) return;
            _disposed = true;
            LastFrame = null;
            lock (_clicks) _clicks.Clear();
            lock (_refusals) _refusals.Clear();
            _end.Cancel();
            _end.Dispose();
        }
        Volatile.Read(ref _resume)?.TrySetCanceled();
    }
}

public sealed record ComputerUseOperation(ComputerUseTurn Turn, string Tool, int? Pid, long? WindowId,
    string? App, bool Foreground, CancellationToken Disabled, (int X, int Y)? ElementOffset = null);

public sealed record RestoredWindow(int Pid, long Window, string Method);

internal sealed record ZoomRegion(int Left, int Top, int Right, int Bottom, int Width, int Height);

internal sealed record WindowFrame(int Pid, long Window, string CaptureId, ToolResultImage Image, long PauseVersion,
    string? Title, int? Dimension, double Scale);
