using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using MolaGPT.Core.Chat.Tools;
using MolaGPT.Core.Models;
using DiagnosticLog = MolaGPT.Desktop.Services.DiagnosticLog;

namespace MolaGPT.Core.Chat.Agents.External;

/// <summary>One ACP connection per CLI. Sessions are closed independently so each
/// resume binds the current working directory, permissions and MCP endpoint.</summary>
internal sealed partial class AcpEngine(ExternalAgentKind kind, ProcessStartInfo? launch = null) : IExternalAgentEngine
{
    private bool DeepSeek => kind == ExternalAgentKind.DeepSeek;
    private string Name => ExternalAgents.NameOf(kind);
    private string ProbeDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MolaGPT", "agent-probes", ExternalAgents.Info(kind).Key);
    private readonly SemaphoreSlim _starting = new(1);
    private readonly ConcurrentDictionary<string, Action<JsonElement>> _updates = new();
    private readonly ConcurrentDictionary<string, Turn> _turns = new();
    private readonly ConcurrentDictionary<string, Turn> _sessions = new();
    private readonly Lock _routing = new();
    private readonly Dictionary<string, IdleSession> _idleSessions = [];
    private Action<ExternalAgentRun, Func<CancellationToken, Task>>? _startReply;
    public void AttachReplies(Action<ExternalAgentRun, Func<CancellationToken, Task>> start) => _startReply = start;

    private JsonRpcProcess? _server;
    private Timer? _idle;
    private bool _disposed;
    private int _users;
    private bool _vision;
    private bool _http;
    public ExternalAgentFeatures Features { get; private set; } = new(false, false, false, false, false);

    private ProcessStartInfo StartInfo()
    {
        var path = ExternalAgentLocator.Find(kind) ?? throw new ExternalAgentException($"未安装 {Name}。");
        var dir = Directory.CreateDirectory(ProbeDirectory).FullName;
        var start = ExternalAgentLocator.StartInfo(path, dir, DeepSeek ? ["--profile", "acp"] : ["acp"]);
        if (DeepSeek) start.Environment["DSH_PERMISSION_MODE"] = "workspace-write";
        return start;
    }

    private async Task<Lease> RentAsync(CancellationToken ct)
    {
        await _starting.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_server is not { IsRunning: true })
            {
                if (_server is not null) await _server.DisposeAsync().ConfigureAwait(false);
                lock (_routing) _idleSessions.Clear();
                var process = Process.Start(launch ?? StartInfo()) ?? throw new ExternalAgentException($"无法启动 {Name}。");
                var server = new JsonRpcProcess(Name, ExternalAgents.Info(kind).Key, true, process, Update, RequestAsync);
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(20));
                    var hello = await server.CallAsync("initialize", new()
                    {
                        ["protocolVersion"] = 1, ["clientCapabilities"] = new JsonObject(),
                        ["clientInfo"] = new JsonObject { ["name"] = "molagpt", ["version"] = "1" }
                    }, timeout.Token).ConfigureAwait(false);
                    if (hello.Long("protocolVersion") != 1 || hello.Obj("agentCapabilities") is not { } caps)
                        throw new ExternalAgentException($"{Name} 不支持 ACP v1。");
                    _vision = caps.Obj("promptCapabilities")?.True("image") == true;
                    _http = caps.Obj("mcpCapabilities")?.True("http") == true;
                    var sessions = caps.Obj("sessionCapabilities") ?? default;
                    if (sessions.Obj("resume") is null || sessions.Obj("close") is null)
                        throw new ExternalAgentException($"{Name} 不支持恢复或关闭会话，请更新程序。");
                    Features = Features with
                    {
                        TerminalSessions = !DeepSeek && caps.True("loadSession") && sessions.Obj("list") is not null,
                        ForkFromMessage = !DeepSeek && sessions.Obj("fork") is not null
                    };
                    _server = server;
                }
                catch
                {
                    await server.DisposeAsync().ConfigureAwait(false);
                    _server = null;
                    throw;
                }
            }
            Interlocked.Increment(ref _users);
            return new(this, _server);
        }
        finally { _starting.Release(); }
    }

    private sealed class Lease(AcpEngine engine, JsonRpcProcess server) : IDisposable
    {
        public JsonRpcProcess Server => server;
        public void Dispose()
        {
            if (Interlocked.Decrement(ref engine._users) == 0) engine.ScheduleIdle();
        }
    }

    private bool _background;
    public void SetBackgroundMode(bool background)
    {
        _background = background;
        if (background && _users == 0) ScheduleIdle();
    }

    private void ScheduleIdle()
    {
        lock (_routing)
        {
            if (_disposed) return;
            _idle ??= new Timer(_ => _ = StopAsync(false));
            // Background commands can still notify us while the window is hidden.
            var delay = _idleSessions.Count > 0 ? TimeSpan.FromMinutes(30)
                : _background ? TimeSpan.Zero : TimeSpan.FromMinutes(3);
            _idle.Change(delay, Timeout.InfiniteTimeSpan);
        }
    }

    private async Task StopAsync(bool disposing)
    {
        await _starting.WaitAsync().ConfigureAwait(false);
        try
        {
            JsonRpcProcess? server;
            lock (_routing)
            {
                if (!disposing && _users != 0) return;
                server = _server;
                _server = null;
                _idleSessions.Clear();
            }
            if (server is not null) await server.DisposeAsync().ConfigureAwait(false);
        }
        finally { _starting.Release(); }
    }

    public ValueTask DisposeAsync()
    {
        lock (_routing) { _disposed = true; _idle?.Dispose(); }
        return new(StopAsync(true));
    }

    private void Update(string method, JsonElement p)
    {
        if (method != "session/update" || p.Str("sessionId") is not { } id || p.Obj("update") is not { } u) return;
        lock (_routing)
        {
            if (DeepSeek && _idleSessions.TryGetValue(id, out var idle))
            {
                if (!idle.StartsReply(u)) return;
                _idleSessions.Remove(id);
                _startReply!(idle.Next, token => ContinueAsync(id, idle, token));
            }
            if (_updates.TryGetValue(id, out var receive)) receive(u);
        }
    }

    private Task<JsonNode> RequestAsync(string method, JsonElement p, CancellationToken ct)
    {
        if (method != "session/request_permission") throw new NotSupportedException(method);
        return p.Str("sessionId") is { } id && _sessions.TryGetValue(id, out var turn)
            ? turn.ApproveAsync(p, ct) : Task.FromResult<JsonNode>(Turn.Cancelled());
    }

    private static JsonObject Params(string folder, string? id, AgentMcpEndpoint? mcp)
    {
        var servers = new JsonArray();
        if (mcp is not null)
            servers.Add(new JsonObject
            {
                ["name"] = "molagpt", ["type"] = "http", ["url"] = mcp.Url,
                ["headers"] = new JsonArray(mcp.Headers.Select(pair => (JsonNode)new JsonObject
                {
                    ["name"] = pair.Key, ["value"] = pair.Value?.DeepClone()
                }).ToArray())
            });
        var data = new JsonObject { ["cwd"] = folder, ["mcpServers"] = servers };
        if (id != null) data["sessionId"] = id;
        return data;
    }

    private static async Task CloseAsync(JsonRpcProcess server, string id)
    {
        if (!server.IsRunning) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try { await server.CallAsync("session/close", new() { ["sessionId"] = id }, timeout.Token).ConfigureAwait(false); }
        catch (Exception ex) { DiagnosticLog.WriteFailure("external", "ACP session close", ex); }
    }

    public async Task<(ExternalAgentStatus Status, IReadOnlyList<ProviderModel> Models)> ProbeAsync(CancellationToken ct)
    {
        if (ExternalAgentLocator.Find(kind) is not { } path) return (new(ExternalAgentAvailability.NotInstalled), []);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        var token = timeout.Token;
        var (exit, output) = await ExternalAgentLocator.RunAsync(path, token, "--version").ConfigureAwait(false);
        if (exit != 0) throw new ExternalAgentException($"无法读取 {Name} 版本。");
        var version = output.Split(['\r','\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
        if (!DeepSeek)
        {
            var login = await ExternalAgentLocator.RunAsync(path, token, "login", "--status").ConfigureAwait(false);
            if (login.ExitCode == 1) return (new(ExternalAgentAvailability.SignedOut, version, path), []);
            if (login.ExitCode != 0) throw new ExternalAgentException("无法检测 Antigravity 的登录状态。");
        }
        using var lease = await RentAsync(token).ConfigureAwait(false);
        var server = lease.Server;
        var dir = Directory.CreateDirectory(ProbeDirectory).FullName;
        // agy omits empty sessions from session/list. Remember only the ID of
        // our own disposable probe, never a conversation selected by the user.
        var marker = Path.Combine(dir, "probe-session");
        string? id = null;
        if (!DeepSeek && File.Exists(marker))
            id = (await File.ReadAllTextAsync(marker, token).ConfigureAwait(false)).Trim();
        if (DeepSeek)
        {
            var list = await server.CallAsync("session/list", new() { ["cwd"] = dir }, token).ConfigureAwait(false);
            id = list.Array("sessions")?.EnumerateArray().FirstOrDefault(s =>
                string.Equals(s.Str("cwd"), dir, StringComparison.OrdinalIgnoreCase)).Str("sessionId");
        }
        var previous = id;
        JsonElement response = default;
        if (!string.IsNullOrEmpty(id))
        {
            try { response = await server.CallAsync("session/resume", Params(dir, id, null), token).ConfigureAwait(false); }
            catch (ExternalAgentException ex) when (ex.Message.Contains("Session not found", StringComparison.OrdinalIgnoreCase)
                || ex.Message.Contains("session is not resumable", StringComparison.OrdinalIgnoreCase))
            {
                id = null;
            }
        }
        if (string.IsNullOrEmpty(id))
        {
            response = await server.CallAsync("session/new", Params(dir, null, null), token).ConfigureAwait(false);
            id = response.Str("sessionId") ?? throw new ExternalAgentException($"{Name} 未返回会话编号。");
        }
        try
        {
            if (!DeepSeek && previous != id) await File.WriteAllTextAsync(marker, id, token).ConfigureAwait(false);
            var models = await ModelsAsync(server, id, response, token).ConfigureAwait(false);
            if (models.Count == 0) throw new ExternalAgentException($"{Name} 未返回可用模型。");
            return (new(ExternalAgentAvailability.Ready, version, path), models);
        }
        finally { await CloseAsync(server, id).ConfigureAwait(false); }
    }

    private static JsonElement Option(JsonElement r, string id) =>
        r.Array("configOptions")?.EnumerateArray().FirstOrDefault(o => o.Str("id") == id) ?? default;

    private static IEnumerable<JsonElement> Choices(JsonElement option)
    {
        if (option.Array("options") is not { } options) yield break;
        foreach (var choice in options.EnumerateArray())
            if (choice.Array("options") is { } nested)
            {
                foreach (var value in nested.EnumerateArray()) yield return value;
            }
            else yield return choice;
    }

    private string ModelId(string value)
    {
        if (!DeepSeek) return value;
        using var doc = JsonDocument.Parse(value);
        var pair = doc.RootElement;
        return $"{pair[0].GetString()}/{pair[1].GetString()}";
    }

    private async Task<List<ProviderModel>> ModelsAsync(JsonRpcProcess server, string session, JsonElement r, CancellationToken ct)
    {
        var modes = Choices(Option(r, "mode")).Select(o => o.Str("value")).ToArray();
        Features = Features with { PlanMode = modes.Contains("plan"), AutoReview = modes.Contains("auto") };
        var model = Option(r, "model");
        var original = model.Str("currentValue");
        var result = new List<ProviderModel>();
        foreach (var entry in Choices(model).OrderByDescending(o => o.Str("value") == original))
        {
            if (entry.Str("value") is not { } raw) continue;
            var id = ModelId(raw);
            var name = entry.Str("name") ?? id;
            if (DeepSeek)
                name += " · " + (id.Split('/')[0] switch
                {
                    "deepseek-account" => "账号", "deepseek-official" => "API Key", var provider => provider
                });
            // The option applies only to the selected model. Switch on the
            // dedicated probe session, never on an active conversation.
            var config = r;
            if (!DeepSeek && raw != original)
            {
                try
                {
                    config = await SetModelAsync(raw).ConfigureAwait(false);
                    if (Option(config, "model").Str("currentValue") != raw) continue;
                }
                catch (ExternalAgentException ex) when (server.IsRunning)
                {
                    DiagnosticLog.WriteFailure("antigravity", $"probe model {id}", ex);
                    continue;
                }
            }
            var effort = Option(config, DeepSeek ? "reasoning_effort" : "thought_level");
            var levels = Choices(effort).Select(o => o.Str("value")).OfType<string>().ToArray();
            result.Add(new(id, name, SupportsVision: _vision, SupportsReasoningEffort: levels.Length > 0,
                ThinkingConfig: ExternalAgentProvider.Efforts(ThinkingParamKind.OpenAiReasoningEffort,
                    levels, effort.Str("currentValue"))));
        }
        if (!DeepSeek && original != null && result.Count > 1)
            await SetModelAsync(original).ConfigureAwait(false);
        return result;

        Task<JsonElement> SetModelAsync(string value) => server.CallAsync("session/set_config_option", new()
        {
            ["sessionId"] = session, ["configId"] = "model", ["value"] = value
        }, ct);
    }

    private async Task<JsonElement> ConfigureAsync(Turn turn, JsonElement config, CancellationToken ct)
    {
        var run = turn.Run;
        var model = Option(config, "model");
        if (run.ModelId != ExternalAgents.DefaultModelId)
        {
            var raw = Choices(model).Select(c => c.Str("value")).OfType<string>()
                .FirstOrDefault(v => ModelId(v) == run.ModelId)
                ?? throw new ExternalAgentException("此会话已无法使用所选模型，请重新选择。");
            if (raw != model.Str("currentValue"))
                config = await turn.SetAsync("model", raw, ct).ConfigureAwait(false);
        }
        var effort = Option(config, DeepSeek ? "reasoning_effort" : "thought_level");
        if (run.Effort is { Length: > 0 } level && level != effort.Str("currentValue")
            && Choices(effort).Any(c => c.Str("value") == level))
            config = await turn.SetAsync(effort.Str("id")!, level, ct).ConfigureAwait(false);
        if (!DeepSeek)
        {
            var modes = Choices(Option(config, "mode")).Select(o => o.Str("value")).ToArray();
            Features = Features with { PlanMode = modes.Contains("plan"), AutoReview = modes.Contains("auto") };
            turn.Auto = Features.AutoReview;
            if (run.PlanMode && !Features.PlanMode) throw new ExternalAgentException("此会话不支持计划模式。");
            await turn.ModeAsync(run.Mode, ct).ConfigureAwait(false);
        }
        return config;
    }
}
