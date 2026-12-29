using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using MolaGPT.Core.Sse;

namespace MolaGPT.Core.Chat.Agents.External;

/// <summary>The JSON-RPC connection to one <c>codex app-server</c> process.</summary>
internal sealed class CodexAppServer : IAsyncDisposable
{
    public const string ClientName = "molagpt";

    private readonly Process _process;
    private readonly Action<string, JsonElement> _onNotification;
    private readonly Func<string, JsonElement, CancellationToken, Task<JsonNode>> _onRequest;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _calls = new();
    private readonly ConcurrentDictionary<long, CancellationTokenSource> _requests = new();
    private readonly SemaphoreSlim _writing = new(1, 1);
    private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _nextId;
    private string _lastError = string.Empty;

    private CodexAppServer(
        Process process,
        Action<string, JsonElement> onNotification,
        Func<string, JsonElement, CancellationToken, Task<JsonNode>> onRequest)
    {
        _process = process;
        _onNotification = onNotification;
        _onRequest = onRequest;
    }

    public string? Version { get; private set; }
    public bool IsRunning => !_exited.Task.IsCompleted;

    /// <summary>Completes when the process is gone, whatever the reason.</summary>
    public Task Exited => _exited.Task;

    public static async Task<CodexAppServer> StartAsync(
        string executable,
        Action<string, JsonElement> onNotification,
        Func<string, JsonElement, CancellationToken, Task<JsonNode>> onRequest,
        CancellationToken ct)
    {
        var process = Process.Start(ExternalAgentLocator.StartInfo(executable, null, "app-server"))
            ?? throw new ExternalAgentException("无法启动 Codex。");
        var server = new CodexAppServer(process, onNotification, onRequest);
        _ = server.ReadAsync();
        _ = server.ReadErrorsAsync();
        try
        {
            var hello = await server.CallAsync("initialize", new JsonObject
            {
                ["clientInfo"] = new JsonObject { ["name"] = ClientName, ["title"] = "MolaGPT", ["version"] = "1" },
                ["capabilities"] = new JsonObject { ["experimentalApi"] = true }
            }, ct).ConfigureAwait(false);
            // "molagpt/0.177.3 (Windows 11; x86_64) …"
            server.Version = hello.Str("userAgent")?.Split('/', 2).ElementAtOrDefault(1)?.Split(' ')[0];
            await server.WriteAsync(new JsonObject { ["method"] = "initialized" }).ConfigureAwait(false);
            return server;
        }
        catch
        {
            await server.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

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

    private async Task WriteAsync(JsonObject message, CancellationToken ct = default)
    {
        await _writing.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _process.StandardInput.WriteLineAsync(message.ToJsonString().AsMemory(), ct).ConfigureAwait(false);
            await _process.StandardInput.FlushAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            throw Gone();
        }
        finally { _writing.Release(); }
    }

    private ExternalAgentException Gone() => new(string.IsNullOrWhiteSpace(_lastError)
        ? "Codex 已退出。"
        : "Codex 已退出：" + _lastError);

    private async Task ReadAsync()
    {
        try
        {
            await foreach (var line in NdJsonStreamReader.ReadAsync(_process.StandardOutput.BaseStream, CancellationToken.None).ConfigureAwait(false))
            {
                if (line.ParseError is not null) continue;
                var message = line.Root;
                var method = message.Str("method");
                var parameters = message.Obj("params") ?? default;
                if (method is null) Settle(message);
                else if (message.Long("id") is { } id) _ = AnswerAsync(id, method, parameters);
                else
                {
                    if (method == "serverRequest/resolved" && parameters.Long("requestId") is { } resolved
                        && _requests.TryRemove(resolved, out var pending))
                        await pending.CancelAsync().ConfigureAwait(false);
                    _onNotification(method, parameters);
                }
            }
        }
        catch (Exception ex)
        {
            // Without a reader the process is of no use, and every call would hang.
            _lastError = ex.Message;
            _process.Kill(entireProcessTree: true);
        }
        finally
        {
            _exited.TrySetResult();
            foreach (var call in _calls.Values) call.TrySetException(Gone());
            foreach (var request in _requests.Values) await request.CancelAsync().ConfigureAwait(false);
        }
    }

    private void Settle(JsonElement message)
    {
        if (message.Long("id") is not { } id || !_calls.TryGetValue(id, out var call)) return;
        if (message.Obj("error") is { } error) call.TrySetException(new ExternalAgentException(error.Str("message") ?? "Codex 返回了错误。"));
        else call.TrySetResult(message.TryGetProperty("result", out var result) ? result : default);
    }

    /// <summary>Answer a request from the server off the reading loop: an approval can
    /// wait for minutes, and the interrupt that ends the wait arrives on that loop.</summary>
    private async Task AnswerAsync(long id, string method, JsonElement parameters)
    {
        var resolved = _requests[id] = new CancellationTokenSource();
        try
        {
            var result = await _onRequest(method, parameters, resolved.Token).ConfigureAwait(false);
            if (_requests.TryRemove(id, out _)) await WriteAsync(new JsonObject { ["id"] = id, ["result"] = result }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { _requests.TryRemove(id, out _); }
        catch (Exception ex)
        {
            _requests.TryRemove(id, out _);
            if (!IsRunning) return;
            await WriteAsync(new JsonObject
            {
                ["id"] = id,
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
        try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        await _exited.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _process.Dispose();
    }
}
