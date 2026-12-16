using System.Text.Json;
using ModelContextProtocol.Protocol;

namespace MolaGPT.Core.Chat.Tools.ComputerUse;

// One turn only. Foreground preflight also runs outside the driver lock.
internal sealed class ComputerUseDelivery
{
    private readonly HashSet<(int Pid, long Window, string Tool)> _backgroundUnavailable = [];

    public string? CheckForeground(string tool, int? pid, long? window)
    {
        if (tool == "bring_to_front") return null;
        if (pid is > 0 && window is > 0)
        {
            lock (_backgroundUnavailable)
                if (_backgroundUnavailable.Contains((pid.Value, window.Value, tool))) return null;
        }
        return "未执行。仅当同一窗口的该操作明确返回 background_unavailable 后才可切换前台。已投递的操作请先核对结果，勿重复提交。";
    }

    public void Observe(ComputerUseOperation op, CallToolResult result)
    {
        if (op.Tool is "get_window_state" or "verify_state" or "zoom" or "list_apps" or "list_windows" or "bring_to_front") return;
        if (!op.Foreground && op.Pid is > 0 && op.WindowId is > 0)
        {
            var key = (op.Pid.Value, op.WindowId.Value, op.Tool);
            lock (_backgroundUnavailable)
            {
                if (result.IsError != true) _backgroundUnavailable.Remove(key);
                else if (result.StructuredContent is { ValueKind: JsonValueKind.Object } data
                    && data.TryGetProperty("code", out var code) && code.ToString() == "background_unavailable")
                    _backgroundUnavailable.Add(key);
            }
        }
    }
}
