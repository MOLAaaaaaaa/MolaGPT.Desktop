using DiagnosticLog = MolaGPT.Desktop.Services.DiagnosticLog;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using MolaGPT.Core.Sse;

namespace MolaGPT.Core.Chat.Agents.External;

/// <summary>One <c>claude</c> process talking stream-json: messages one way, events the
/// other, and control requests both ways.</summary>
internal sealed class ClaudeProcess : IAsyncDisposable
{
    private readonly Process _process;
    private readonly Action<JsonElement> _onMessage;
    private readonly Func<JsonElement, CancellationToken, Task<JsonObject>> _onPermission;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _calls = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _requests = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _writing = new(1, 1);
    private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _stopping;
    private string _lastError = string.Empty;

    private ClaudeProcess(Process process, Action<JsonElement> onMessage, Func<JsonElement, CancellationToken, Task<JsonObject>> onPermission)
    {
        _process = process;
        _onMessage = onMessage;
        _onPermission = onPermission;
    }

    public bool IsRunning => !_exited.Task.IsCompleted;
    public Task Exited => _exited.Task;

    public static ClaudeProcess Start(
        string executable,
        string? workingDirectory,
        IEnumerable<string> arguments,
        Action<JsonElement> onMessage,
        Func<JsonElement, CancellationToken, Task<JsonObject>> onPermission)
    {
        string[] all =
        [
            "-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose",
            "--include-partial-messages", "--permission-prompt-tool", "stdio", .. arguments
        ];
        var process = Process.Start(ExternalAgentLocator.StartInfo(executable, workingDirectory, all))
            ?? throw new ExternalAgentException("无法启动 Claude Code。");
        DiagnosticLog.Write("claude", $"started pid={process.Id}");
        var claude = new ClaudeProcess(process, onMessage, onPermission);
        _ = claude.ReadAsync();
        _ = claude.ReadErrorsAsync();
        return claude;
    }

    public Task SendUserAsync(string uuid, JsonArray content) => WriteAsync(new JsonObject
    {
        ["type"] = "user",
        ["session_id"] = "",
        ["parent_tool_use_id"] = null,
        ["uuid"] = uuid,
        ["message"] = new JsonObject { ["role"] = "user", ["content"] = content }
    });

    public async Task<JsonElement> ControlAsync(JsonObject request, CancellationToken ct)
    {
        var id = Guid.NewGuid().ToString("N");
        var answer = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _calls[id] = answer;
        try
        {
            if (!IsRunning) throw Gone();
            await WriteAsync(new JsonObject { ["type"] = "control_request", ["request_id"] = id, ["request"] = request }, ct).ConfigureAwait(false);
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
            DiagnosticLog.WriteFailure("claude", "write protocol", ex);
            throw Gone();
        }
        finally { _writing.Release(); }
    }

    public ExternalAgentException Gone() => new(string.IsNullOrWhiteSpace(_lastError)
        ? "Claude Code 已退出。"
        : "Claude Code 已退出：" + _lastError);

    private async Task ReadAsync()
    {
        try
        {
            var invalidFrameReported = false;
            await foreach (var line in NdJsonStreamReader.ReadAsync(_process.StandardOutput.BaseStream, CancellationToken.None).ConfigureAwait(false))
            {
                if (line.ParseError is not null)
                {
                    if (!invalidFrameReported) DiagnosticLog.Write("claude", "invalid protocol frame");
                    invalidFrameReported = true;
                    continue;
                }
                var message = line.Root;
                switch (message.Str("type"))
                {
                    case "control_response" when message.Obj("response") is { } response:
                        if (response.Str("request_id") is not { } id || !_calls.TryGetValue(id, out var call)) break;
                        if (response.Str("subtype") == "error") call.TrySetException(new ExternalAgentException(response.Str("error") ?? "Claude Code 返回了错误。"));
                        else call.TrySetResult(response.Obj("response") ?? default);
                        break;
                    case "control_request" when message.Str("request_id") is { } requestId && message.Obj("request") is { } request:
                        _ = AnswerAsync(requestId, request);
                        break;
                    case "control_cancel_request" when message.Str("request_id") is { } withdrawn:
                        if (_requests.TryRemove(withdrawn, out var pending)) await pending.CancelAsync().ConfigureAwait(false);
                        break;
                    default:
                        _onMessage(message);
                        break;
                }
            }
        }
        catch (Exception ex)
        {
            // Without a reader the process is of no use, and every call would hang.
            DiagnosticLog.WriteFailure("claude", "read protocol", ex);
            _lastError = ex.Message;
            _process.Kill(entireProcessTree: true);
        }
        finally
        {
            // Give the last line on stderr, usually the reason, time to arrive.
            await Task.Delay(100).ConfigureAwait(false);
            DiagnosticLog.WriteProcessEnd("claude", _process, _stopping);
            _exited.TrySetResult();
            foreach (var call in _calls.Values) call.TrySetException(Gone());
            foreach (var request in _requests.Values) await request.CancelAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Answered off the reading loop: an approval can wait for minutes, and the
    /// events that end the wait arrive on that loop.</summary>
    private async Task AnswerAsync(string id, JsonElement request)
    {
        var withdrawn = _requests[id] = new CancellationTokenSource();
        JsonObject response;
        try
        {
            if (request.Str("subtype") != "can_use_tool") throw new NotSupportedException($"{request.Str("subtype")} is not supported.");
            response = new JsonObject
            {
                ["subtype"] = "success",
                ["request_id"] = id,
                ["response"] = await _onPermission(request, withdrawn.Token).ConfigureAwait(false)
            };
        }
        catch (OperationCanceledException)
        {
            _requests.TryRemove(id, out _);
            return;
        }
        catch (Exception ex)
        {
            DiagnosticLog.WriteFailure("claude", "answer request", ex);
            response = new JsonObject { ["subtype"] = "error", ["request_id"] = id, ["error"] = ex.Message };
        }
        if (_requests.TryRemove(id, out _) && IsRunning)
            await WriteAsync(new JsonObject { ["type"] = "control_response", ["response"] = response }).ConfigureAwait(false);
    }

    private async Task ReadErrorsAsync()
    {
        while (await _process.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line)
            if (!string.IsNullOrWhiteSpace(line)) _lastError = line.Trim();
    }

    public async ValueTask DisposeAsync()
    {
        _stopping = true;
        try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        await _exited.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _process.Dispose();
    }
}
