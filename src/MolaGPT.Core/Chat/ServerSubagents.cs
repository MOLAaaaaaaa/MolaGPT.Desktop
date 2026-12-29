using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MolaGPT.Core.Chat;

public static partial class ServerSubagents
{
    [GeneratedRegex("""<blockquote\b(?=[^>]*\btool-subagent-blockquote\b)[^>]*data-subagent-batch="(?<batch>[^"]+)"[^>]*>[\s\S]*?</blockquote>""", RegexOptions.IgnoreCase)]
    private static partial Regex Placeholder();

    public static string? Batch(string source) => Placeholder().Match(source) is { Success: true } match
        ? match.Groups["batch"].Value : null;

    // Older messages saved child threads without a tool id. Pair their native tool
    // rows only when the two lists match, otherwise keep the unplaced history.
    public static IEnumerable<(string Id, string? ToolId)> ExternalChildren(JsonObject batches, IEnumerable<string> toolIds)
    {
        var children = new List<(string Id, string? ToolId)>();
        foreach (var (key, value) in batches)
        {
            if (!key.StartsWith("codex:", StringComparison.Ordinal) && !key.StartsWith("claude:", StringComparison.Ordinal)) continue;
            if (value is not JsonArray list) continue;
            foreach (var agent in list.OfType<JsonObject>())
                if (Text(agent, "id") is { Length: > 0 } id)
                    children.Add(($"{key}:{id}", Text(agent, "tool_id") is { Length: > 0 } tool ? tool : null));
        }
        var available = toolIds.Except(children.Select(c => c.ToolId)).ToArray();
        var match = available.Length == children.Count(c => c.ToolId is null);
        var index = 0;
        foreach (var child in children)
            yield return (child.Id, child.ToolId ?? (match ? available[index++] : null));
    }

    public static JsonObject Merge(JsonObject? batches, JsonObject frame)
    {
        var merged = (JsonObject?)batches?.DeepClone() ?? new JsonObject();
        var batch = frame["batch"]!.GetValue<string>();
        var agents = merged[batch] as JsonArray ?? new JsonArray();
        if (merged[batch] is null) merged[batch] = agents;
        foreach (var item in frame["agents"]!.AsArray().OfType<JsonObject>())
        {
            var id = Text(item, "id");
            if (id.Length == 0) continue;
            var existing = agents.OfType<JsonObject>().FirstOrDefault(a => Text(a, "id") == id);
            if (existing is null) agents.Add(item.DeepClone());
            else foreach (var field in item) existing[field.Key] = field.Value?.DeepClone();
        }
        if (frame["waiting"] is JsonValue waiting && waiting.TryGetValue<bool>(out _))
            foreach (var agent in agents.OfType<JsonObject>()) agent["batch_waiting"] = waiting.DeepClone();
        return merged;
    }

    public static JsonObject? Finish(JsonObject? batches)
    {
        if (batches is null) return null;
        var result = (JsonObject)batches.DeepClone();
        foreach (var agent in result.SelectMany(b => b.Value!.AsArray()).OfType<JsonObject>())
        {
            agent.Remove("batch_waiting");
            if (Text(agent, "status") == "running")
            {
                agent["status"] = "stopped";
                agent["ended_at"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            }
        }
        return result;
    }

    public static string Text(JsonObject agent, string key) =>
        agent[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : string.Empty;

    public static string Status(JsonObject agent) => Text(agent, "state_text") is { Length: > 0 } label ? label : Text(agent, "status") switch
    {
        "running" => "运行中", "completed" => "已完成", "failed" => "失败",
        "queued" => "排队中", "unknown" => "状态未知", "waiting" => "等待用户", "interrupted" => "已中断",
        "timeout" => "已超时", "rejected" => "未派出", "history" => "历史记录", _ => "已停止"
    };

    public static string Report(JsonObject agent, int limit = int.MaxValue)
    {
        var report = Text(agent, "report");
        var text = new StringBuilder(report[..Math.Min(report.Length, limit)]);
        if (agent["sources"] is JsonArray sources)
            foreach (var source in sources.OfType<JsonObject>())
                text.Append("\n\n[").Append(Text(source, "title")).Append("](").Append(Text(source, "url")).Append(')');
        if (agent["files"] is JsonArray files)
            foreach (var file in files.OfType<JsonObject>())
                text.Append("\n\n[").Append(Text(file, "name")).Append("](").Append(Text(file, "url")).Append(')');
        return text.ToString();
    }

    public static string Expand(string content, JsonObject? batches) => Placeholder().Replace(content, match =>
    {
        if (batches?[match.Groups["batch"].Value] is not JsonArray agents) return string.Empty;
        return "[子代理任务记录]\n" + string.Join("\n\n", agents.OfType<JsonObject>().Select(agent =>
            $"{Text(agent, "label")}：{Status(agent)}\n{Report(agent, 4000)}\n{Text(agent, "error")}"));
    });
}
