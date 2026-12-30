using DiagnosticLog = MolaGPT.Desktop.Services.DiagnosticLog;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using MolaGPT.Core.Sse;

namespace MolaGPT.Core.Chat.Agents.External;

internal class JsonRpcProcess : IAsyncDisposable
{
    private readonly Process _process;
    private readonly Action<string, JsonElement> _onNotification;
    private readonly Func<string, JsonElement, CancellationToken, Task<JsonNode>> _onRequest;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _calls = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _requests = new();
    private readonly SemaphoreSlim _writing = new(1, 1);
    private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _nextId;
    private volatile bool _stopping;
    private string _lastError = string.Empty;

    private readonly string _name;
    private readonly string _category;
    private readonly bool _acp;

    internal JsonRpcProcess(
        string name, string category, bool acp,
        Process process,
        Action<string, JsonElement> onNotification,
        Func<string, JsonElement, CancellationToken, Task<JsonNode>> onRequest)
    {
        _name = name;
        _category = category;
        _acp = acp;
        _process = process;
        _onNotification = onNotification;
        _onRequest = onRequest;
        _ = ReadAsync();
        _ = ReadErrorsAsync();
    }

    public bool IsRunning => !_exited.Task.IsCompleted;

    /// <summary>Completes when the process is gone, whatever the reason.</summary>
    public Task Exited => _exited.Task;

    public async Task<JsonElement> CallAsync(string method, JsonObject parameters, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref _nextId);
        var answer = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _calls[id] = answer;
        try
        {
            if (!IsRunning) throw Gone();
            await WriteAsync(new JsonObject { ["id"] = id, ["method"] = method, ["params"] = parameters }, ct).ConfigureAwait(false);
            return await answer.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally { _calls.TryRemove(id, out _); }
    }

    internal async Task WriteAsync(JsonObject message, CancellationToken ct = default)
    {
        if (_acp) message["jsonrpc"] = "2.0";
        await _writing.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _process.StandardInput.WriteLineAsync(message.ToJsonString().AsMemory(), ct).ConfigureAwait(false);
            await _process.StandardInput.FlushAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            DiagnosticLog.WriteFailure(_category, "write protocol", ex);
            throw Gone();
        }
        finally { _writing.Release(); }
    }

    private ExternalAgentException Gone() => new(string.IsNullOrWhiteSpace(_lastError)
        ? _name + " 已退出。"
        : _name + " 已退出：" + _lastError);

    private async Task ReadAsync()
    {
        try
        {
            var invalidFrameReported = false;
            await foreach (var line in NdJsonStreamReader.ReadAsync(_process.StandardOutput.BaseStream, CancellationToken.None).ConfigureAwait(false))
            {
                if (line.ParseError is not null)
                {
                    if (!invalidFrameReported) DiagnosticLog.Write(_category, "invalid protocol frame");
                    invalidFrameReported = true;
                    continue;
                }
                var message = line.Root;
                var method = message.Str("method");
                var parameters = message.Obj("params") ?? default;
                if (method is null) Settle(message);
                else if (message.TryGetProperty("id", out var id) && id.ValueKind is JsonValueKind.Number or JsonValueKind.String)
                    _ = AnswerAsync(id.GetRawText(), method, parameters);
                else
                {
                    if (method == "serverRequest/resolved" && parameters.Long("requestId") is { } resolved
                        && _requests.TryRemove(resolved.ToString(System.Globalization.CultureInfo.InvariantCulture), out var pending))
                        await pending.CancelAsync().ConfigureAwait(false);
                    _onNotification(method, parameters);
                }
            }
        }
        catch (Exception ex)
        {
            // Without a reader the process is of no use, and every call would hang.
            DiagnosticLog.WriteFailure(_category, "read protocol", ex);
            _lastError = ex.Message;
            _process.Kill(entireProcessTree: true);
        }
        finally
        {
            DiagnosticLog.WriteProcessEnd(_category, _process, _stopping);
            _exited.TrySetResult();
            foreach (var call in _calls.Values) call.TrySetException(Gone());
            foreach (var request in _requests.Values) await request.CancelAsync().ConfigureAwait(false);
        }
    }

    private void Settle(JsonElement message)
    {
        if (message.Long("id") is not { } id || !_calls.TryGetValue(id, out var call)) return;
        if (message.Obj("error") is { } error)
        {
            var messageText = error.Str("message") ?? _name + " 返回了错误。";
            if (_acp && error.Obj("data")?.Str("details") is { Length: > 0 } details)
                messageText += "：" + details;
            call.TrySetException(new ExternalAgentException(messageText));
        }
        else call.TrySetResult(message.TryGetProperty("result", out var result) ? result : default);
    }

    /// <summary>Answer a request from the server off the reading loop: an approval can
    /// wait for minutes, and the interrupt that ends the wait arrives on that loop.</summary>
    private async Task AnswerAsync(string id, string method, JsonElement parameters)
    {
        var resolved = _requests[id] = new CancellationTokenSource();
        try
        {
            var result = await _onRequest(method, parameters, resolved.Token).ConfigureAwait(false);
            if (_requests.TryRemove(id, out _)) await WriteAsync(new JsonObject { ["id"] = JsonNode.Parse(id), ["result"] = result }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { _requests.TryRemove(id, out _); }
        catch (Exception ex)
        {
            DiagnosticLog.WriteFailure(_category, "answer request", ex);
            _requests.TryRemove(id, out _);
            if (!IsRunning) return;
            await WriteAsync(new JsonObject
            {
                ["id"] = JsonNode.Parse(id),
                ["error"] = new JsonObject { ["code"] = ex is NotSupportedException ? -32601 : -32603, ["message"] = ex.Message }
            }).ConfigureAwait(false);
        }
    }

    private async Task ReadErrorsAsync()
    {
        while (await _process.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line)
            if (!string.IsNullOrWhiteSpace(line)) _lastError = line.Trim();
    }

    public async ValueTask DisposeAsync()
    {
        _stopping = true;
        if (_acp && IsRunning)
        {
            try { _process.StandardInput.Close(); }
            catch (IOException) { }
            await _exited.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        await _exited.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _process.Dispose();
    }
}
