using System.Text.Json;

namespace MolaGPT.Core.Chat.Tools.ComputerUse;

/// <summary>
/// Metadata-only activity log for Computer Use actions.
/// Never records typed text, screenshots, or accessibility trees — only timestamp,
/// action name, target app label, success status, and short error/approval note.
/// </summary>
public sealed class ComputerUseActivityLog
{
    public const int Capacity = 200;

    private readonly object _gate = new();
    private readonly LinkedList<ComputerUseActivityEntry> _entries = new();
    private readonly Action<string>? _save;

    public event EventHandler<ComputerUseActivityEntry>? Recorded;

    public ComputerUseActivityLog(Func<string?>? load = null, Action<string>? save = null)
    {
        _save = save;
        if (load?.Invoke() is { Length: > 0 } raw) Restore(raw);
    }

    public IReadOnlyList<ComputerUseActivityEntry> Recent()
    {
        lock (_gate) return _entries.ToArray();
    }

    public void Record(ComputerUseActivityEntry entry)
    {
        lock (_gate)
        {
            _entries.AddFirst(entry);
            while (_entries.Count > Capacity) _entries.RemoveLast();
            Persist();
        }
        Recorded?.Invoke(this, entry);
    }

    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
            Persist();
        }
        Recorded?.Invoke(this, ComputerUseActivityEntry.Empty);
    }

    private void Persist()
    {
        if (_save is null) return;
        try { _save(JsonSerializer.Serialize(_entries)); }
        catch { /* logging failure must never fail a tool call */ }
    }

    private void Restore(string raw)
    {
        try
        {
            var restored = JsonSerializer.Deserialize<List<ComputerUseActivityEntry>>(raw);
            if (restored is null) return;
            foreach (var entry in restored.Take(Capacity)) _entries.AddLast(entry);
        }
        catch (JsonException)
        {
            // Corrupted history should not break settings UI.
        }
    }
}

public sealed record ComputerUseActivityEntry(
    DateTimeOffset At,
    string Action,
    string? App = null,
    bool Success = true,
    string? Note = null)
{
    public static readonly ComputerUseActivityEntry Empty = new(default, string.Empty);
}

public static class ComputerUseOutcome
{
    public const string Unverified = "已投递，待核对";

    // Older Pi histories stored every unverified delivery as a failed call.
    public static string? Status(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object) return null;
        if (result.TryGetProperty("structuredContent", out var data) && data.ValueKind == JsonValueKind.Object)
        {
            if (data.TryGetProperty("code", out var code) && code.ToString() == "background_unavailable")
                return "后台操作不可用";
            if (data.TryGetProperty("effect", out var effect))
            {
                switch (effect.ToString())
                {
                    case "unverifiable": return Unverified;
                    case "partial": return "部分完成";
                    case "suspected_noop": return "疑似未生效";
                }
            }
        }
        return result.TryGetProperty("error", out var error) ? StatusForError(error.ToString()) : null;
    }

    public static string? StatusForError(string? error) => error switch
    {
        "用户拒绝" or "已拒绝" => "已拒绝",
        "已投递，效果未确认" or Unverified => Unverified,
        "部分完成" or "疑似未生效" or "窗口不可用" or "后台操作不可用" or "需重新查看" => error,
        _ when error?.StartsWith("Background delivery is not available") == true => "后台操作不可用",
        null => null,
        _ when error.StartsWith("工具调用已被权限策略拒绝") || error.StartsWith("已拒绝") => "已拒绝",
        _ when error.StartsWith("上次操作结果未确认") || error.StartsWith("该 element_token")
            || error.StartsWith("窗口观察已更新") || error.StartsWith("启动结果未确认") || error.StartsWith("驱动已重置") => "需重新查看",
        _ when error.StartsWith("未执行") || error.StartsWith("用户正在操作")
            || error.StartsWith("计算机使用已") => "未执行",
        _ when error.StartsWith("操作效果未确认") => Unverified,
        _ => null
    };
}
