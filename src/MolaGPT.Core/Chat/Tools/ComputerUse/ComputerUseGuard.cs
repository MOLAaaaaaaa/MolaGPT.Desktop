using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MolaGPT.Core.Chat.Tools.Browser;

namespace MolaGPT.Core.Chat.Tools.ComputerUse;

/// <summary>
/// Enforces MolaGPT's host-side safety boundaries for Computer Use:
/// 1. Tool and parameter allowlist (window-scoped only, no desktop capture,
///    no file write via screenshot_out_file, session pinned to conversation).
/// 2. Own-process & security-UI hard block (MolaGPT Desktop approval windows,
///    the driver itself, and Windows UAC/credential prompts can never be targeted).
/// 3. Per-conversation verified target & snapshot registry (prevents cross-
///    conversation element_token / window impersonation).
/// 4. Scope window grants to the current conversation and activation.
/// </summary>
public sealed class ComputerUseGuard
{
    private static readonly JsonSerializerOptions CleanJson = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>Processes that Computer Use may never observe or control.</summary>
    private static readonly HashSet<string> HardBlockedProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "consent",
        "credentialuibroker",
        "lockapp",
        "logonui",
        "winlogon",
        "sechealthui",
        "cua-driver",
        "cua-driver-uia",
        "molagpt.app",
        "molagpt.desktop",
    };

    /// <summary>
    /// High-impact system / shell / file-manager processes where indirect actions
    /// (file deletion, registry edits, command execution, system settings) carry
    /// elevated impact. Ordinary actions are reviewed individually in AutoReview.
    /// </summary>
    private static readonly HashSet<string> HighImpactProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer",
        "systemsettings",
        "control",
        "regedit",
        "mmc",
        "taskmgr",
        "msiexec", "wscript", "cscript", "mshta", "rundll32", "regsvr32", "certutil",
        "python", "pythonw", "py", "node",
        "services",
        "gpedit",
        "compmgmt",
        "diskmgmt",
    };

    private static readonly HashSet<string> Terminals = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd", "powershell", "pwsh", "windowsterminal", "wt", "conhost",
        "openconsole", "mintty", "wezterm-gui", "alacritty", "wsl", "bash"
    };

    private static readonly string? OwnExecutableName = ResolveOwnProcessName();

    private readonly ConcurrentDictionary<string, ConversationState> _conversations = new(StringComparer.Ordinal);

    private sealed class ConversationState
    {
        public ConcurrentDictionary<string, string> LaunchNames { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<int, VerifiedApp> Apps { get; } = new();
        public ConcurrentDictionary<long, VerifiedWindow> Windows { get; } = new();
        public ConcurrentDictionary<(int Pid, long Window), HitRegion[]> Regions { get; } = new();
        public ConcurrentDictionary<string, (int Pid, long WindowId, Dictionary<int, string> Labels,
            Dictionary<int, (int X, int Y)> Centers)> Snapshots { get; } = new(StringComparer.Ordinal);
    }

    private sealed record HitRegion(double X, double Y, double Width, double Height, string Label)
    {
        public bool Contains(double x, double y) => x >= X && y >= Y && x < X + Width && y < Y + Height;
    }

    public sealed record VerifiedApp(int Pid, string Name, string? LaunchPath);

    public sealed record VerifiedWindow(
        int Pid,
        long WindowId,
        string AppName,
        string Title,
        bool IsMinimized)
    {
        internal Guid GrantId { get; init; } = Guid.NewGuid();
    }

    public sealed record ApprovalPlan(
        bool NeedsApproval,
        string? Refusal,
        string GrantKey,
        string DisplayName,
        string Description,
        ToolCapability Capabilities,
        bool AlwaysAsk,
        bool HumanOnly,
        bool SessionOnlyGrant,
        string? AppLabel,
        string SanitizedArgumentsJson,
        bool NeedsWindowRefresh = false,
        int? TargetPid = null,
        bool Routine = false,
        long? TargetWindow = null,
        bool Foreground = false,
        (int X, int Y)? ElementOffset = null,
        long? TargetGeneration = null,
        IReadOnlyList<ComputerFact>? Facts = null,
        bool MayCapture = false,
        bool ReviewPoint = false,
        string? RestorePath = null)
    {
        internal bool Messaging { get; init; }
        internal bool PointClick { get; init; }
        internal WindowFrame? ReviewedFrame { get; init; }
        internal (int X, int Y) Point { get; init; }
        internal byte[]? Preview { get; init; }
    }

    private long _generation;
    internal bool IsCurrent(ApprovalPlan plan) =>
        plan.TargetGeneration is null || plan.TargetGeneration == Volatile.Read(ref _generation);

    internal void InvalidateDriverState()
    {
        foreach (var state in _conversations.Values)
        {
            state.Snapshots.Clear();
            state.Regions.Clear();
            state.Windows.Clear();
            state.Apps.Clear();
            state.LaunchNames.Clear();
        }
        Interlocked.Increment(ref _generation);
    }

    public void ClearConversation(string? conversationId)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) return;
        _conversations.TryRemove(conversationId, out _);
    }

    public void ClearAll()
    {
        _conversations.Clear();
        Interlocked.Increment(ref _generation);
    }

    public static string ConversationGrantPrefix(string? conversationId) =>
        ComputerUseOptions.GrantPrefix + ComputerUseOptions.BuildSessionId(conversationId) + ":";

    public static bool IsProtectedOwnPid(int pid, int? driverPid)
    {
        if (pid <= 0) return false;
        if (pid == Environment.ProcessId) return true;
        if (driverPid is { } d && pid == d) return true;
        return false;
    }

    /// <summary>
    /// Updates the conversation's verified app/window/snapshot cache strictly
    /// from genuine driver responses.
    /// </summary>
    public void ObserveDriverOutput(
        string? conversationId,
        string driverTool,
        JsonElement? structuredContent,
        string? textFallback,
        int? fullWindowPid = null)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) return;
        var state = _conversations.GetOrAdd(conversationId, _ => new ConversationState());

        JsonElement root;
        using var parsed = TryParsePayload(structuredContent, textFallback, out root);
        if (root.ValueKind != JsonValueKind.Object && root.ValueKind != JsonValueKind.Array)
            return;

        switch (driverTool)
        {
            case "list_apps":
                RecordApps(state, root);
                break;
            case "list_windows":
                RecordWindows(state, root, fullWindowPid);
                break;
            case "launch_app":
                RecordLaunched(state, root);
                break;
            case "get_window_state":
                RecordSnapshot(state, root);
                break;
            case "zoom":
                if (TryReadInt(root, "pid", out var zPid) && zPid > 0
                    && TryReadLong(root, "window_id", out var zWid) && zWid > 0)
                    state.Regions.TryRemove((zPid, zWid), out _);
                break;
        }
    }

    /// <summary>
    /// Validates and normalizes arguments, resolves the real target application
    /// from the conversation's verified cache, and computes the exact approval
    /// requirements before any driver invocation happens.
    /// </summary>
    public ApprovalPlan Plan(
        string driverTool,
        string argumentsJson,
        string? conversationId,
        ComputerUseOptions options,
        int? ownDriverPid,
        bool alreadyRefreshed = false,
        bool vision = false)
    {
        if (!ComputerUseOptions.AllowedDriverToolSet.Contains(driverTool))
            return Refuse($"工具 computer_{driverTool} 不在白名单内，已拒绝。");

        JsonObject args;
        try
        {
            var node = JsonNode.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
            if (node is not JsonObject obj)
                return Refuse("工具参数必须是 JSON 对象。");
            args = obj;
        }
        catch (JsonException)
        {
            return Refuse("工具参数不是有效的 JSON。");
        }

        // 1. Strip banned / host-controlled parameters.
        args.Remove("screenshot_out_file");
        args.Remove("webkit_inspector_port");
        args.Remove("foreground_fallback");
        args.Remove("capture_mode");

        // Block desktop/screen scope everywhere.
        if (TryGetString(args, "scope") is { Length: > 0 } scope
            && !string.Equals(scope, "window", StringComparison.OrdinalIgnoreCase))
        {
            return Refuse("已拒绝：Computer Use 仅允许窗口级操作，禁止整桌面 scope。");
        }
        args.Remove("scope");

        if (args["target"] is JsonObject targetObj)
        {
            var kind = TryGetString(targetObj, "kind");
            if (!string.Equals(kind, "window", StringComparison.OrdinalIgnoreCase))
                return Refuse("已拒绝：target.kind 仅允许 \"window\"，禁止整桌面目标。");
            targetObj.Remove("display_id");
            if ((TryGetInt(targetObj, "pid") is { } nestedPid && TryGetInt(args, "pid") is { } outerPid && nestedPid != outerPid)
                || (TryGetLong(targetObj, "window_id") is { } nestedId && TryGetLong(args, "window_id") is { } outerId && nestedId != outerId))
                return Refuse("目标窗口信息不一致，请重新获取窗口列表。");
            if (TryGetInt(targetObj, "pid") is { } tPid && args["pid"] is null)
                args["pid"] = tPid;
            if (TryGetLong(targetObj, "window_id") is { } tWid && args["window_id"] is null)
                args["window_id"] = tWid;
        }

        // Bind session strictly to current conversation so tokens/snapshots cannot cross chats.
        args["session"] = ComputerUseOptions.BuildSessionId(conversationId);

        // Preserve the difference between an omitted option and a UIA-only request.
        var mayCapture = vision && driverTool == "get_window_state" && !args.ContainsKey("include_screenshot")
            && string.IsNullOrWhiteSpace(TryGetString(args, "query"));
        // 2. Normalize observation screenshot budgets.
        if (driverTool == "get_window_state")
        {
            var includeScreenshot = TryGetBool(args, "include_screenshot");
            if (includeScreenshot is null)
            {
                // Default UIA-only to avoid flooding context with screenshots unless requested.
                args["include_screenshot"] = false;
                includeScreenshot = false;
            }
            if (TryGetBool(args, "include_accessibility_tree") == false && includeScreenshot == false)
                return Refuse("include_accessibility_tree 与 include_screenshot 不能同时为 false。");

            var cap = Math.Clamp(options.MaxImageDimension, 320, 1600);
            if (includeScreenshot == true)
            {
                var requested = TryGetInt(args, "max_image_dimension");
                // Never allow 0 (unbounded native resolution) or above configured cap.
                var clamped = requested is > 0 ? Math.Min(requested.Value, cap) : cap;
                args["max_image_dimension"] = clamped;
                if (TryGetInt(args, "max_dimension") is { } legacyDim)
                    args["max_dimension"] = legacyDim > 0 ? Math.Min(legacyDim, cap) : cap;
            }
            else
            {
                args.Remove("max_image_dimension");
                args.Remove("max_dimension");
            }
        }
        else if (driverTool == "verify_state")
        {
            if (TryGetBool(args, "include_screenshot") is null)
                args["include_screenshot"] = false;
        }

        // 3. Reuse BrowserGuard's deterministic payment-card / Chinese-ID redlines on text inputs.
        if (driverTool is "type_text" or "set_value")
        {
            var payloadText = TryGetString(args, driverTool == "type_text" ? "text" : "value");
            if (BrowserGuard.RefusalFor("fill", payloadText) is { } redline)
                return Refuse(redline.Replace("浏览器", "桌面应用", StringComparison.Ordinal));
        }

        // 4. Discovery tools are read-only once the user enabled Computer Use for this conversation.
        if (driverTool is "list_apps" or "list_windows")
        {
            if (driverTool == "list_apps" && ((args.ContainsKey("query") && TryGetString(args, "query") is null)
                || (args.ContainsKey("offset") && TryGetInt(args, "offset") is not >= 0)))
                return Refuse("query 应为应用名称，offset 应为非负整数。");
            if (driverTool == "list_windows")
            {
                // Strict-schema models often send zero/empty placeholders for optional filters.
                if (TryGetInt(args, "pid") is <= 0) args.Remove("pid");
                if (TryGetString(args, "app") is { Length: 0 }) args.Remove("app");
            }
            if (TryGetInt(args, "pid") is { } filterPid && IsProtectedOwnPid(filterPid, ownDriverPid))
                return Refuse("已拒绝：不能查询 MolaGPT 自身或驱动进程的窗口。");

            return new ApprovalPlan(
                NeedsApproval: false,
                Refusal: null,
                GrantKey: string.Empty,
                DisplayName: DisplayNameFor(driverTool, null),
                Description: string.Empty,
                Capabilities: ToolCapability.Read | ToolCapability.External,
                AlwaysAsk: false,
                HumanOnly: false,
                SessionOnlyGrant: true,
                AppLabel: null,
                SanitizedArgumentsJson: args.ToJsonString(CleanJson));
        }

        // 5. A plain application launch is distinct from running arguments or opening a URL.
        if (driverTool == "launch_app")
        {
            var targetLabel = TryGetString(args, "path")
                ?? TryGetString(args, "launch_path")
                ?? TryGetString(args, "aumid")
                ?? TryGetString(args, "name")
                ?? TryGetString(args, "bundle_id");
            if (string.IsNullOrWhiteSpace(targetLabel))
                return Refuse("launch_app 需要提供 path、name 或 aumid。");

            if (LooksLikeProtectedLaunchTarget(targetLabel))
                return Refuse("已拒绝：不允许启动受保护的系统安全组件或 MolaGPT 自身。");

            var name = Path.GetFileName(targetLabel.Trim('"'));
            var app = name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
            var hasArguments = args["additional_arguments"] is JsonArray { Count: > 0 }
                || args["urls"] is JsonArray { Count: > 0 };
            var restore = TryGetBool(args, "restore_only");
            if (args.ContainsKey("restore_only") && restore is null) return Refuse("restore_only 必须为布尔值。");
            if (restore == true)
            {
                if (args.Any(kv => kv.Key is not ("path" or "launch_path" or "restore_only" or "session") && kv.Value is not null)
                    || args["path"] is not null && args["launch_path"] is not null
                    || targetLabel.StartsWith(@"\\", StringComparison.Ordinal)
                    || conversationId is null || !_conversations.TryGetValue(conversationId, out var known)
                    || !known.LaunchNames.TryGetValue(targetLabel, out var registeredName))
                    return Refuse("恢复窗口需要使用本对话 computer_list_apps 返回的本机可执行文件路径，不接受启动参数。");
                return new ApprovalPlan(true, null, ConversationGrantPrefix(conversationId) + "restore",
                    $"恢复窗口 · {ShortLabel(registeredName)}", targetLabel, ToolCapability.Write,
                    true, IsHighImpactProcessName(name), true, registeredName, args.ToJsonString(CleanJson),
                    Foreground: false, TargetGeneration: Volatile.Read(ref _generation)) { RestorePath = targetLabel };
            }
            args.Remove("restore_only");
            var launchDetails = new List<string> { targetLabel };
            if (args["additional_arguments"] is JsonArray { Count: > 0 } parameters)
                launchDetails.Add(string.Join(" ", parameters));
            if (args["urls"] is JsonArray { Count: > 0 } urls)
                launchDetails.Add(string.Join("\n", urls));
            return new ApprovalPlan(
                NeedsApproval: true,
                Refusal: null,
                GrantKey: ConversationGrantPrefix(conversationId) + "launch",
                DisplayName: $"启动 {ShortLabel(app)}",
                Description: string.Join("\n", launchDetails),
                Capabilities: ToolCapability.Write,
                AlwaysAsk: true,
                HumanOnly: IsHighImpactProcessName(name) || targetLabel.StartsWith(@"\\", StringComparison.Ordinal)
                    || (hasArguments && SensitiveAction.IsMatch(string.Join(" ", launchDetails))),
                SessionOnlyGrant: true,
                AppLabel: app,
                SanitizedArgumentsJson: args.ToJsonString(CleanJson));
        }

        // 6. All window-targeted tools: verify element_token / capture / pid / window_id within this conversation.
        var generation = Volatile.Read(ref _generation);
        var state = !string.IsNullOrWhiteSpace(conversationId)
            ? _conversations.GetValueOrDefault(conversationId)
            : null;

        var pid = TryGetInt(args, "pid");
        var windowId = TryGetLong(args, "window_id");

        string? control = null;
        (int X, int Y)? elementOffset = null;
        if (TryGetString(args, "element_token") is { Length: > 0 } token)
        {
            var sep = token.IndexOf(':');
            if (sep <= 0)
                return Refuse("element_token 格式无效，请重新调用 computer_get_window_state 获取。");

            var snapshotId = token[..sep];
            if (state is null || !state.Snapshots.TryGetValue(snapshotId, out var snap))
                return Refuse("该 element_token 不属于当前对话或已失效，请重新调用 computer_get_window_state。");

            if (pid is { } explicitPid && explicitPid != snap.Pid)
                return Refuse("element_token 与提供的 pid 不匹配，请重新获取窗口状态。");
            if (windowId is { } explicitWid && explicitWid != snap.WindowId)
                return Refuse("element_token 与提供的 window_id 不匹配，请重新获取窗口状态。");

            if (int.TryParse(token.AsSpan(sep + 1), out var index))
            {
                snap.Labels.TryGetValue(index, out control);
                if (snap.Centers.TryGetValue(index, out var center)) elementOffset = center;
            }

            pid ??= snap.Pid;
            windowId ??= snap.WindowId;
        }

        if (pid is null && windowId is { } widOnly && state is not null && state.Windows.TryGetValue(widOnly, out var byWid))
        {
            pid = byWid.Pid;
        }

        if (pid is null || pid <= 0)
            return Refuse("缺少有效的目标窗口 pid（或本会话的 element_token），请先调用 computer_list_windows 确认目标窗口。");

        var targetPid = pid.Value;

        // Hard-block own process (MolaGPT Desktop & approval dialog) and own Cua Driver process.
        if (IsProtectedOwnPid(targetPid, ownDriverPid))
            return Refuse("已拒绝：禁止观察或操作 MolaGPT 自身窗口或审批对话框。");

        // Resolve real process/window identity.
        VerifiedWindow? verifiedWindow = null;
        if (windowId is { } wid && state is not null)
            state.Windows.TryGetValue(wid, out verifiedWindow);
        if (verifiedWindow is not null && verifiedWindow.Pid != targetPid)
            return Refuse("窗口与目标进程不匹配，请重新获取窗口列表。");
        if (windowId is null && state is not null)
        {
            var pidWindows = state.Windows.Values.Where(w => w.Pid == targetPid).ToArray();
            if (pidWindows.Length == 1)
            {
                verifiedWindow = pidWindows[0];
                windowId = verifiedWindow.WindowId;
                args["window_id"] = windowId.Value;
                if (args["target"] is JsonObject tObj && tObj["window_id"] is null)
                    tObj["window_id"] = windowId.Value;
            }
            else if (pidWindows.Length > 1 && alreadyRefreshed)
            {
                return Refuse("目标应用存在多个窗口，请先调用 computer_list_windows 并在参数中指定 window_id。");
            }
        }

        VerifiedApp? verifiedApp = null;
        state?.Apps.TryGetValue(targetPid, out verifiedApp);

        // If we haven't seen this pid/window in our verified cache yet, ask Runtime to refresh list_windows once.
        if (verifiedWindow is null && !alreadyRefreshed)
        {
            return new ApprovalPlan(
                NeedsApproval: false,
                Refusal: null,
                GrantKey: string.Empty,
                DisplayName: string.Empty,
                Description: string.Empty,
                Capabilities: ToolCapability.None,
                AlwaysAsk: false,
                HumanOnly: false,
                SessionOnlyGrant: true,
                AppLabel: null,
                SanitizedArgumentsJson: args.ToJsonString(CleanJson),
                NeedsWindowRefresh: true,
                TargetPid: targetPid);
        }

        if (verifiedWindow is null)
            return Refuse("未找到目标窗口，请重新获取窗口列表。");

        var osProcName = TryGetOsProcessName(targetPid, out var description);
        var rawAppName = !string.IsNullOrWhiteSpace(osProcName)
            ? osProcName!
            : verifiedWindow.AppName ?? verifiedApp?.Name;

        // Defense in depth: re-check OS process name against own binary & security/UAC processes.
        if (IsHardBlockedProcessName(rawAppName) || IsHardBlockedProcessName(verifiedWindow.AppName))
            return Refuse($"已拒绝：目标进程（{rawAppName ?? $"PID {targetPid}"}）属于受保护的安全界面或 MolaGPT 自身，不允许操作。");

        var normalizedAppKey = NormalizeAppKey(rawAppName);
        var appName = string.IsNullOrWhiteSpace(rawAppName) ? $"进程 {targetPid}" : Path.GetFileName(rawAppName);
        if (appName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) appName = appName[..^4];
        // Display metadata must never participate in process checks or grant keys.
        if (!string.IsNullOrWhiteSpace(description))
            appName = ShortLabel(description);
        var title = verifiedWindow.Title;
        var mode = TryGetString(args, "delivery_mode");
        if (args.ContainsKey("delivery_mode") && mode is not ("background" or "foreground"))
            return Refuse("delivery_mode 仅支持 background 或 foreground。");
        var foreground = mode == "foreground";
        var observe = driverTool is "get_window_state" or "verify_state" or "zoom";
        var routine = observe || driverTool is "bring_to_front" or "set_window_frame";
        var systemTool = IsHighImpactProcessName(rawAppName) || IsHighImpactProcessName(verifiedWindow.AppName);
        var key = TryGetString(args, "key") ?? (args["keys"] is JsonArray chord ? string.Join("+", chord) : null);
        if (args["modifiers"] is JsonArray { Count: > 0 } mods)
            key = string.Join("+", mods) + "+" + key;
        var menu = driverTool != "invoke_menu" ? null
            : args["path"] is JsonArray items ? string.Join(" › ", items) : TryGetString(args, "path");
        var input = TryGetString(args, driverTool == "set_value" ? "value" : "text");
        var click = driverTool is "click" or "double_click" or "right_click";
        var pixel = (click || driverTool is "type_text" or "press_key" or "hotkey")
            && (args["x"] is not null || args["y"] is not null);
        string? Hit(string xKey, string yKey)
        {
            if (TryGetBool(args, "from_zoom") == true || windowId is not { } hitWindow || state is null
                || !state.Regions.TryGetValue((targetPid, hitWindow), out var regions)
                || TryGetDouble(args, xKey) is not { } x || TryGetDouble(args, yKey) is not { } y) return null;
            return regions.FirstOrDefault(r => r.Contains(x, y))?.Label;
        }
        var point = pixel ? Hit("x", "y") : null;
        var start = driverTool == "drag" ? Hit("from_x", "from_y") : null;
        var end = driverTool == "drag" ? Hit("to_x", "to_y") : null;
        var unknownPoint = (pixel && point is null) || (driverTool == "drag" && (start is null || end is null))
            || (click && control is null && point is null);
        control ??= point;
        var target = menu ?? control;
        var isMessaging = MessagingApps.Contains(normalizedAppKey);
        var chordInfo = AnalyzeKeyChord(args);
        var submit = driverTool is "press_key" or "hotkey" && (chordInfo.IsSubmit || (isMessaging && chordInfo.IsAltS));
        var hasNewlineInput = input?.IndexOfAny(['\r', '\n']) >= 0;
        if (pixel && args["element_token"] is not null)
            return Refuse("请使用控件标识或坐标中的一种定位方式。");
        var singlePointClick = click && pixel
            && args["modifier"] is null or JsonArray { Count: 0 } && args["modifiers"] is null or JsonArray { Count: 0 }
            && args["button"]?.ToString() is null or "left" or "right" && args["action"] is null
            && (args["count"] is null || TryGetInt(args, "count") is 1 or 2);

        var reviewPoint = isMessaging && pixel && (singlePointClick || driverTool == "type_text");
        var sensitive = !routine && (
            (Terminals.Contains(normalizedAppKey) && driverTool is "type_text" or "set_value" or "press_key" or "hotkey")
            || (systemTool && input is not null && SensitiveAction.IsMatch(input))
            || (target is not null && SensitiveAction.IsMatch(target))
            || (point is not null && SensitiveAction.IsMatch(point))
            || (start is not null && SensitiveAction.IsMatch(start)) || (end is not null && SensitiveAction.IsMatch(end))
            || (isMessaging && pixel && !reviewPoint)
            || (unknownPoint && (systemTool
                || (isMessaging && !reviewPoint)
                || string.IsNullOrEmpty(normalizedAppKey)))
            || chordInfo.IsDelete
            || (submit && (systemTool || isMessaging))
            || (isMessaging && hasNewlineInput));
        var alwaysAsk = sensitive || reviewPoint
            || unknownPoint
            || (!routine && (systemTool || driverTool == "invoke_menu"))
            || string.IsNullOrEmpty(normalizedAppKey) || windowId is null || state is null;

        var facts = new List<ComputerFact>();
        void Fact(string? label, string value) => facts.Add(new(label, value));
        if (mayCapture) Fact("截图", "无可用控件时附带窗口截图");
        if (unknownPoint && alwaysAsk) Fact("警告", "无法识别目标控件，请核对操作位置。");
        if (!string.IsNullOrWhiteSpace(title) && !string.Equals(title, appName, StringComparison.OrdinalIgnoreCase))
            Fact("窗口", title);
        if (!string.IsNullOrWhiteSpace(target) && !(click && control is not null))
            Fact("目标", target);
        else if (args["x"] is not null && args["y"] is not null)
            Fact("位置", $"({args["x"]}, {args["y"]})");
        if (driverTool == "set_window_frame")
            Fact("大小", $"{args["width"]} × {args["height"]}");
        if (driverTool == "drag")
            Fact("拖动", $"({args["from_x"]}, {args["from_y"]}) → ({args["to_x"]}, {args["to_y"]})");
        if (start is not null || end is not null) Fact("目标", $"{start ?? "?"} → {end ?? "?"}");
        if (key is not null) Fact("按键", key);
        if (input is not null) Fact("输入内容", input);
        if (foreground && driverTool != "bring_to_front") Fact("前台", "将切换到前台");
        var action = observe && TryGetBool(args, "include_screenshot") == true
            ? "截取窗口" : DisplayNameFor(driverTool, null);

        var display = $"{action} · {appName}";
        if (click && control is not null)
        {
            var verb = driverTool switch { "double_click" => "双击", "right_click" => "右键点击", _ => "点击" };
            display = $"在 {appName} 中{verb}「{control}」";
        }

        var grantScope = mayCapture || TryGetBool(args, "include_screenshot") == true || driverTool == "zoom"
            ? "capture" : observe ? "read" : "write";
        var grantKey = alwaysAsk
            ? $"{ConversationGrantPrefix(conversationId)}once:{driverTool}:{targetPid}:{windowId}"
            : $"{ConversationGrantPrefix(conversationId)}{verifiedWindow.GrantId:N}:{normalizedAppKey}:{targetPid}:{windowId}:{grantScope}";

        return new ApprovalPlan(
            NeedsApproval: true,
            Refusal: null,
            GrantKey: grantKey,
            DisplayName: display,
            Description: string.Join("\n", facts.Select(f => f.Label is null ? f.Value : $"{f.Label}　{f.Value}")),
            Capabilities: observe ? ToolCapability.Read | ToolCapability.External : ToolCapability.Write,
            AlwaysAsk: alwaysAsk,
            HumanOnly: sensitive,
            SessionOnlyGrant: true,
            AppLabel: appName,
            SanitizedArgumentsJson: args.ToJsonString(CleanJson),
            TargetPid: targetPid,
            Routine: routine && !alwaysAsk,
            TargetWindow: verifiedWindow.WindowId,
            Foreground: foreground || driverTool == "bring_to_front",
            ElementOffset: elementOffset,
            TargetGeneration: generation,
            Facts: facts, MayCapture: mayCapture, ReviewPoint: reviewPoint)
        {
            Messaging = isMessaging,
            PointClick = singlePointClick
        };
    }

    /// <summary>
    /// Removes MolaGPT Desktop's own windows/apps and driver processes from
    /// discovery results so the model never attempts to inspect or click them.
    /// </summary>
    public static JsonElement? FilterProtectedProcessesFromStructured(JsonElement? structured, int? driverPid)
    {
        if (structured is not { ValueKind: JsonValueKind.Object or JsonValueKind.Array } elem)
            return structured;
        try
        {
            var node = JsonNode.Parse(elem.GetRawText());
            if (node is null || !FilterProtectedNode(node, driverPid)) return structured;
            using var doc = JsonDocument.Parse(node.ToJsonString(CleanJson));
            return doc.RootElement.Clone();
        }
        catch
        {
            return structured;
        }
    }

    private static bool FilterProtectedNode(JsonNode node, int? driverPid)
    {
        var changed = false;
        if (node is JsonArray arr)
        {
            changed |= FilterArray(arr, driverPid);
        }
        else if (node is JsonObject obj)
        {
            changed |= obj.Remove("_legacy_windows");
            if (obj["windows"] is JsonArray windows)
            {
                if (FilterArray(windows, driverPid))
                {
                    changed = true;
                    if (obj["count"] is not null) obj["count"] = windows.Count;
                }
            }
            if (obj["apps"] is JsonArray apps)
            {
                if (FilterArray(apps, driverPid))
                {
                    changed = true;
                    if (obj["count"] is not null) obj["count"] = apps.Count;
                }
            }
        }
        return changed;
    }

    private static bool FilterArray(JsonArray arr, int? driverPid)
    {
        var changed = false;
        for (var i = arr.Count - 1; i >= 0; i--)
        {
            if (arr[i] is not JsonObject item) continue;
            var pid = TryGetInt(item, "pid");
            var name = TryGetString(item, "app_name") ?? TryGetString(item, "name");
            if ((pid is > 0 && IsProtectedOwnPid(pid.Value, driverPid))
                || IsHardBlockedProcessName(name))
            {
                arr.RemoveAt(i);
                changed = true;
            }
        }
        return changed;
    }

    // ---- Driver response ingestion -----------------------------------------

    private static JsonDocument? TryParsePayload(JsonElement? structured, string? textFallback, out JsonElement root)
    {
        if (structured is { ValueKind: JsonValueKind.Object or JsonValueKind.Array } elem)
        {
            root = elem;
            return null;
        }
        if (!string.IsNullOrWhiteSpace(textFallback))
        {
            try
            {
                var doc = JsonDocument.Parse(textFallback);
                root = doc.RootElement;
                return doc;
            }
            catch (JsonException) { }
        }
        root = default;
        return null;
    }

    private static void RecordApps(ConversationState state, JsonElement root)
    {
        JsonElement list = root.ValueKind == JsonValueKind.Array
            ? root
            : root.TryGetProperty("apps", out var apps) && apps.ValueKind == JsonValueKind.Array
                ? apps
                : default;
        if (list.ValueKind != JsonValueKind.Array) return;

        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var name = TryReadString(item, "name") ?? string.Empty;
            var launchPath = TryReadString(item, "launch_path");
            if (name.Length > 0 && launchPath is not null && Path.IsPathFullyQualified(launchPath)
                && launchPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                state.LaunchNames[launchPath] = name;
            if (name.Length > 0 && TryReadInt(item, "pid", out var pid) && pid > 0)
                state.Apps[pid] = new VerifiedApp(pid, name, launchPath);
        }
    }

    private static void RememberWindow(ConversationState state, VerifiedWindow window)
    {
        if (state.Windows.TryGetValue(window.WindowId, out var previous) && previous.Pid == window.Pid)
        {
            window = window with { GrantId = previous.GrantId };
        }
        state.Windows[window.WindowId] = window;
    }

    private static void RecordWindows(ConversationState state, JsonElement root, int? fullWindowPid = null)
    {
        JsonElement list = root.ValueKind == JsonValueKind.Array
            ? root
            : root.TryGetProperty("windows", out var windows) && windows.ValueKind == JsonValueKind.Array
                ? windows
                : default;
        if (list.ValueKind != JsonValueKind.Array) return;

        var missing = fullWindowPid is > 0
            ? state.Windows.Values.Where(w => w.Pid == fullWindowPid).Select(w => w.WindowId).ToHashSet()
            : null;
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !TryReadInt(item, "pid", out var pid) || pid <= 0
                || !TryReadLong(item, "window_id", out var wid) || wid <= 0)
            {
                missing = null; // Never prune on an incomplete response.
                continue;
            }
            if (pid == fullWindowPid) missing?.Remove(wid);
            var appName = TryReadString(item, "app_name") ?? TryReadString(item, "app") ?? string.Empty;
            var title = TryReadString(item, "title") ?? string.Empty;
            var minimized = item.TryGetProperty("minimized", out var min) && min.ValueKind == JsonValueKind.True;
            RememberWindow(state, new VerifiedWindow(pid, wid, appName, title, minimized));
            if (appName.Length > 0)
                state.Apps[pid] = new VerifiedApp(pid, appName, null);
        }
        if (missing is null || fullWindowPid is not int owner) return;
        foreach (var window in missing)
            ForgetWindow(state, owner, window);
    }

    internal void InvalidateWindow(string? conversationId, int pid, long window)
    {
        if (conversationId is not null && _conversations.TryGetValue(conversationId, out var state))
            ForgetWindow(state, pid, window);
    }

    private static void ForgetWindow(ConversationState state, int owner, long window)
    {
        if (state.Windows.TryGetValue(window, out var previous) && previous.Pid == owner)
            state.Windows.TryRemove(window, out _);
        state.Regions.TryRemove((owner, window), out _);
        foreach (var (id, snap) in state.Snapshots)
            if (snap.Pid == owner && snap.WindowId == window) state.Snapshots.TryRemove(id, out _);
    }

    private static void RecordLaunched(ConversationState state, JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return;
        if (TryReadInt(root, "pid", out var pid) && pid > 0)
        {
            var name = TryReadString(root, "name") ?? string.Empty;
            if (name.Length > 0)
                state.Apps[pid] = new VerifiedApp(pid, name, null);
        }
        RecordWindows(state, root);
    }

    private static void RecordSnapshot(ConversationState state, JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return;
        if (!TryReadInt(root, "pid", out var pid) || pid <= 0) return;
        if (!TryReadLong(root, "window_id", out var wid) || wid <= 0) return;
        state.Windows.TryGetValue(wid, out var previous);
        if (previous?.Pid != pid) previous = null;
        var appName = TryReadString(root, "app_name") ?? previous?.AppName ?? string.Empty;
        var title = TryReadString(root, "window_title") ?? previous?.Title ?? string.Empty;
        RememberWindow(state, new VerifiedWindow(pid, wid, appName, title, false));

        var sinceStatus = TryReadString(root, "since_status");
        var sinceBase = TryReadString(root, "since");
        var isDelta = sinceStatus is "no_change" or "diff";
        var keepRegions = sinceStatus == "no_change" && TryReadString(root, "capture_id") is null;
        if (!keepRegions) state.Regions.TryRemove((pid, wid), out _);
        var snapshotId = TryReadString(root, "snapshot_id");
        if (string.IsNullOrWhiteSpace(snapshotId)) return;

        // Retain control labels for approvals, never the editable values or full tree.
        // For incremental `since` responses, inherit unchanged labels/centers from the
        // base snapshot before expiring old snapshots so sensitive controls stay known.
        var labels = new Dictionary<int, string>();
        var centers = new Dictionary<int, (int X, int Y)>();
        if (isDelta && !string.IsNullOrWhiteSpace(sinceBase)
            && state.Snapshots.TryGetValue(sinceBase, out var baseSnap)
            && baseSnap.Pid == pid && baseSnap.WindowId == wid)
        {
            foreach (var kv in baseSnap.Labels) labels[kv.Key] = kv.Value;
            foreach (var kv in baseSnap.Centers) centers[kv.Key] = kv.Value;
        }

        if (root.TryGetProperty("invalidated_snapshot_ids", out var expired) && expired.ValueKind == JsonValueKind.Array)
            foreach (var id in expired.EnumerateArray())
                if (id.ValueKind == JsonValueKind.String)
                    state.Snapshots.TryRemove(id.GetString()!, out _);

        if (TryReadString(root, "tree_markdown") is { } tree)
        {
            foreach (Match row in Regex.Matches(tree, """(?m)^[ \t-]*\[(\d+)\]\s+[\w.]+[ \t]+"([^"\r\n]{1,180})"""))
                if (int.TryParse(row.Groups[1].Value, out var index))
                    labels[index] = row.Groups[2].Value;
        }
        if (sinceStatus == "diff" && TryReadString(root, "tree_diff") is { } diff)
        {
            foreach (Match removed in Regex.Matches(diff, """(?m)^[ \t]*-[ \t]*\[(\d+)\]"""))
                if (int.TryParse(removed.Groups[1].Value, out var index))
                {
                    labels.Remove(index);
                    centers.Remove(index);
                }
            foreach (Match updated in Regex.Matches(diff, """(?m)^[ \t]*[+~][ \t]*\[(\d+)\]\s+[\w.]+[ \t]+"([^"\r\n]{1,180})"""))
                if (int.TryParse(updated.Groups[1].Value, out var index))
                    labels[index] = updated.Groups[2].Value;
        }
        foreach (var old in state.Snapshots)
            if (old.Value.Pid == pid && old.Value.WindowId == wid) state.Snapshots.TryRemove(old.Key, out _);
        // Screen frames are for the overlay only. Hit-test in delivered screenshot pixels.
        var regions = new List<HitRegion>();
        var bounds = root.TryGetProperty("window_bounds", out var b) ? b : default;
        if (root.TryGetProperty("elements", out var elements) && elements.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in elements.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || !TryReadInt(item, "element_index", out var i)) continue;
                if (bounds.ValueKind == JsonValueKind.Object && TryReadInt(bounds, "x", out var left) && TryReadInt(bounds, "y", out var top)
                    && item.TryGetProperty("frame", out var frame) && frame.ValueKind == JsonValueKind.Object
                    && TryReadInt(frame, "x", out var x) && TryReadInt(frame, "y", out var y)
                    && TryReadInt(frame, "w", out var w) && TryReadInt(frame, "h", out var h) && w > 0 && h > 0)
                    centers[i] = (x + w / 2 - left, y + h / 2 - top);

                var itemLabel = TryReadString(item, "label") ?? TryReadString(item, "name");
                if (!string.IsNullOrWhiteSpace(itemLabel)) labels[i] = ShortLabel(itemLabel, 180);
                if (!item.TryGetProperty("screenshot_frame", out var rect) || rect.ValueKind != JsonValueKind.Object
                    || !TryReadDouble(rect, "x", out var rx) || !TryReadDouble(rect, "y", out var ry)
                    || !TryReadDouble(rect, "w", out var rw) || !TryReadDouble(rect, "h", out var rh) || rw <= 0 || rh <= 0)
                    continue;
                var label = labels.GetValueOrDefault(i) ?? itemLabel;
                if (!string.IsNullOrWhiteSpace(label)
                    && TryReadString(item, "role") is not ("Window" or "Pane" or "Group" or "Document"))
                    regions.Add(new HitRegion(rx, ry, rw, rh, ShortLabel(label, 180)));
            }
        }
        if (regions.Count > 0)
            state.Regions[(pid, wid)] = regions.OrderBy(r => r.Width * r.Height).ToArray();
        else if (!keepRegions)
            state.Regions.TryRemove((pid, wid), out _);
        state.Snapshots[snapshotId!] = (pid, wid, labels, centers);
        // Trim oldest snapshots if a very long conversation accumulates many reads.
        if (state.Snapshots.Count > 128)
        {
            foreach (var key in state.Snapshots.Keys.Take(state.Snapshots.Count - 64))
                state.Snapshots.TryRemove(key, out _);
        }
    }

    // ---- Helpers -----------------------------------------------------------

    private static ApprovalPlan Refuse(string reason) => new(
        NeedsApproval: false,
        Refusal: reason,
        GrantKey: string.Empty,
        DisplayName: "计算机使用",
        Description: string.Empty,
        Capabilities: ToolCapability.None,
        AlwaysAsk: true,
        HumanOnly: true,
        SessionOnlyGrant: true,
        AppLabel: null,
        SanitizedArgumentsJson: "{}");

    private static bool IsHardBlockedProcessName(string? raw)
    {
        var key = NormalizeAppKey(raw);
        if (string.IsNullOrEmpty(key)) return false;
        if (HardBlockedProcesses.Contains(key)) return true;
        if (!string.IsNullOrEmpty(OwnExecutableName)
            && string.Equals(key, OwnExecutableName, StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    private static bool IsHighImpactProcessName(string? raw)
    {
        var key = NormalizeAppKey(raw);
        return !string.IsNullOrEmpty(key) && (HighImpactProcesses.Contains(key) || Terminals.Contains(key));
    }

    private static bool LooksLikeProtectedLaunchTarget(string target)
    {
        var trimmed = target.Trim().Trim('"');
        var file = Path.GetFileNameWithoutExtension(trimmed);
        return IsHardBlockedProcessName(file) || IsHardBlockedProcessName(trimmed);
    }

    private static string NormalizeAppKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var name = raw.Trim();
        var file = Path.GetFileName(name);
        if (file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            file = file[..^4];
        return file.Trim().ToLowerInvariant();
    }

    private static readonly HashSet<string> MessagingApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "qq", "wechat", "weixin", "wxwork", "telegram", "slack", "teams", "ms-teams", "outlook",
        "olk", "dingtalk", "feishu", "lark", "discord", "whatsapp", "thunderbird", "foxmail"
    };

    private static readonly Regex SensitiveAction = new(
        @"删除|移到回收站|清空回收站|永久移除|发送|发布|发表|提交|转发|确认|付款|支付|转账|下单|提交订单|确认购买|更改密码|修改密码|关闭防护|禁用防护|安全设置|恢复出厂|格式化磁盘|\b(delete|remove-item|erase|rmdir|send|post|publish|submit|forward|confirm|pay|checkout|place order|transfer money|change password|disable protection|security settings)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private readonly record struct KeyChordInfo(bool IsSubmit, bool IsAltS, bool IsDelete);

    private static KeyChordInfo AnalyzeKeyChord(JsonObject args)
    {
        var modifiers = new HashSet<string>(StringComparer.Ordinal);
        var primaries = new HashSet<string>(StringComparer.Ordinal);

        void ConsumeToken(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return;
            var trimmed = raw.Trim();
            if (trimmed.Length > 1 && trimmed.Contains('+'))
            {
                foreach (var part in trimmed.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    ConsumeToken(part);
                return;
            }

            var norm = NormalizeKeyToken(trimmed);
            if (norm is "ctrl" or "alt" or "cmd" or "shift")
                modifiers.Add(norm);
            else
                primaries.Add(norm);
        }

        if (args["modifiers"] is JsonArray mods)
            foreach (var item in mods)
                if (item is JsonValue v && v.TryGetValue<string>(out var s)) ConsumeToken(s);

        if (args["keys"] is JsonArray keys)
            foreach (var item in keys)
                if (item is JsonValue v && v.TryGetValue<string>(out var s)) ConsumeToken(s);

        if (TryGetString(args, "key") is { } single)
            ConsumeToken(single);

        if (primaries.Count == 0)
            return default;

        var onlyNone = modifiers.Count == 0;
        var onlyAlt = modifiers.Count == 1 && modifiers.Contains("alt");
        var onlyShift = modifiers.Count == 1 && modifiers.Contains("shift");

        return new KeyChordInfo(
            IsSubmit: primaries.Contains("enter"),
            IsAltS: primaries.Contains("s") && onlyAlt,
            IsDelete: primaries.Contains("delete") && (onlyNone || onlyShift));
    }

    private static string NormalizeKeyToken(string token) => token.ToLowerInvariant() switch
    {
        "control" or "ctrl" or "lctrl" or "rctrl" or "lcontrol" or "rcontrol" => "ctrl",
        "alt" or "menu" or "option" or "lalt" or "ralt" or "lmenu" or "rmenu" => "alt",
        "cmd" or "command" or "meta" or "win" or "lwin" or "rwin" or "super" => "cmd",
        "shift" or "lshift" or "rshift" => "shift",
        "enter" or "return" or "kp_enter" or "numpadenter" or "numpad_enter" => "enter",
        "del" or "delete" => "delete",
        "ins" or "insert" => "insert",
        var other => other
    };

    private static string ShortLabel(string value, int max = 40)
    {
        var s = value.Trim();
        return s.Length <= max ? s : s[..(max - 1)] + "…";
    }

    private static string? TryGetOsProcessName(int pid, out string? description)
    {
        description = null;
        string? name = null;
        try
        {
            using var proc = Process.GetProcessById(pid);
            name = proc.ProcessName;
            description = proc.MainModule?.FileVersionInfo.FileDescription;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException
            or System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException or NotSupportedException) { }
        return name;
    }

    private static string? ResolveOwnProcessName()
    {
        try
        {
            using var proc = Process.GetCurrentProcess();
            return NormalizeAppKey(proc.ProcessName);
        }
        catch
        {
            return "molagpt.app";
        }
    }

    public static string DisplayNameFor(string driverTool, string? appName)
    {
        var action = driverTool switch
        {
            "wait" => "等待",
            "list_apps" => "列出桌面应用",
            "list_windows" => "列出应用窗口",
            "launch_app" => "启动桌面应用",
            "restore_window" => "恢复应用窗口",
            "get_window_state" => "查看窗口状态",
            "verify_state" => "验证窗口状态",
            "zoom" => "局部放大截图",
            "click" => "点击窗口控件",
            "double_click" => "双击窗口控件",
            "right_click" => "右键点击控件",
            "type_text" => "向窗口输入文字",
            "set_value" => "设置控件值",
            "press_key" => "发送按键",
            "hotkey" => "发送快捷键",
            "scroll" => "滚动窗口",
            "drag" => "拖拽操作",
            "invoke_menu" => "调用应用菜单",
            "set_window_frame" => "调整窗口位置与大小",
            "bring_to_front" => "将窗口切换至前台",
            _ => "计算机使用"
        };
        return string.IsNullOrWhiteSpace(appName) ? action : $"{action} · {ShortLabel(appName, 24)}";
    }

    private static string? TryGetString(JsonObject obj, string key) =>
        obj[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static bool? TryGetBool(JsonObject obj, string key) =>
        obj[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

    private static int? TryGetInt(JsonObject obj, string key) =>
        obj[key] is JsonValue v && v.TryGetValue<int>(out var n) ? n : null;

    private static double? TryGetDouble(JsonObject obj, string key) =>
        obj[key] is JsonValue v && v.TryGetValue<double>(out var n) && double.IsFinite(n) ? n : null;

    private static long? TryGetLong(JsonObject obj, string key) =>
        obj[key] is JsonValue v && v.TryGetValue<long>(out var n) ? n : null;

    private static string? TryReadString(JsonElement elem, string key) =>
        elem.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    private static bool TryReadDouble(JsonElement elem, string key, out double value)
    {
        if (elem.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.Number
            && p.TryGetDouble(out value) && double.IsFinite(value))
            return true;
        value = 0;
        return false;
    }

    private static bool TryReadInt(JsonElement elem, string key, out int value)
    {
        if (elem.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out value))
            return true;
        value = 0;
        return false;
    }

    private static bool TryReadLong(JsonElement elem, string key, out long value)
    {
        if (elem.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt64(out value))
            return true;
        value = 0;
        return false;
    }
}
