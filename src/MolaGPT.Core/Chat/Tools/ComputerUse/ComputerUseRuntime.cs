using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using MolaGPT.Core.Chat.Attachments;
using MolaGPT.Core.Chat.LocalTools;
using MolaGPT.Core.Chat.Tools.Mcp;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace MolaGPT.Core.Chat.Tools.ComputerUse;

/// <summary>
/// Re-encodes a screenshot at identical pixel dimensions (never resizing, so
/// driver pixel coordinates stay 1:1) to keep payload size under budget.
/// </summary>
public delegate (byte[] Bytes, string MimeType, int Width, int Height)? ComputerUseImageReencoder(
    byte[] rawBytes,
    string detectedMime,
    int maxBytes);

public sealed record ComputerUseProbeResult(
    bool Success,
    string? Version,
    int ToolCount,
    string? Error = null);

/// <summary>
/// Manages the dedicated direct-stdio Cua Driver MCP process for Computer Use.
/// Kept completely separate from user-configured <see cref="McpClientManager"/>
/// servers: strict environment isolation, immutable YAML policy, global single-
/// desktop execution serialization, true process-tree cancellation, and native
/// multimodal screenshot handling.
/// </summary>
public sealed class ComputerUseRuntime : IAsyncDisposable
{
    private const int ReencodeThresholdBytes = 150_000;
    private const int RawScreenshotHardCapBytes = 12 * 1024 * 1024;
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan FastAbortGrace = TimeSpan.FromMilliseconds(250);

    private static readonly string[] ScrubbedEnvironmentVariables =
    [
        "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "NO_PROXY",
        "OPENAI_API_KEY", "ANTHROPIC_API_KEY", "GEMINI_API_KEY", "GOOGLE_API_KEY",
        "CUA_*",
    ];

    private static readonly JsonSerializerOptions ResultJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly ComputerUseGuard _guard;
    private readonly ComputerUseImageReencoder? _reencodeImage;
    private readonly Action<string>? _log;

    // Serializes all desktop execution across conversations so two turns never
    // compete for the same desktop windows/focus.
    private readonly SemaphoreSlim _desktopGate = new(1, 1);
    private readonly ComputerUseDelivery _delivery = new();
    // A lost response may outlive the turn that dispatched it.
    private readonly ConcurrentDictionary<(string? Conversation, int? Pid, long? Window), byte> _needsRead = new();

    // Protects _session creation/replacement.
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private ManagedSession? _session;
    private readonly Timer _idle;
    private long _lastUse;
    private static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(5);
    private string? _activeConversationId;
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _conversationCancels = new(StringComparer.Ordinal);
    private int _disposed;

    public ComputerUseRuntime(
        ComputerUseGuard guard,
        ComputerUseImageReencoder? reencodeImage = null,
        Action<string>? log = null)
    {
        _idle = new Timer(_ => _ = TrimIdleAsync());
        _guard = guard;
        _reencodeImage = reencodeImage;
        _log = log;
    }

    public Func<ComputerUseOperation, CancellationToken, Task<bool>>? WaitForForegroundAsync { get; set; }
    public Func<ComputerUseOperation, bool>? IsForegroundBusy { get; set; }
    public Func<ComputerUseOperation, Task>? BeforeOperationAsync { get; set; }
    public Action<ComputerUseOperation, (int X, int Y)?, bool>? AfterOperation { get; set; }

    public Func<string, string, ComputerUseTurn, RestoredWindow?>? RestoreWindow { get; set; }

    public Func<ToolResultImage, int, int, byte[]?>? FullPreview { get; init; }
    public Func<ToolResultImage, int, int, byte[]?>? ClickPreview { get; init; }
    public Func<int, long, (long Window, string Title)?>? BlockingDialog { get; init; }
    public Func<ToolResultImage, ToolResultImage, int, int, bool, bool>? SameClickTarget { get; init; }
    public (int Width, int Height) DragThreshold { get; set; }

    internal ComputerUseGuard.ApprovalPlan CheckPointer(ComputerUseGuard.ApprovalPlan plan, ComputerUseTurn? turn)
    {
        var args = JsonNode.Parse(plan.SanitizedArgumentsJson)!.AsObject();
        var frame = turn?.LastFrame;
        if (frame?.Pid != plan.TargetPid || frame?.Window != plan.TargetWindow || frame?.PauseVersion != turn?.PauseVersion)
            frame = null;
        if (!plan.PointClick && !plan.ReviewPoint)
        {
            // Distances are in screenshot pixels. A gesture inside the system drag
            // rectangle can fire a click instead. Never turn it into a click here.
            if (args["from_zoom"]?.GetValueKind() != JsonValueKind.True
                && args["from_x"] is JsonValue x1 && x1.TryGetValue<double>(out var left)
                && args["from_y"] is JsonValue y1 && y1.TryGetValue<double>(out var top)
                && args["to_x"] is JsonValue x2 && x2.TryGetValue<double>(out var right)
                && args["to_y"] is JsonValue y2 && y2.TryGetValue<double>(out var bottom))
            {
                var scale = frame?.Scale ?? 1;
                if (Math.Abs(left - right) * 2 < DragThreshold.Width * scale
                    && Math.Abs(top - bottom) * 2 < DragThreshold.Height * scale)
                    return plan with { Refusal = "未执行。起点和终点过近，可能触发单击。请重新查看窗口，勿用微小拖动模拟点击或长按。" };
            }
            return plan;
        }
        if (frame is null || ClickPreview is null)
            return plan;
        if (args["capture_id"] is { } capture && capture.ToString() != frame.CaptureId)
            return plan with { Refusal = "未执行。截图已更新，请重新查看窗口。" };
        if (args["x"] is not JsonValue x || !x.TryGetValue<int>(out var px)
            || args["y"] is not JsonValue y || !y.TryGetValue<int>(out var py))
            return plan;
        if (plan.ReviewPoint && args["from_zoom"]?.GetValueKind() == JsonValueKind.True)
        {
            // Review and deliver the very same window pixel. A recheck takes a fresh
            // full capture and can invalidate the driver's previous zoom transform.
            if (turn?.Zoom is not { } z || (uint)px >= z.Width || (uint)py >= z.Height)
                return plan with { Refusal = "放大图已失效，请重新读取窗口截图并使用整窗坐标。" };
            px = z.Left + (int)((long)px * (z.Right - z.Left) / z.Width);
            py = z.Top + (int)((long)py * (z.Bottom - z.Top) / z.Height);
            args.Remove("from_zoom");
            args["x"] = px;
            args["y"] = py;
            plan = plan with
            {
                SanitizedArgumentsJson = args.ToJsonString(ResultJson),
                Facts = plan.Facts?.Select(f => f.Label == "位置" ? new ComputerFact("位置", $"({px}, {py})") : f).ToArray()
            };
        }
        if (plan.PointClick && SameClickTarget is not null && turn?.RepeatedClick(frame, px, py, SameClickTarget) is { } reason)
            return plan with { Refusal = reason };
        if (!plan.ReviewPoint)
            return plan with { ReviewedFrame = frame, Point = (px, py) };
        var preview = ClickPreview(frame.Image, px, py);
        if (preview is null) return plan with { Refusal = "未执行。点击位置超出截图，请重新查看窗口。" };
        return plan with { ReviewedFrame = frame, Point = (px, py), Preview = preview };
    }

    public int? CurrentDriverPid => _session is { Process.HasExited: false } session ? session.Process.ProcessId : null;

    public async Task TrimIdleAsync(bool background = false)
    {
        if (Volatile.Read(ref _disposed) != 0 || !_desktopGate.Wait(0)) return;
        try
        {
            if (_session is not { } session) return;
            var remaining = IdleLimit - Stopwatch.GetElapsedTime(_lastUse);
            if (!background && remaining > TimeSpan.Zero)
            {
                ScheduleIdle(remaining + TimeSpan.FromMilliseconds(1));
                return;
            }
            await ResetSessionAsync(session, FastAbortGrace).ConfigureAwait(false);
        }
        finally { _desktopGate.Release(); }
    }

    private void ScheduleIdle(TimeSpan delay)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try { _idle.Change(delay, Timeout.InfiniteTimeSpan); }
        catch (ObjectDisposedException) { }
    }

    private void ReleaseDesktop()
    {
        try
        {
            if (_session is not null && Volatile.Read(ref _disposed) == 0)
            {
                _lastUse = Stopwatch.GetTimestamp();
                ScheduleIdle(IdleLimit);
            }
        }
        finally { _desktopGate.Release(); }
    }

    /// <summary>
    /// Non-interactive installation/health probe: checks <c>--version</c>, opens
    /// a temporary direct stdio MCP session under the exact v1 YAML policy,
    /// verifies all 18 allowlisted tools are exposed (and nothing extra), then
    /// tears the process tree down cleanly.
    /// </summary>
    public async Task<ComputerUseProbeResult> ProbeAsync(
        string driverExecutablePath,
        string isolatedHomeDirectory,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(driverExecutablePath) || !File.Exists(driverExecutablePath))
            return new ComputerUseProbeResult(false, null, 0, "未找到 cua-driver.exe。");

        string? version;
        try
        {
            version = await ReadVersionAsync(driverExecutablePath, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new ComputerUseProbeResult(false, null, 0, "无法执行 cua-driver.exe --version：" + ex.Message);
        }

        ManagedSession? probeSession = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(ConnectTimeout);
            probeSession = await StartSessionAsync(driverExecutablePath, isolatedHomeDirectory, timeout.Token)
                .ConfigureAwait(false);
            var tools = await ReadAllowlistedToolsAsync(probeSession.Client, timeout.Token).ConfigureAwait(false);
            CacheSchemas(driverExecutablePath, isolatedHomeDirectory, tools);
            return new ComputerUseProbeResult(true, version, tools.Count);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new ComputerUseProbeResult(false, version, 0, ex.Message);
        }
        finally
        {
            if (probeSession is not null)
                await probeSession.ForceDisposeAsync(FastAbortGrace).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Returns the curated OpenAI-format tool definitions (<c>computer_*</c>)
    /// from the installed driver's cached schemas, with host-stripped parameters.
    /// </summary>
    public async Task<IReadOnlyList<object>> GetToolDefinitionsAsync(
        ComputerUseOptions options,
        CancellationToken ct)
    {
        if (!options.Enabled
            || string.IsNullOrWhiteSpace(options.DriverExecutablePath)
            || !File.Exists(options.DriverExecutablePath))
        {
            return Array.Empty<object>();
        }

        try
        {
            var exe = options.DriverExecutablePath;
            var home = HomeDirectory(options, exe);
            await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_session is { } live && live.ExecutablePath == exe && live.IsolatedHome == home)
                    return live.ToolDefinitions;
                var cache = SchemaPath(home);
                if (File.Exists(cache))
                {
                    try
                    {
                        var stored = JsonSerializer.Deserialize<SchemaCache>(await File.ReadAllBytesAsync(cache, ct).ConfigureAwait(false));
                        if (stored?.Driver == DriverKey(exe) && stored.Schemas is { } schemas
                            && ComputerUseOptions.AllowedDriverToolSet.SetEquals(schemas.Keys)
                            && schemas.Values.All(v => v.ValueKind == JsonValueKind.Object))
                            return schemas.Select(pair => BuildSanitizedToolDefinition(pair.Key, pair.Value)).Append(WaitDefinition).ToArray();
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                    {
                        _log?.Invoke($"[computer-use] 读取工具缓存失败：{ex.Message}");
                    }
                }

                // Older installations have no cache yet. Discovery alone never owns a persistent driver.
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(ConnectTimeout);
                var probe = await StartSessionAsync(exe, home, timeout.Token).ConfigureAwait(false);
                try
                {
                    var tools = await ReadAllowlistedToolsAsync(probe.Client, timeout.Token).ConfigureAwait(false);
                    CacheSchemas(exe, home, tools);
                    return Definitions(tools);
                }
                finally { await probe.ForceDisposeAsync(FastAbortGrace).ConfigureAwait(false); }
            }
            finally { _lifecycleGate.Release(); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[computer-use] 启动或枚举驱动工具失败：{ex.Message}");
            return Array.Empty<object>();
        }
    }

    /// <summary>
    /// Refreshes the conversation's verified window cache via a lightweight
    /// driver <c>list_windows</c> call before asking the user to approve an
    /// unfamiliar target pid/window.
    /// </summary>
    public async Task RefreshWindowsAsync(
        ComputerUseOptions options,
        string? conversationId,
        int? filterPid,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) return;
        await _desktopGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var session = await EnsureSessionAsync(options, ct).ConfigureAwait(false);
            var args = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["session"] = ComputerUseOptions.BuildSessionId(conversationId),
            };
            if (filterPid is > 0)
            {
                args["pid"] = filterPid.Value;
                args["on_screen_only"] = false;
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var result = await CallWithAbortAsync(session, "list_windows", args, conversationId, timeout.Token)
                .ConfigureAwait(false);
            if (result.IsError != true)
                _guard.ObserveDriverOutput(conversationId, "list_windows", result.StructuredContent, ExtractText(result), filterPid);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[computer-use] 刷新窗口列表失败：{ex.Message}");
        }
        finally
        {
            ReleaseDesktop();
        }
    }

    private void InvalidateWindow(string? conversationId, int pid, long window)
    {
        _guard.InvalidateWindow(conversationId, pid, window);
        _needsRead.TryRemove((conversationId, pid, window), out _);
        _delivery.ClearWindow(conversationId, pid, window);
    }

    private async Task<bool> VerifyRestoredWindowAsync(ManagedSession session, string? conversationId,
        RestoredWindow restored, CancellationToken ct)
    {
        var list = new Dictionary<string, object?> { ["session"] = ComputerUseOptions.BuildSessionId(conversationId),
            ["pid"] = restored.Pid, ["on_screen_only"] = false };
        // ShowWindowAsync queues the change on the owner thread. Only the driver can validate the HWND.
        for (var attempt = 0; attempt < 10; attempt++)
        {
            if (attempt > 0) await Task.Delay(100, ct).ConfigureAwait(false);
            var result = await CallWithAbortAsync(session, "list_windows", list, conversationId, ct).ConfigureAwait(false);
            if (result.IsError == true) return false;
            if (result.StructuredContent is { ValueKind: JsonValueKind.Object } data
                && data.TryGetProperty("windows", out var windows) && windows.ValueKind == JsonValueKind.Array
                && windows.EnumerateArray().Any(w => w.TryGetProperty("window_id", out var id) && id.ToString() == restored.Window.ToString()
                    && w.TryGetProperty("pid", out var owner) && owner.ToString() == restored.Pid.ToString()
                    && w.TryGetProperty("minimized", out var min) && min.ValueKind == JsonValueKind.False))
            {
                _guard.ObserveDriverOutput(conversationId, "list_windows", data, null, restored.Pid);
                _needsRead[(conversationId, restored.Pid, restored.Window)] = 0;
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Executes a validated, already-approved Computer Use tool call under the
    /// global desktop serialization lock with true process-tree cancellation.
    /// </summary>
    private static bool IsWriteTool(string driverTool) =>
        driverTool is not ("list_apps" or "list_windows" or "get_window_state" or "verify_state" or "zoom");

    public void ReleaseForeground(ComputerUseTurn turn) => _delivery.ClearConversation(turn.ConversationId, turn);

    public string? CheckForeground(ComputerUseTurn? turn, string driverTool, int? pid, long? windowId) =>
        _delivery.CheckForeground(turn, driverTool, pid, windowId);

    public string? CheckFreshReadRequired(
        string driverTool,
        string? conversationId,
        ComputerUseGuard.ApprovalPlan plan)
    {
        if (!IsWriteTool(driverTool)) return null;
        return _needsRead.ContainsKey((conversationId, plan.TargetPid, plan.TargetWindow))
            ? driverTool == "launch_app"
                ? "启动结果未确认，请先重新列出应用或窗口。"
                : "上次操作结果未确认，请先用 computer_get_window_state 重新读取目标窗口。"
            : null;
    }

    public async Task<ToolExecutionResult> ExecuteAsync(
        string driverTool,
        string sanitizedArgumentsJson,
        ComputerUseOptions options,
        ChatToolContext context,
        LocalToolOptions localOptions,
        CancellationToken ct,
        long? waitedMs = null,
        ComputerUseGuard.ApprovalPlan? plan = null)
    {
        var conversationId = context.Request.ConversationId;
        var convCts = GetOrCreateConversationCts(conversationId);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, convCts.Token);
        var callTimeout = TimeSpan.FromSeconds(Math.Clamp(options.CallTimeoutSeconds, 10, 120));
        var turn = context.DesktopTurn;
        var operation = turn is not null && plan is not null
            ? new ComputerUseOperation(turn, plan.RestorePath is null ? driverTool : "restore_window", plan.TargetPid, plan.TargetWindow,
                plan.AppLabel, plan.Foreground, convCts.Token, plan.ElementOffset) : null;
        var pauseVersion = turn?.PauseVersion;
        var target = (conversationId, plan?.TargetPid, plan?.TargetWindow);
        var writes = IsWriteTool(driverTool);
        ToolExecutionResult Interrupted(ComputerUseOperation op)
        {
            if (writes) _needsRead[target] = 0;
            return new ToolExecutionResult(FormatFailure(driverTool, "用户正在操作或窗口已变化，本次未执行。请重新读取目标窗口，勿沿用旧控件或坐标。"));
        }
        while (true)
        {
            if (turn is not null) await turn.WaitAsync(linked.Token).ConfigureAwait(false);
            if (operation is { Foreground: true })
            {
                if (plan?.RestorePath is null && _delivery.CheckForeground(turn, operation.Tool, operation.Pid, operation.WindowId) is { } refusal)
                    return new ToolExecutionResult(FormatFailure(driverTool, refusal));
                if (WaitForForegroundAsync is { } wait && !await wait(operation, linked.Token).ConfigureAwait(false))
                    return Interrupted(operation);
            }
            await _desktopGate.WaitAsync(linked.Token).ConfigureAwait(false);
            if (turn?.Paused != true) break;
            ReleaseDesktop();
        }
        linked.CancelAfter(callTimeout);
        ManagedSession? session = null;
        try
        {
            _activeConversationId = conversationId;
            var args = ParseArguments(sanitizedArgumentsJson);
            // Request frames in the same read. Keep the extra UIA data out of model context.
            var overlayFrames = driverTool == "get_window_state" && args.GetValueOrDefault("include_accessibility_tree") is not JsonElement { ValueKind: JsonValueKind.False }
                && args.GetValueOrDefault("tree_format")?.ToString() is null or "markdown";
            if (overlayFrames) args["tree_format"] = "both";
            if (operation is { Foreground: true } && operation.Turn.PauseVersion != pauseVersion)
                return Interrupted(operation);
            if (writes && _needsRead.ContainsKey(target))
                return new ToolExecutionResult(FormatFailure(driverTool, driverTool == "launch_app"
                    ? "启动结果未确认，请先重新列出应用或窗口。"
                    : "上次操作结果未确认，请先用 computer_get_window_state 重新读取目标窗口。"));
            string? query = null;
            var offset = 0;
            if (driverTool == "list_apps")
            {
                if (args.Remove("query", out var search)) query = search?.ToString()?.Trim();
                if (args.Remove("offset", out var start)) int.TryParse(start?.ToString(), out offset);
            }
            session = await EnsureSessionAsync(options, linked.Token).ConfigureAwait(false);
            var dependsOnDriverState = writes || driverTool == "zoom"
                || args.ContainsKey("since") || args.ContainsKey("element_token") || args.ContainsKey("capture_id");
            if (dependsOnDriverState && plan is not null && !_guard.IsCurrent(plan))
                return new ToolExecutionResult(FormatFailure(driverTool, "驱动已重置，请重新读取窗口。"));
            CallToolResult result;
            string rawText;
            (int X, int Y)? clickPoint = null;
            var succeeded = false;
            var autoScreenshot = false;
            var previousFrame = turn?.LastFrame;
            (long Window, string Title)? dialog = null;
            CallToolResult? initialEmptyRead = null;
            string? initialEmptyRawText = null;
            try
            {
                if (operation is not null && BeforeOperationAsync is { } before)
                    await before(operation).WaitAsync(linked.Token).ConfigureAwait(false);
                linked.Token.ThrowIfCancellationRequested();
                if (turn?.Paused == true)
                    return new ToolExecutionResult(FormatFailure(driverTool, "计算机使用已暂停，本次操作未执行。"));
                if (operation is { Foreground: true } && (operation.Turn.PauseVersion != pauseVersion || IsForegroundBusy?.Invoke(operation) == true))
                    return Interrupted(operation);
                if (plan?.ReviewedFrame is { } frame && (!ReferenceEquals(turn?.LastFrame, frame)
                    || frame.PauseVersion != pauseVersion
                    || (plan.Preview is not null && !await RecheckPointAsync(session, args, options, conversationId, frame, plan.Point, driverTool, linked.Token).ConfigureAwait(false))
                    || turn?.PauseVersion != pauseVersion))
                {
                    if (turn is not null) turn.LastFrame = null;
                    _needsRead[target] = 0;
                    return new ToolExecutionResult(FormatFailure(driverTool, "未执行。点击位置已变化或无法复核，请重新查看窗口。"));
                }
                if (plan?.ReviewedFrame is { } reviewed && BlockingDialog?.Invoke(reviewed.Pid, reviewed.Window) is { } popup)
                    return new ToolExecutionResult(FormatFailure(driverTool, $"未执行。窗口已被对话框阻挡，请读取 window_id={popup.Window}。"));
                if (turn is not null && driverTool is not ("list_apps" or "list_windows"))
                {
                    // Zoom reads the existing capture. Even a failed crop only invalidates the zoom mapping.
                    if (driverTool != "zoom") turn.LastFrame = null;
                    turn.Zoom = null;
                }
                try
                {
                    if (driverTool == "launch_app" && plan?.RestorePath is { } path)
                    {
                        if (turn is null || RestoreWindow?.Invoke(path, plan.AppLabel!, turn) is not { } restored)
                            return new ToolExecutionResult(FormatFailure(driverTool, "未找到唯一可恢复的主窗口，未启动新进程。请核对窗口列表。"));
                        var verified = await VerifyRestoredWindowAsync(session, conversationId, restored, linked.Token).ConfigureAwait(false);
                        if (verified && restored.Method != "visible")
                        {
                            turn.Ended.Register(() => InvalidateWindow(conversationId, restored.Pid, restored.Window));
                        }
                        succeeded = verified;
                        return new ToolExecutionResult(verified
                            ? JsonSerializer.Serialize(new ComputerUseCallResult(true, "computer_launch_app",
                                restored.Method == "shown" ? "已在后台显示窗口，请重新读取窗口状态并核对画面。"
                                    : "已找到窗口，请重新读取窗口状态。", null,
                                JsonSerializer.SerializeToElement(new { pid = restored.Pid, window_id = restored.Window, restored_by = restored.Method }), null, null), ResultJson)
                            : FormatFailure(driverTool, "未能验证窗口恢复结果，请重新列出窗口。"));
                    }
                    result = await CallWithAbortAsync(session, driverTool, args, conversationId, linked.Token)
                        .ConfigureAwait(false);
                }
                catch
                {
                    if (writes && plan?.RestorePath is null)
                    {
                        _needsRead[target] = 0;
                    }
                    throw;
                }
                if (operation is not null && operation.Turn.PauseVersion == pauseVersion)
                    _delivery.Observe(conversationId, operation, result);
                var uncertain = HasUncertainEffect(result);
                if (writes && uncertain) _needsRead[target] = 0;
                rawText = ExtractText(result);
                succeeded = result.IsError != true && !uncertain;
                if (result.IsError == true && plan is { TargetPid: int lostPid, TargetWindow: long lostWindow }
                    && rawText.StartsWith($"No window with window_id {lostWindow} exists", StringComparison.OrdinalIgnoreCase))
                {
                    InvalidateWindow(conversationId, lostPid, lostWindow);
                    rawText = "目标窗口已不可用。请用 computer_list_windows 核对当前窗口和弹窗，勿重复上一步操作。";
                }
                if (uncertain && result.IsError != true && driverTool is "click" or "double_click" or "right_click"
                    && plan?.ReviewedFrame is { } clicked && turn is not null
                    && result.StructuredContent is { } details && details.GetProperty("effect").GetString() == "unverifiable")
                {
                    if (BlockingDialog is not null)
                    {
                        // PostMessage can return before the app has created its dialog.
                        dialog = BlockingDialog(clicked.Pid, clicked.Window);
                        if (dialog is null)
                        {
                            await Task.Delay(180, linked.Token).ConfigureAwait(false);
                            dialog = BlockingDialog(clicked.Pid, clicked.Window);
                        }
                    }
                    turn.RememberClick(clicked, plan.Point, dialog is not null);
                }
                if (succeeded && driverTool == "get_window_state"
                    && plan?.MayCapture == true && context.ModelSupportsVision
                    && ShouldAutoCaptureScreenshot(args, result)
                    && await TryAutoCaptureScreenshotAsync(session, args, options, conversationId, linked.Token)
                        .ConfigureAwait(false) is { } shot)
                {
                    initialEmptyRead = result;
                    initialEmptyRawText = rawText;
                    result = shot;
                    rawText = ExtractText(shot);
                    autoScreenshot = true;
                }
                if (operation is not null && succeeded && driverTool is "click" or "double_click" or "right_click")
                    clickPoint = ReadClickPoint(rawText);
            }
            finally
            {
                if (operation is not null) AfterOperation?.Invoke(operation, clickPoint, succeeded);
            }

            var driverPid = session.Process.HasExited ? (int?)null : session.Process.ProcessId;
            if (succeeded)
            {
                if (initialEmptyRead is not null)
                    _guard.ObserveDriverOutput(conversationId, driverTool, initialEmptyRead.StructuredContent, initialEmptyRawText);
                var fullPid = driverTool == "list_windows" && !args.ContainsKey("app")
                    && args.GetValueOrDefault("on_screen_only") is JsonElement { ValueKind: JsonValueKind.False }
                    && int.TryParse(args.GetValueOrDefault("pid")?.ToString(), out var listedPid) ? listedPid : (int?)null;
                _guard.ObserveDriverOutput(conversationId, driverTool, result.StructuredContent, rawText, fullPid);
            }

            if (writes && driverTool != "bring_to_front" && plan is { TargetPid: int pid, TargetWindow: long window })
                turn?.ClearRefusals(pid, window);

            if (dialog is { } opened && plan?.TargetPid is int ownerPid)
            {
                // Report only the observed transition, not completion of the user's task.
                return new ToolExecutionResult(JsonSerializer.Serialize(new ComputerUseCallResult(
                    true, ComputerUseOptions.BuildToolName(driverTool), "目标窗口已被新对话框阻挡。请读取对话框并继续当前步骤，勿重复点击原窗口。", null,
                    JsonSerializer.SerializeToElement(new
                    {
                        effect = "dialog_opened", dialog_title = opened.Title,
                        next_call = new { tool = "computer_get_window_state", arguments = new { pid = ownerPid, window_id = opened.Window } }
                    }), null, null), ResultJson));
            }
            var response = FormatResult(driverTool, result, rawText, driverPid, options, context, localOptions,
                waitedMs, query, offset, overlayFrames && !autoScreenshot, autoScreenshot, out var hasImage, plan?.Messaging == true);
            if (succeeded && driverTool == "zoom" && turn is not null && previousFrame is { } source
                && source.Pid == plan?.TargetPid && source.Window == plan.TargetWindow && source.PauseVersion == turn.PauseVersion
                && result.StructuredContent is { } zoom && zoom.TryGetProperty("width", out var zw) && zoom.TryGetProperty("height", out var zh)
                && zw.TryGetInt32(out var width) && zh.TryGetInt32(out var height) && width > 0 && height > 0
                && int.TryParse(args.GetValueOrDefault("x1")?.ToString(), out var left)
                && int.TryParse(args.GetValueOrDefault("y1")?.ToString(), out var top)
                && int.TryParse(args.GetValueOrDefault("x2")?.ToString(), out var right)
                && int.TryParse(args.GetValueOrDefault("y2")?.ToString(), out var bottom)
                && left >= 0 && top >= 0 && right > left && bottom > top)
            {
                turn.Zoom = new ZoomRegion(left, top, right, bottom, width, height);
            }
            if (succeeded && driverTool is ("list_apps" or "list_windows"))
                _needsRead.TryRemove((conversationId, null, null), out _);
            if (succeeded && driverTool == "get_window_state" && (hasImage || HasFreshTree(result)))
            {
                if (turn is not null && !turn.Paused && turn.PauseVersion == pauseVersion)
                {
                    turn.LastFrame = ReadFrame(result, response, plan, turn.PauseVersion,
                        int.TryParse(args.GetValueOrDefault("max_image_dimension")?.ToString(), out var dim) ? dim : null);
                }
                _needsRead.TryRemove(target, out _);
            }
            // Only continue an existing visual observation of this exact window. A read
            // without an image (including explicit opt-out and wait) leaves no frame.
            if (writes && result.IsError != true && HasUncertainEffect(result) && context.ModelSupportsVision
                && turn is { Paused: false } && previousFrame is { } prior && prior.PauseVersion == turn.PauseVersion
                && prior.Pid == plan?.TargetPid && prior.Window == plan.TargetWindow
                && response.Images is not { Count: > 0 })
            {
                if (prior.Dimension is { } limit) options = options with { MaxImageDimension = Math.Min(limit, options.MaxImageDimension) };
                await Task.Delay(320, linked.Token).ConfigureAwait(false);
                if (turn.PauseVersion == pauseVersion && !turn.Ended.IsCancellationRequested
                    && await TryAutoCaptureScreenshotAsync(session, args, options, conversationId, linked.Token).ConfigureAwait(false) is { } after
                    && after.StructuredContent is { ValueKind: JsonValueKind.Object } state
                    && turn.PauseVersion == pauseVersion && !turn.Ended.IsCancellationRequested)
                {
                    var afterText = ExtractText(after);
                    var observation = FormatResult("get_window_state", after, afterText, driverPid,
                        options, context, localOptions, null, null, 0, false, false, out _);
                    if (ReadFrame(after, observation, plan, prior.PauseVersion, prior.Dimension) is { } next)
                    {
                        _guard.ObserveDriverOutput(conversationId, "get_window_state", state, null);
                        turn.LastFrame = next;
                        _needsRead.TryRemove(target, out _);
                        var payload = JsonNode.Parse(response.Output)!.AsObject();
                        if (payload["structuredContent"] is JsonObject details)
                        {
                            details.Remove("next_call");
                            details.Remove("hint");
                        }
                        payload["after"] = JsonNode.Parse(observation.Output)!["structuredContent"]?.DeepClone();
                        payload["notes"] = new JsonArray("请核对操作后画面。可重新观察或换用其他方法继续，输入前先确认目标可编辑且内容未写入。不要反复试点或重复提交，发送结果不明时只核对，不重发。");
                        return new ToolExecutionResult(payload.ToJsonString(ResultJson), observation.Images);
                    }
                }
            }
            return response;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || convCts.IsCancellationRequested)
        {
            if (session is not null)
                await ResetSessionAsync(session, FastAbortGrace).ConfigureAwait(false);
            if (convCts.IsCancellationRequested)
                return new ToolExecutionResult(FormatFailure(driverTool, "计算机使用已中止。"));
            throw;
        }
        catch (OperationCanceledException)
        {
            // Call timeout — kill wedged driver cleanly so the next call gets a fresh daemon.
            if (session is not null)
                await ResetSessionAsync(session, FastAbortGrace).ConfigureAwait(false);
            return new ToolExecutionResult(FormatFailure(driverTool, $"操作超过 {callTimeout.TotalSeconds:0} 秒未响应，已中止并重置驱动进程。"));
        }
        catch (McpProtocolException ex)
        {
            return new ToolExecutionResult(FormatFailure(driverTool, ex.Message));
        }
        catch (Exception ex)
        {
            if (session is not null)
                await ResetSessionAsync(session, FastAbortGrace).ConfigureAwait(false);
            return new ToolExecutionResult(FormatFailure(driverTool, ex.Message));
        }
        finally
        {
            _activeConversationId = null;
            ReleaseDesktop();
        }
    }

    /// <summary>
    /// Immediately stops any in-flight call for <paramref name="conversationId"/>,
    /// clears its verified target/snapshot cache, and removes temporary observation
    /// screenshots in its workspace.
    /// </summary>
    public async Task AbortConversationAsync(string? conversationId, string? workspaceRoot = null)
    {
        if (!string.IsNullOrWhiteSpace(conversationId))
        {
            _guard.ClearConversation(conversationId);
            _delivery.ClearConversation(conversationId);
            foreach (var key in _needsRead.Keys)
                if (key.Conversation == conversationId) _needsRead.TryRemove(key, out _);
            if (_conversationCancels.TryRemove(conversationId, out var oldCts))
            {
                try { oldCts.Cancel(); } catch { }
            }

            // If this conversation currently owns the active driver call, kill the
            // process tree immediately so no desktop action can complete after toggle-off.
            var session = _session;
            if (session is not null && string.Equals(_activeConversationId, conversationId, StringComparison.Ordinal))
            {
                await ResetSessionAsync(session, FastAbortGrace).ConfigureAwait(false);
            }
        }

        CleanupObservationFiles(workspaceRoot);
    }

    /// <summary>Stops the managed driver process and clears all runtime state.</summary>
    public async Task StopAsync()
    {
        _guard.ClearAll();
        _delivery.ClearAll();
        _needsRead.Clear();
        foreach (var kv in _conversationCancels.ToArray())
        {
            if (_conversationCancels.TryRemove(kv.Key, out var cts))
            {
                try { cts.Cancel(); } catch { }
            }
        }

        ManagedSession? session;
        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            session = _session;
            _session = null;
        }
        finally
        {
            _lifecycleGate.Release();
        }

        if (session is not null)
            await session.ForceDisposeAsync(FastAbortGrace).ConfigureAwait(false);
    }

    /// <summary>
    /// Removes temporary screenshots saved under <c>&lt;workspace&gt;/.cua-obs/</c>
    /// for text-only vision-proxy turns. Safe to call after every turn or startup.
    /// </summary>
    public static void CleanupObservationFiles(string? workspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot)) return;
        var dir = Path.Combine(workspaceRoot, ComputerUseOptions.ObservationDirName);
        if (!Directory.Exists(dir)) return;
        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch
        {
            // Best effort: try deleting individual files if directory is briefly locked.
            try
            {
                foreach (var file in Directory.EnumerateFiles(dir))
                {
                    try { File.Delete(file); } catch { }
                }
            }
            catch { }
        }
    }

    // ---- Internal MCP lifecycle & real cancellation ------------------------

    internal CancellationToken ConversationToken(string? conversationId) =>
        GetOrCreateConversationCts(conversationId).Token;

    private CancellationTokenSource GetOrCreateConversationCts(string? conversationId)
    {
        var key = string.IsNullOrWhiteSpace(conversationId) ? "_default" : conversationId;
        return _conversationCancels.GetOrAdd(key, _ => new CancellationTokenSource());
    }

    private async Task<CallToolResult> CallWithAbortAsync(
        ManagedSession session,
        string driverTool,
        IReadOnlyDictionary<string, object?> args,
        string? conversationId,
        CancellationToken ct)
    {
        // Crucial empirical finding from Stage 1: cua-driver runs a serial stdio loop
        // and does not reliably unwind on notifications/cancelled alone. When ct fires,
        // tear down stdin + JobObject BEFORE waiting on McpClient.DisposeAsync so
        // cancellation completes in ~300ms with zero orphan processes.
        await using var abortReg = ct.Register(() =>
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    _log?.Invoke($"[computer-use] 收到取消信号，立即终止驱动进程树（{driverTool} / {conversationId}）。");
                    await ResetSessionAsync(session, FastAbortGrace).ConfigureAwait(false);
                }
                catch { }
            });
        });

        return await session.Client.CallToolAsync(driverTool, args, cancellationToken: ct).ConfigureAwait(false);
    }

    private async Task<ManagedSession> EnsureSessionAsync(ComputerUseOptions options, CancellationToken ct)
    {
        var exe = options.DriverExecutablePath
            ?? throw new InvalidOperationException("未配置 Computer Use 驱动路径。");
        var home = HomeDirectory(options, exe);

        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_session is { } existing
                && !existing.Process.HasExited
                && string.Equals(existing.ExecutablePath, exe, StringComparison.OrdinalIgnoreCase)
                && string.Equals(existing.IsolatedHome, home, StringComparison.OrdinalIgnoreCase))
            {
                return existing;
            }

            var stale = _session;
            _session = null;
            if (stale is not null)
            {
                _guard.InvalidateDriverState();
                _delivery.ClearAll();
                await stale.ForceDisposeAsync(FastAbortGrace).ConfigureAwait(false);
            }

            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(ConnectTimeout);
            var started = await StartSessionAsync(exe, home, connectCts.Token).ConfigureAwait(false);
            try
            {
                var descriptors = await ReadAllowlistedToolsAsync(started.Client, connectCts.Token).ConfigureAwait(false);
                started.ToolDefinitions = Definitions(descriptors);
                _session = started;
                return started;
            }
            catch
            {
                await started.ForceDisposeAsync(FastAbortGrace).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private async Task ResetSessionAsync(ManagedSession target, TimeSpan grace)
    {
        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (ReferenceEquals(_session, target))
            {
                _session = null;
                _guard.InvalidateDriverState();
                _delivery.ClearAll();
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }

        await target.ForceDisposeAsync(grace).ConfigureAwait(false);
    }

    private async Task<ManagedSession> StartSessionAsync(
        string driverExecutablePath,
        string isolatedHomeDirectory,
        CancellationToken ct)
    {
        var homeDir = Path.GetFullPath(isolatedHomeDirectory);
        var telemetryDir = Path.Combine(homeDir, "telemetry");
        Directory.CreateDirectory(homeDir);
        Directory.CreateDirectory(telemetryDir);

        var policyPath = Path.Combine(homeDir, "policy.yaml");
        var policyContent = ComputerUseOptions.BuildYamlPolicy();
        // Write atomically/utf8-no-bom so Cua Driver always loads our exact tool allowlist.
        await File.WriteAllTextAsync(policyPath, policyContent, new UTF8Encoding(false), ct).ConfigureAwait(false);

        var server = new McpServerOptions(
            Id: "computer-use-managed",
            Name: "cua-driver",
            Url: string.Empty,
            Transport: McpTransports.Stdio,
            Enabled: true,
            Command: driverExecutablePath,
            // Disable Cua Driver's built-in cursor/session-badge overlay so MolaGPT's own
            // rose pointer and frame remain the sole on-screen indicator.
            Arguments: ["mcp", "--direct", "--no-overlay"],
            WorkingDirectory: homeDir,
            Environment: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["CUA_DRIVER_PERMISSION_MODE"] = "standard",
                ["CUA_DRIVER_POLICY_FILE"] = policyPath,
                ["CUA_DRIVER_RS_HOME"] = homeDir,
                ["CUA_DRIVER_TELEMETRY_HOME"] = telemetryDir,
                ["CUA_DRIVER_RS_TELEMETRY_ENABLED"] = "0",
                ["CUA_TELEMETRY_ENABLED"] = "0",
                ["DO_NOT_TRACK"] = "1",
                ["CUA_DRIVER_RS_UPDATE_CHECK"] = "false",
                ["CUA_DRIVER_DISABLE_RUN_SCRIPT"] = "1",
            });

        var process = McpStdioProcess.Start(
            server,
            _log,
            baseEnvironment: null,
            removeEnvironment: ScrubbedEnvironmentVariables);

        try
        {
            IClientTransport transport = new StreamClientTransport(process.Input, process.Output);
            var client = await McpClient.CreateAsync(
                transport,
                new McpClientOptions
                {
                    ClientInfo = new Implementation { Name = "MolaGPT Desktop", Version = ClientVersion },
                },
                cancellationToken: ct).ConfigureAwait(false);

            return new ManagedSession(driverExecutablePath, homeDir, client, process, _log);
        }
        catch (Exception ex)
        {
            var exit = await process.DescribeExitAsync().ConfigureAwait(false);
            await process.DisposeAsync(FastAbortGrace).ConfigureAwait(false);
            if (exit is not null && ex is not OperationCanceledException)
                throw new InvalidOperationException(exit, ex);
            throw;
        }
    }

    private static async Task<IReadOnlyList<Tool>> ReadAllowlistedToolsAsync(McpClient client, CancellationToken ct)
    {
        var listed = await client.ListToolsAsync(cancellationToken: ct).ConfigureAwait(false);
        var tools = listed.Select(t => t.ProtocolTool).ToArray();
        if (tools.Length != ComputerUseOptions.AllowedDriverTools.Count
            || !ComputerUseOptions.AllowedDriverToolSet.SetEquals(tools.Select(t => t.Name)))
            throw new InvalidDataException("驱动返回的工具列表与允许的窗口操作不一致。");
        return tools;
    }

    private sealed record SchemaCache(string Driver, Dictionary<string, JsonElement> Schemas);

    private static string HomeDirectory(ComputerUseOptions options, string exe) =>
        string.IsNullOrWhiteSpace(options.IsolatedHomeDirectory)
            ? Path.Combine(Path.GetDirectoryName(exe) ?? Environment.CurrentDirectory, "home")
            : options.IsolatedHomeDirectory;

    private static string SchemaPath(string home) => Path.Combine(home, "tool-schemas.json");

    private static string DriverKey(string exe)
    {
        var file = new FileInfo(exe);
        return $"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}";
    }

    private void CacheSchemas(string exe, string home, IReadOnlyList<Tool> tools)
    {
        try
        {
            var cache = new SchemaCache(DriverKey(exe), tools.ToDictionary(tool => tool.Name, tool => tool.InputSchema));
            File.WriteAllBytes(SchemaPath(home), JsonSerializer.SerializeToUtf8Bytes(cache));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Invoke($"[computer-use] 保存工具缓存失败：{ex.Message}");
        }
    }

    private static object[] Definitions(IReadOnlyList<Tool> tools) =>
        tools.Select(tool => BuildSanitizedToolDefinition(tool.Name, tool.InputSchema)).Append(WaitDefinition).ToArray();

    private static object BuildSanitizedToolDefinition(string name, JsonElement schema)
    {
        var schemaNode = JsonNode.Parse(schema.GetRawText()) as JsonObject
            ?? new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() };

        if (schemaNode["properties"] is JsonObject props)
        {
            // Remove banned / host-overridden properties so models do not try to use them.
            props.Remove("screenshot_out_file");
            props.Remove("scope");
            props.Remove("capture_mode");
            props.Remove("webkit_inspector_port");
            props.Remove("foreground_fallback");
            props.Remove("session");

            if (props["target"] is JsonObject targetSchema
                && targetSchema["properties"] is JsonObject targetProps)
            {
                targetProps.Remove("display_id");
                if (targetProps["kind"] is JsonObject kindSchema)
                    kindSchema["enum"] = new JsonArray("window");
                targetSchema["description"] = "Window target only (kind \"window\", with pid and window_id). Desktop targets are disabled.";
            }

            // The same input fields occur across many tools. Keep validation, enums
            // and required fields intact without sending the cross-platform manual each turn.
            void Describe(string field, string description)
            {
                if (props[field] is JsonObject property) property["description"] = description;
            }
            Describe("pid", "Target process ID from list_windows or list_apps.");
            Describe("capture_id", "Optional single-use ID of the screenshot used for x,y.");
            Describe("delivery_mode", "Use background first. Foreground is allowed after background_unavailable, suspected_noop or an explicit foreground escalation for this window during this turn.");
            Describe("ui_tree_revision", "Revision from get_window_state. A later read showing changes causes stale_revision before input.");
            Describe("element_token", name == "type_text"
                ? "Latest snapshot_id:N. Writes at the selection/caret, may append if unavailable. Re-read before retrying an unverified write."
                : "Latest get_window_state snapshot_id:N for row [N].");

            if (name == "launch_app")
                props["restore_only"] = new JsonObject { ["type"] = "boolean", ["description"] = "Use with path from list_apps for a running desktop app. Restore an existing hidden or minimized window without starting a process. No arguments." };
            if (name == "list_apps")
            {
                props["query"] = new JsonObject { ["type"] = "string", ["description"] = "App name, executable or aliases separated by commas. Omit for running apps, * for all." };
                props["offset"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0, ["description"] = "Use next_offset to continue the same search." };
            }
            if (name == "get_window_state")
            {
                Describe("query", "Case-insensitive text filter. Use | for alternatives. Widen only if the target is missing.");
                Describe("max_elements", "Limit the number of UIA elements visited. Raise if truncated.");
                Describe("max_depth", "Bound the UIA tree walk depth. Keep unchanged for diffs.");
                Describe("since", "Re-read with previous snapshot_id or latest and identical filters. Returns a delta or full fallback. Use the new snapshot_id, keeping unchanged indices unless reindexed.");
                Describe("timeout_ms", "Tree walk budget (100–120000 ms, default 1000). If truncated, raise it or narrow query.");
                Describe("tree_format", "Prefer markdown (default). elements includes frames and read-only observations. both duplicates the tree.");
                if (props["include_screenshot"] is JsonObject ssProp)
                {
                    ssProp.Remove("default");
                    ssProp["description"] = "Omit for UIA first with screenshot fallback on an empty tree for vision models. False forbids screenshots. True requests one.";
                }
                if (props["max_image_dimension"] is JsonObject dimProp)
                {
                    dimProp["minimum"] = 320;
                    dimProp["maximum"] = ComputerUseOptions.DefaultMaxImageDimension;
                    dimProp["description"] = $"Long-edge pixel cap for the screenshot (default and max {ComputerUseOptions.DefaultMaxImageDimension}). Coordinates returned in the image are 1:1 with click(x, y).";
                }
            }
        }

        var description = BuildConciseDescription(name);
        using var schemaDoc = JsonDocument.Parse(schemaNode.ToJsonString(ResultJson));

        return new
        {
            type = "function",
            function = new
            {
                name = ComputerUseOptions.BuildToolName(name),
                description,
                parameters = schemaDoc.RootElement.Clone(),
            }
        };
    }

    // Host-only. The driver policy and probe still require exactly the native tool set.
    internal const int MaxWaitSeconds = 20;
    private static readonly object WaitDefinition = new
    {
        type = "function",
        function = new
        {
            name = "computer_wait",
            description = "Wait seconds only to pause. Add pid to list that process's windows after waiting. " +
                "If none appear after launch, check list_windows by app name as the UI may use another process. " +
                "Pass both pid and window_id to read one window without a screenshot (required for since or query). A pause does not prove completion.",
            parameters = new
            {
                type = "object",
                properties = new
                {
                    seconds = new { type = "integer", minimum = 1, maximum = MaxWaitSeconds },
                    pid = new { type = "integer", minimum = 1 },
                    window_id = new { type = "integer", minimum = 1 },
                    since = new { type = "string", description = "Previous snapshot_id for a window diff." },
                    query = new { type = "string", description = "Optional window text filter. Keep unchanged for diffs." }
                },
                required = new[] { "seconds" },
                additionalProperties = false
            }
        }
    };

    private static string BuildConciseDescription(string driverTool) => driverTool switch
    {
        "list_apps" => "Find installed and running apps by query before launching. Without query returns running apps only. A process without a visible window may be in the tray.",
        "list_windows" => "List top-level Windows application windows with window_id (HWND), pid, app_name, title, bounds, and minimized status. Filter by app or pid when possible.",
        "launch_app" => "Use restore_only=true with path from list_apps to recover an existing minimized or hidden window. Otherwise launch a stopped application in the background. Prefer path (e.g. notepad.exe, calc.exe) or launch_path/aumid from list_apps.",
        "get_window_state" => "Inspect one window (pid, window_id). Prefer query (case-insensitive substring, | for alternatives), bound large trees with max_elements/max_depth. Re-read with since:'latest' and the same filters. Use snapshot_id:N for UIA row [N]. timeout_ms limits the walk. Omit include_screenshot for UIA first with empty-tree fallback, false for no screenshot, true for visual checks (1280px long edge). For image only disable include_accessibility_tree. Click in screenshot_frame pixels, not screen frame. Use computer_wait for delayed reads.",
        "verify_state" => "Check known window or trusted UIA conditions (timeout_ms up to 10000). Web content may return unknown; use computer_wait to observe asynchronous changes.",
        "zoom" => "Crop and magnify a rectangular region (x1, y1, x2, y2) of the last window screenshot in screenshot pixel coordinates. Subsequent click/double_click/drag with from_zoom=true maps zoomed coords back to window space.",
        "click" => "Click a control in a target window. Prefer element_token from the latest get_window_state; use screenshot-local (x, y) only for canvas/custom controls. Defaults to delivery_mode=\"background\"; only try \"foreground\" after background_unavailable, suspected_noop or an explicit foreground escalation for this window during this turn.",
        "double_click" => "Double-click a control in a target window via element_token or screenshot-local (x, y). Defaults to delivery_mode=\"background\".",
        "right_click" => "Right-click a control in a target window via element_token or screenshot-local (x, y). Defaults to delivery_mode=\"background\".",
        "type_text" => "Type text into a target window or element_token. Defaults to delivery_mode=\"background\". Never enter passwords, verification codes, payment cards, or ID numbers.",
        "set_value" => "Set a UIA ValuePattern value directly on an element_token (e.g. text input or slider) in the background.",
        "press_key" => "Send a single key press (with optional modifiers) to a target window or element_token. Defaults to delivery_mode=\"background\".",
        "hotkey" => "Send a keyboard shortcut chord (e.g. [\"ctrl\", \"s\"]) to a target window. Defaults to delivery_mode=\"background\"; only escalate to \"foreground\" after background_unavailable, suspected_noop or an explicit foreground escalation for this window during this turn.",
        "scroll" => "Scroll up/down/left/right inside a target window or element_token. Defaults to delivery_mode=\"background\".",
        "drag" => "Drag between distinct points in screenshot-local window pixels. Never emulate a click or long press with a tiny drag. Defaults to delivery_mode=\"background\".",
        "invoke_menu" => "Invoke an application menu item by path (e.g. [\"File\", \"Save As...\"]).",
        "set_window_frame" => "Move or resize a target window to (x, y, width, height).",
        "bring_to_front" => "Activate and bring a target window to the foreground. Only use when background mode cannot complete the task.",
        _ => $"Windows Computer Use window-scoped tool ({driverTool})."
    };

    // ---- Result & screenshot budget handling -------------------------------

    private static bool ShouldAutoCaptureScreenshot(
        IReadOnlyDictionary<string, object?> args,
        CallToolResult result)
    {
        if (args.TryGetValue("query", out var queryValue)
            && queryValue is not null
            && !string.IsNullOrWhiteSpace(queryValue.ToString()))
            return false;
        if (result.Content.Any(x => x is ImageContentBlock)) return false;
        if (result.StructuredContent is not { ValueKind: JsonValueKind.Object } data) return false;
        if (data.TryGetProperty("since_status", out var status)
            && status.ValueKind == JsonValueKind.String
            && status.GetString() is "no_change" or "diff")
            return false;
        return data.TryGetProperty("element_count", out var count)
            && count.ValueKind == JsonValueKind.Number
            && count.TryGetInt32(out var n) && n == 0;
    }

    internal async Task<byte[]?> ConfirmationPreviewAsync(ComputerUseGuard.ApprovalPlan plan,
        ChatToolContext context, ComputerUseOptions options, CancellationToken ct)
    {
        if (context.DesktopTurn is not { Paused: false } turn || turn.Ended.IsCancellationRequested
            || plan is not { TargetPid: int pid, TargetWindow: long window }) return null;
        var version = turn.PauseVersion;
        var args = ParseArguments(plan.SanitizedArgumentsJson);
        // A new driver snapshot invalidates element_token. Use the observation that supplied it.
        if (args.ContainsKey("element_token"))
            return turn.LastFrame is { } current && current.Pid == pid && current.Window == window && current.PauseVersion == version
                ? Convert.FromBase64String(current.Image.Base64Data) : null;

        if (plan.ReviewedFrame is { } frame)
            return FullPreview?.Invoke(frame.Image, plan.Point.X, plan.Point.Y);

        await _desktopGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (turn.PauseVersion != version || turn.Ended.IsCancellationRequested || !_guard.IsCurrent(plan)) return null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, turn.Ended);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var session = await EnsureSessionAsync(options, timeout.Token).ConfigureAwait(false);
            args["pid"] = pid;
            args["window_id"] = window;
            var shot = await TryAutoCaptureScreenshotAsync(session, args, options, context.Request.ConversationId, timeout.Token).ConfigureAwait(false);
            if (shot?.StructuredContent is not { ValueKind: JsonValueKind.Object } data
                || !data.TryGetProperty("pid", out var p) || p.ToString() != pid.ToString()
                || !data.TryGetProperty("window_id", out var w) || w.ToString() != window.ToString()
                || shot.Content.OfType<ImageContentBlock>().FirstOrDefault() is not { } block
                || block.DecodedData.Length > RawScreenshotHardCapBytes) return null;
            return block.DecodedData.ToArray();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !turn.Ended.IsCancellationRequested)
        {
            return null;
        }
        finally { ReleaseDesktop(); }
    }

    private async Task<bool> RecheckPointAsync(ManagedSession session, Dictionary<string, object?> args,
        ComputerUseOptions options, string? conversationId, WindowFrame frame, (int X, int Y) point, string driverTool, CancellationToken ct)
    {
        if (frame.Dimension is { } limit) options = options with { MaxImageDimension = Math.Min(limit, options.MaxImageDimension) };
        var shot = await TryAutoCaptureScreenshotAsync(session, args, options, conversationId, ct).ConfigureAwait(false);
        if (shot?.StructuredContent is not { ValueKind: JsonValueKind.Object } data
            || !data.TryGetProperty("pid", out var pid) || pid.ToString() != frame.Pid.ToString()
            || !data.TryGetProperty("window_id", out var window) || window.ToString() != frame.Window.ToString()
            || (frame.Title is not null && (!data.TryGetProperty("window_title", out var title) || title.ToString() != frame.Title))
            || !data.TryGetProperty("capture_id", out var id) || id.ValueKind != JsonValueKind.String
            || shot.Content.OfType<ImageContentBlock>().FirstOrDefault() is not { } block) return false;
        _guard.ObserveDriverOutput(conversationId, "get_window_state", data, null);
        var bytes = block.DecodedData.ToArray();
        if (bytes.Length > RawScreenshotHardCapBytes || AttachmentMime.SniffImageMime(bytes) is not { } mime) return false;
        var now = PrepareVisionImage(bytes, mime, options.MaxImageBytes, out _, out _);
        if (now is null || SameClickTarget?.Invoke(frame.Image, now, point.X, point.Y, false) != true
            || ct.IsCancellationRequested) return false;
        // type_text supports coordinates but not capture_id. Both operations were rechecked above.
        if (driverTool == "click") args["capture_id"] = id.GetString();
        return true;
    }

    private async Task<CallToolResult?> TryAutoCaptureScreenshotAsync(
        ManagedSession session,
        Dictionary<string, object?> originalArgs,
        ComputerUseOptions options,
        string? conversationId,
        CancellationToken ct)
    {
        var shotArgs = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["include_screenshot"] = true,
            ["include_accessibility_tree"] = false,
            ["max_image_dimension"] = Math.Clamp(options.MaxImageDimension, 320, 1600),
        };
        foreach (var key in new[] { "pid", "window_id", "target", "session" })
            if (originalArgs.TryGetValue(key, out var value) && value is not null)
                shotArgs[key] = value;

        try
        {
            var shot = await CallWithAbortAsync(session, "get_window_state", shotArgs, conversationId, ct)
                .ConfigureAwait(false);
            return shot.IsError != true && shot.Content.Any(x => x is ImageContentBlock) ? shot : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[computer-use] 窗口截图失败：{ex.Message}");
            return null;
        }
    }

    private static WindowFrame? ReadFrame(CallToolResult result, ToolExecutionResult response,
        ComputerUseGuard.ApprovalPlan? plan, long version, int? dimension)
    {
        if (response.Images is not [var image] || plan is not { TargetPid: int owner, TargetWindow: long hwnd }
            || result.StructuredContent is not { ValueKind: JsonValueKind.Object } data
            || !data.TryGetProperty("pid", out var p) || p.ToString() != owner.ToString()
            || !data.TryGetProperty("window_id", out var w) || w.ToString() != hwnd.ToString()
            || !data.TryGetProperty("capture_id", out var id) || id.GetString() is not { Length: > 0 } captureId)
            return null;
        return new WindowFrame(owner, hwnd, captureId, image, version,
            data.TryGetProperty("window_title", out var title) ? title.ToString() : null, dimension,
            data.TryGetProperty("frame_scale", out var ratio) && ratio.TryGetDouble(out var scale) && scale > 0 ? scale : 1);
    }

    private static bool HasFreshTree(CallToolResult result) =>
        result.StructuredContent is { ValueKind: JsonValueKind.Object } read
        && read.TryGetProperty("snapshot_id", out var id) && id.ValueKind == JsonValueKind.String
        && (!read.TryGetProperty("element_count", out var count) || count.ToString() != "0");

    private static bool HasUncertainEffect(CallToolResult result) =>
        result.StructuredContent is { ValueKind: JsonValueKind.Object } data
        && data.TryGetProperty("effect", out var effect)
        && effect.ToString() is "unverifiable" or "partial" or "suspected_noop";

    private static JsonElement CompactDetails(JsonElement data, string text, bool overlayFrames)
    {
        static string? Read(JsonElement obj, string key) =>
            obj.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        var tree = Read(data, "tree_markdown");
        var removeTree = tree != null && text.Contains(tree, StringComparison.Ordinal);
        var removeSummary = Read(data, "summary") == text;
        var replaceHint = Read(data, "hint")?.Contains("run_steps", StringComparison.Ordinal) == true;
        if (!removeTree && !removeSummary && !replaceHint && !overlayFrames && !data.TryGetProperty("next_call", out _)) return data;
        var fields = new Dictionary<string, object?>();
        foreach (var field in data.EnumerateObject())
        {
            if (field.NameEquals("next_call"))
            {
                if (field.Value.ValueKind != JsonValueKind.Object || Read(field.Value, "tool") is not { } name
                    || !ComputerUseOptions.AllowedDriverToolSet.Contains(name)
                    || !field.Value.TryGetProperty("arguments", out var args) || args.ValueKind != JsonValueKind.Object) continue;
                var arguments = JsonNode.Parse(args.GetRawText())!.AsObject();
                if (arguments["target"] is JsonObject targetObj)
                {
                    var kind = targetObj["kind"] is JsonValue kv && kv.TryGetValue<string>(out var ks) ? ks : null;
                    if (!string.Equals(kind, "window", StringComparison.OrdinalIgnoreCase)) continue;
                    targetObj.Remove("display_id");
                }
                foreach (var key in new[] { "scope", "session", "screenshot_out_file", "capture_mode", "foreground_fallback", "webkit_inspector_port" })
                    arguments.Remove(key);
                fields[field.Name] = new { tool = ComputerUseOptions.BuildToolName(name), arguments };
                continue;
            }
            if (overlayFrames && field.Name is "elements" or "observations") continue;
            if (overlayFrames && field.NameEquals("tree_format"))
            {
                fields[field.Name] = "markdown";
                continue;
            }
            if ((removeTree && field.NameEquals("tree_markdown")) || (removeSummary && field.NameEquals("summary"))) continue;
            fields[field.Name] = field.Value;
        }
        if (replaceHint) fields["hint"] = "Check the result with computer_get_window_state before repeating an action.";
        return JsonSerializer.SerializeToElement(fields, ResultJson);
    }

    private static JsonElement ListMatchingApps(JsonElement root, string? query, int offset, List<string> notes)
    {
        const int pageSize = 25;
        var apps = root;
        if (root.ValueKind == JsonValueKind.Object && !root.TryGetProperty("apps", out apps)) return root;
        if (apps.ValueKind != JsonValueKind.Array) return root;
        var terms = (query ?? "").Split([',', '，'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var matches = new List<(string? Name, string? Path, string? Aumid, int Pid, bool Running)>();
        foreach (var app in apps.EnumerateArray())
        {
            if (app.ValueKind != JsonValueKind.Object) continue;
            var name = app.TryGetProperty("name", out var label) ? label.GetString() : null;
            var path = app.TryGetProperty("launch_path", out var launch) ? launch.GetString() : null;
            var aumid = app.TryGetProperty("aumid", out var id) ? id.GetString() : null;
            if (terms.Length > 0 && !terms.Any(q => q == "*" || name?.Contains(q, StringComparison.OrdinalIgnoreCase) == true
                || path?.Contains(q, StringComparison.OrdinalIgnoreCase) == true || aumid?.Contains(q, StringComparison.OrdinalIgnoreCase) == true)) continue;
            var pid = app.TryGetProperty("pid", out var process) && process.ValueKind == JsonValueKind.Number
                && process.TryGetInt32(out var value) ? value : 0;
            var running = pid > 0 || (app.TryGetProperty("running", out var flag) && flag.ValueKind == JsonValueKind.True);
            matches.Add((name, path, aumid, pid, running));
        }

        // Discovery only. A matching executable is not a verified window and must
        // never add a pid or a hidden HWND to the driver's authorization cache.
        var paths = RunningExecutables(matches.Where(x => !x.Running).Select(x => x.Path));
        var selected = matches.Select(x => new
        {
            name = x.Name, launch_path = x.Path, aumid = x.Aumid,
            pid = x.Pid > 0 ? (int?)x.Pid : null,
            running = x.Running || (x.Path != null && paths.Contains(x.Path)),
            process_only = !x.Running && x.Path != null && paths.Contains(x.Path) ? (bool?)true : null
        }).Where(x => terms.Length > 0 || x.running).OrderByDescending(x => x.running).ToArray();
        offset = Math.Max(offset, 0);
        var page = selected.Skip(offset).Take(pageSize).ToArray();
        if (terms.Length == 0) notes.Add("仅列出运行中的应用。用 query 搜索已安装应用，传 * 可分页查看全部。");
        else if (selected.Length == 0) notes.Add("没有匹配项，可改用本地名称、可执行文件名或 query=*。");
        if (page.Any(x => x.process_only == true)) notes.Add("process_only 表示进程存在。需要窗口时调用 computer_launch_app(path=launch_path, restore_only=true)，不要重复启动。");
        return JsonSerializer.SerializeToElement(new
        {
            apps = page, total = selected.Length,
            next_offset = offset < selected.Length - page.Length ? (int?)(offset + page.Length) : null
        }, ResultJson);
    }

    private static HashSet<string> RunningExecutables(IEnumerable<string?> candidates)
    {
        var names = candidates.Where(p => p != null && Path.IsPathFullyQualified(p) && p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            .Select(Path.GetFileNameWithoutExtension).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (names.Count == 0 || !OperatingSystem.IsWindows()) return paths;
        using var current = Process.GetCurrentProcess();
        var session = current.SessionId;
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    if (names.Contains(process.ProcessName) && process.SessionId == session && process.MainModule?.FileName is { } path)
                        paths.Add(path);
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                {
                    // A process may exit or deny inspection. Keep the driver's status.
                }
            }
        }
        return paths;
    }

    private ToolExecutionResult FormatResult(
        string driverTool,
        CallToolResult result,
        string rawText,
        int? driverPid,
        ComputerUseOptions options,
        ChatToolContext context,
        LocalToolOptions localOptions,
        long? waitedMs, string? query, int offset, bool overlayFrames, bool autoScreenshot, out bool hasImage, bool messaging = false)
    {
        var text = rawText;
        var structured = result.StructuredContent;
        var notes = new List<string>();
        if (autoScreenshot)
            notes.Add("控件树未返回可操作控件，已自动附带窗口截图。");
        if (driverTool is "list_apps" or "list_windows")
        {
            structured = ComputerUseGuard.FilterProtectedProcessesFromStructured(structured, driverPid);
            if (result.IsError != true && structured is { } discovery)
            {
                // Driver prose duplicates unfiltered titles and names the foreground app.
                text = string.Empty;
                if (driverTool == "list_apps")
                    structured = ListMatchingApps(discovery, query, offset, notes);
                else if (discovery.ValueKind == JsonValueKind.Object && discovery.TryGetProperty("windows", out var windows)
                    && windows.ValueKind == JsonValueKind.Array && windows.GetArrayLength() == 0)
                    notes.Add("未找到匹配窗口。应用可能仍在后台运行，启动前用 computer_list_apps(query) 检查。");
            }
        }
        if (structured is { ValueKind: JsonValueKind.Object } data)
        {
            structured = CompactDetails(data, text, overlayFrames);
            if (driverTool == "get_window_state" && data.TryGetProperty("element_count", out var count)
                && count.ValueKind == JsonValueKind.Number && count.TryGetInt32(out var n) && n == 0
                && !result.Content.Any(x => x is ImageContentBlock))
                notes.Add(context.ModelSupportsVision || localOptions.Vision?.Enabled == true
                    ? "本次未返回可操作控件。请用 include_screenshot=true 核对界面，勿重复提交。"
                    : "本次未返回可操作控件，当前无法查看截图。请停止猜测坐标或重复点击。");
        }
        List<ToolResultImage>? ephemeralImages = null;
        string? observationFile = null;

        if (result.Content.OfType<ImageContentBlock>().FirstOrDefault() is { } imageBlock)
        {
            // Keep at most the single primary screenshot returned by the driver call.
            var rawBytes = imageBlock.DecodedData.ToArray();
            var detectedMime = AttachmentMime.SniffImageMime(rawBytes);

            if (rawBytes.Length == 0 || detectedMime is null || !AttachmentMime.IsInlineSafeImageMime(detectedMime))
            {
                notes.Add("驱动返回了无效或不支持的图片数据，已忽略。");
            }
            else if (rawBytes.Length > RawScreenshotHardCapBytes)
            {
                notes.Add($"截图原始体积超过上限（{rawBytes.Length / 1024} KB），已丢弃，请降低 max_image_dimension 重试。");
            }
            else if (context.ModelSupportsVision)
            {
                var prepared = PrepareVisionImage(rawBytes, detectedMime, options.MaxImageBytes, out var dims, out var budgetNote);
                if (prepared is not null)
                {
                    ephemeralImages = [prepared];
                    notes.Add(dims is { } d
                        ? $"已附带临时窗口截图（{d.Width}×{d.Height}，{prepared.MimeType}，仅本轮观察使用、不写入对话历史）。像素坐标与本图 1:1 对应。"
                        : $"已附带临时窗口截图（{prepared.MimeType}，仅本轮观察使用、不写入对话历史）。");
                }
                else if (budgetNote is not null)
                {
                    notes.Add(budgetNote);
                }
            }
            else if (localOptions.Vision?.Enabled == true && !string.IsNullOrWhiteSpace(localOptions.WorkspaceRoot))
            {
                observationFile = SaveTemporaryObservation(localOptions.WorkspaceRoot!, rawBytes, detectedMime);
                var dims = TryReadPngDimensions(rawBytes);
                if (observationFile is not null)
                {
                    var dimText = dims is { } d ? $"（{d.Width}×{d.Height}）" : string.Empty;
                    notes.Add(
                        $"当前主模型不支持视觉。临时截图已保存到 `{observationFile}`{dimText}（本轮结束后自动清理，不作为交付物）。"
                        + "如需理解画面内容，可调用 analyze_image 查看；但请优先使用 UIA element_token 操作，切勿凭文字描述猜测像素坐标。");
                }
            }
            else
            {
                notes.Add("当前模型不支持视觉且未配置视觉代理，已忽略窗口截图；请优先使用 UIA 结构化元素（element_token）操作。");
            }
        }

        var uncertain = HasUncertainEffect(result);
        var failed = result.IsError == true || uncertain;
        if (uncertain) notes.Add("先检查目标窗口和新出现的窗口。操作可能已生效，勿重复输入或提交。");
        if (failed && driverTool == "type_text"
            && rawText.Contains("foreground_unavailable: Windows did not confirm keyboard focus on exact UIA element", StringComparison.OrdinalIgnoreCase)
            && rawText.Contains("no keyboard input was sent", StringComparison.OrdinalIgnoreCase))
            notes.Add("未能确认控件焦点，未输入内容。请查看窗口截图，定位输入区域后使用坐标输入。");
        var payload = JsonSerializer.Serialize(new ComputerUseCallResult(
            Success: !failed,
            Tool: ComputerUseOptions.BuildToolName(waitedMs.HasValue ? "wait" : driverTool),
            WaitedMs: waitedMs,
            Text: failed ? string.Empty : text,
            Error: uncertain ? $"操作效果未确认。{text}" : failed ? (text.Length > 0 ? text : "Computer Use 驱动返回了错误。") : null,
            StructuredContent: structured,
            ObservationFile: observationFile,
            Notes: notes.Count > 0 ? notes : null,
            SendConfirmation: messaging && driverTool == "get_window_state" && !failed ? "host" : null), ResultJson);

        hasImage = ephemeralImages is { Count: > 0 } || observationFile is not null;
        return new ToolExecutionResult(payload, ephemeralImages);
    }

    private ToolResultImage? PrepareVisionImage(
        byte[] rawBytes,
        string detectedMime,
        int maxBytes,
        out (int Width, int Height)? dimensions,
        out string? failureNote)
    {
        dimensions = TryReadPngDimensions(rawBytes);
        failureNote = null;
        var limit = Math.Clamp(maxBytes, 64_000, 900_000);

        if (rawBytes.Length <= Math.Min(ReencodeThresholdBytes, limit))
            return new ToolResultImage(detectedMime, Convert.ToBase64String(rawBytes));

        if (_reencodeImage is not null)
        {
            var encoded = _reencodeImage(rawBytes, detectedMime, limit);
            if (encoded is { } ok && ok.Bytes.Length <= limit)
            {
                dimensions = (ok.Width, ok.Height);
                return new ToolResultImage(ok.MimeType, Convert.ToBase64String(ok.Bytes));
            }
        }

        if (rawBytes.Length <= limit)
            return new ToolResultImage(detectedMime, Convert.ToBase64String(rawBytes));

        failureNote = $"窗口截图体积 {rawBytes.Length / 1024} KB 超过单图上限 {limit / 1024} KB，且同尺寸压缩仍超出预算，已省略；请降低 max_image_dimension（如 800）后重试。";
        return null;
    }

    private static string? SaveTemporaryObservation(string workspaceRoot, byte[] bytes, string mimeType)
    {
        try
        {
            var dir = Path.Combine(workspaceRoot, ComputerUseOptions.ObservationDirName);
            Directory.CreateDirectory(dir);
            var ext = mimeType switch
            {
                "image/jpeg" => ".jpg",
                "image/webp" => ".webp",
                _ => ".png"
            };
            var fileName = $"obs-{Guid.NewGuid():N}{ext}";
            var fullPath = Path.Combine(dir, fileName);
            File.WriteAllBytes(fullPath, bytes);
            return $"{ComputerUseOptions.ObservationDirName}/{fileName}";
        }
        catch
        {
            return null;
        }
    }

    internal static (int Width, int Height)? TryReadPngDimensions(byte[] bytes)
    {
        if (bytes.Length < 24) return null;
        if (bytes[0] != 0x89 || bytes[1] != (byte)'P' || bytes[2] != (byte)'N' || bytes[3] != (byte)'G')
            return null;
        if (bytes[12] != (byte)'I' || bytes[13] != (byte)'H' || bytes[14] != (byte)'D' || bytes[15] != (byte)'R')
            return null;
        var w = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16, 4));
        var h = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20, 4));
        return w > 0 && h > 0 ? (w, h) : null;
    }

    // Posted clicks do not generate low-level mouse events. Only show driver-reported screen points.
    private static (int X, int Y)? ReadClickPoint(string text)
    {
        var match = System.Text.RegularExpressions.Regex.Match(text,
            @"\b(?:screen|at)\s*\(\s*(-?\d+),\s*(-?\d+)\s*\)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return match.Success && int.TryParse(match.Groups[1].Value, out var x)
            && int.TryParse(match.Groups[2].Value, out var y) ? (x, y) : null;
    }

    private static string ExtractText(CallToolResult result)
    {
        var sb = new StringBuilder();
        foreach (var block in result.Content)
        {
            if (block is TextContentBlock tb && !string.IsNullOrEmpty(tb.Text))
            {
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(tb.Text);
            }
        }
        return sb.ToString();
    }

    private static Dictionary<string, object?> ParseArguments(string argumentsJson)
    {
        using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("工具参数必须是 JSON 对象。");
        return document.RootElement.EnumerateObject()
            .ToDictionary(property => property.Name, object? (property) => property.Value.Clone(), StringComparer.Ordinal);
    }

    private static async Task<string?> ReadVersionAsync(string exePath, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("--version");

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 cua-driver.exe。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderrTask = proc.StandardError.ReadToEndAsync(timeout.Token);
        await proc.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        var stdout = (await stdoutTask.ConfigureAwait(false)).Trim();
        var stderr = (await stderrTask.ConfigureAwait(false)).Trim();

        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"退出码 {proc.ExitCode}：{(stderr.Length > 0 ? stderr : stdout)}");
        return stdout.Length > 0 ? stdout : null;
    }

    public static string FormatFailure(string driverTool, string message, string? code = null) =>
        JsonSerializer.Serialize(new ComputerUseCallResult(
            Success: false,
            Tool: ComputerUseOptions.BuildToolName(driverTool),
            Text: string.Empty,
            Error: message,
            StructuredContent: null,
            ObservationFile: null,
            Notes: null, RefusalCode: code), ResultJson);

    private sealed record ComputerUseCallResult(
        bool Success,
        string Tool,
        string Text,
        string? Error,
        JsonElement? StructuredContent,
        string? ObservationFile,
        IReadOnlyList<string>? Notes,
        long? WaitedMs = null, string? RefusalCode = null, string? SendConfirmation = null)
    {
        public DateTimeOffset ObservedAt { get; } = DateTimeOffset.UtcNow;
    }

    internal static string FormatWait(long waitedMs) =>
        JsonSerializer.Serialize(new ComputerUseCallResult(true, "computer_wait", "Wait finished.",
            null, null, null, null, waitedMs), ResultJson);

    private static readonly string ClientVersion =
        typeof(ComputerUseRuntime).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";

    private sealed class ManagedSession(
        string executablePath,
        string isolatedHome,
        McpClient client,
        McpStdioProcess process,
        Action<string>? log)
    {
        private int _disposed;

        public string ExecutablePath { get; } = executablePath;
        public string IsolatedHome { get; } = isolatedHome;
        public McpClient Client { get; } = client;
        public McpStdioProcess Process { get; } = process;
        public IReadOnlyList<object> ToolDefinitions { get; set; } = Array.Empty<object>();

        /// <summary>
        /// Terminates the process tree FIRST (closing stdin + disposing JobObject),
        /// then disposes the SDK client so teardown never stalls mid-call.
        /// </summary>
        public async ValueTask ForceDisposeAsync(TimeSpan grace)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            try { await Process.DisposeAsync(grace).ConfigureAwait(false); }
            catch (Exception ex) { log?.Invoke("[computer-use] 结束驱动进程失败：" + ex.Message); }

            try
            {
                var disposeTask = Client.DisposeAsync().AsTask();
                await disposeTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                log?.Invoke("[computer-use] 释放 MCP 客户端时忽略异常：" + ex.Message);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _idle.DisposeAsync().ConfigureAwait(false);
        await StopAsync().ConfigureAwait(false);
        // A cancelled operation may still be unwinding through a UI callback.
        // Let it release the managed semaphores without blocking shutdown on the dispatcher.
    }
}
