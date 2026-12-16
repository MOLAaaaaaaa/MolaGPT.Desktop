namespace MolaGPT.Core.Chat.Tools.ComputerUse;

/// <summary>One Pi turn. Pausing blocks further desktop calls, never the shared driver.</summary>
public sealed class ComputerUseTurn : IDisposable
{
    private readonly CancellationTokenSource _end;
    private TaskCompletionSource? _resume;
    private string? _pauseReason;
    private long _pauseVersion;
    private bool _disposed;

    public ComputerUseTurn(string? conversationId, CancellationToken cancellation)
    {
        ConversationId = conversationId;
        _end = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        Ended = _end.Token;
    }
    internal ComputerUseDelivery Delivery { get; } = new();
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
            _end.Cancel();
            _end.Dispose();
        }
        Volatile.Read(ref _resume)?.TrySetCanceled();
    }
}

public sealed record ComputerUseOperation(ComputerUseTurn Turn, string Tool, int? Pid, long? WindowId,
    string? App, bool Foreground, CancellationToken Disabled, (int X, int Y)? ElementOffset = null);
