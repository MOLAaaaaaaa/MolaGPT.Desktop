using System.Collections.Concurrent;
using System.Text.Json;
using ModelContextProtocol.Protocol;

namespace MolaGPT.Core.Chat.Tools.ComputerUse;

// Turn-scoped, window-level foreground allowance. Foreground preflight also runs outside the driver lock.
internal sealed class ComputerUseDelivery
{
    private readonly ConcurrentDictionary<(string? Conversation, int Pid, long Window), (WeakReference<ComputerUseTurn> Turn, long Version)> _foregroundAllowed = new();

    public string? CheckForeground(ComputerUseTurn? turn, string tool, int? pid, long? window)
    {
        if (tool == "bring_to_front") return null;
        if (pid is > 0 && window is > 0
            && turn is not null && !turn.Ended.IsCancellationRequested
            && _foregroundAllowed.TryGetValue((turn.ConversationId, pid.Value, window.Value), out var grant)
            && grant.Turn.TryGetTarget(out var owner) && owner == turn && grant.Version == turn.PauseVersion)
            return null;
        return "未执行。本轮该窗口尚无前台升级信号，请勿重复请求前台。已投递的操作请先核对结果，勿重复提交。";
    }

    public void Observe(string? conversationId, ComputerUseOperation op, CallToolResult result)
    {
        if (op.Tool is "get_window_state" or "verify_state" or "zoom" or "list_apps" or "list_windows" or "bring_to_front") return;
        if (op.Foreground || op.Pid is not > 0 || op.WindowId is not > 0) return;
        if (result.StructuredContent is not { ValueKind: JsonValueKind.Object } data) return;

        var backgroundUnavailable = result.IsError == true
            && data.TryGetProperty("code", out var code)
            && code.ToString() == "background_unavailable";
        var suspectedNoop = data.TryGetProperty("effect", out var effect)
            && effect.ToString() == "suspected_noop";

        var requestsForeground = data.TryGetProperty("escalation", out var escalation)
            && escalation.ValueKind == JsonValueKind.Object
            && ((escalation.TryGetProperty("target", out var target) && target.ToString() == "foreground")
                || (escalation.TryGetProperty("recommended", out var recommended) && recommended.ToString() == "foreground"));
        if (backgroundUnavailable || suspectedNoop || requestsForeground)
            _foregroundAllowed[(conversationId, op.Pid.Value, op.WindowId.Value)] = (new(op.Turn), op.Turn.PauseVersion);
    }

    public void ClearWindow(string? conversationId, int pid, long window) =>
        _foregroundAllowed.TryRemove((conversationId, pid, window), out _);

    public void ClearConversation(string? conversationId, ComputerUseTurn? turn = null)
    {
        foreach (var entry in _foregroundAllowed)
            if (entry.Key.Conversation == conversationId
                && (turn is null || entry.Value.Turn.TryGetTarget(out var owner) && owner == turn))
                _foregroundAllowed.TryRemove(entry);
    }

    public void ClearAll() => _foregroundAllowed.Clear();
}
