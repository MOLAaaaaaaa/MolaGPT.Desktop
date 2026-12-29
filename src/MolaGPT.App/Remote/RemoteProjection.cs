using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using MolaGPT.Core.Chat;
using MolaGPT.Core.Chat.Agents.External;
using MolaGPT.Core.Chat.Tasks;
using MolaGPT.Storage;

namespace MolaGPT.App.Remote;

/// <summary>
/// Stored messages as a phone receives them: the desktop's own row and meta, with
/// what a phone cannot use dropped and what could be very large cut to a preview.
/// The phone asks for the rest of a cut message when the user wants it.
/// </summary>
internal static class RemoteProjection
{
    private const int PreviewThreshold = 64 * 1024;
    private const int PreviewHead = 48 * 1024;
    private const int PreviewTail = 8 * 1024;
    private const int CompactPreview = 2 * 1024;
    private const int FullLimit = 800 * 1024;
    private const int ThinkingLimit = 16 * 1024;
    private const int ArgumentsLimit = 2 * 1024;
    private const int ResultLimit = 4 * 1024;
    private const int DiffLimit = 16 * 1024;
    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Total size a snapshot aims for; older messages beyond it go as previews.</summary>
    public const int SnapshotBudget = 400 * 1024;

    public enum Detail
    {
        /// <summary>Long text cut to a preview, as in a snapshot or a live update.</summary>
        Normal,
        /// <summary>Everything cut short, for old messages past the snapshot's budget.</summary>
        Compact,
        /// <summary>The whole message, for the phone's 「查看完整内容」.</summary>
        Full
    }

    public static JsonObject Message(MessageRow row, Detail detail = Detail.Normal, Func<string, string?>? taskState = null)
    {
        var content = ChatMessageText.StripSystemHints(row.Content, preserveLeadingWhitespace: true);
        var result = new JsonObject
        {
            ["id"] = row.Id,
            ["parentId"] = row.ParentId,
            ["role"] = row.Role,
            ["createdAtMs"] = row.CreatedAt
        };
        if (row.Role == "user" && content.TrimStart().StartsWith(TaskTools.NotificationOpenTag, StringComparison.Ordinal))
            result["kind"] = "task_notification";
        else if (row.Role == "user" && content.StartsWith("<agent-message>", StringComparison.Ordinal)
                 && ViewModels.TaskNotice.TryParse(content) is { AgentMessage: { } text } notice)
        {
            result["kind"] = "agent_message";
            content = $"{notice.Label} · {text}";
        }

        var limit = detail switch { Detail.Full => FullLimit, Detail.Compact => CompactPreview, _ => PreviewThreshold };
        if (content.Length > limit)
        {
            result["truncated"] = content.Length;
            content = detail switch
            {
                Detail.Full => content[..FullLimit],
                Detail.Compact => content[..CompactPreview] + "\n\n…",
                _ => content[..PreviewHead] + "\n\n…\n\n" + content[^PreviewTail..]
            };
        }
        var meta = Meta(row.Meta, detail, taskState);
        // The phone renders message text but has no desktop request-error card.
        if (meta?["error"] is JsonObject error && Str(error, "type") == "external_agent"
            && Str(error, "message") is { Length: > 0 } reason && !content.EndsWith(reason, StringComparison.Ordinal))
            content = string.IsNullOrEmpty(content) ? reason : $"{content}\n\n> {reason}";
        result["content"] = content;
        result["meta"] = meta;
        return result;
    }

    /// <summary>File changes with their line counts. Diffs go whole until
    /// <paramref name="budget"/> characters are spent; the ones after it are marked cut.</summary>
    public static JsonArray FileChanges(IEnumerable<AgentFileChange> changes, int budget, string? folder)
    {
        var files = new JsonArray();
        foreach (var change in changes)
        {
            var fits = change.Diff.Length <= budget;
            if (fits) budget -= change.Diff.Length;
            files.Add(new JsonObject
            {
                ["path"] = AgentFileChange.Relative(change.Path, folder),
                ["movedTo"] = AgentFileChange.Relative(change.MovedTo, folder),
                ["kind"] = change.Kind.ToString().ToLowerInvariant(),
                ["added"] = change.Added,
                ["removed"] = change.Removed,
                ["diff"] = fits ? change.Diff : null,
                ["cut"] = !fits
            });
        }
        return files;
    }

    public static int Size(JsonNode node) => System.Text.Encoding.UTF8.GetByteCount(node.ToJsonString());

    private static JsonObject? Meta(string? json, Detail detail, Func<string, string?>? taskState)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        JsonObject meta;
        try
        {
            if (JsonNode.Parse(json) is not JsonObject parsed) return null;
            meta = parsed;
        }
        catch (JsonException) { return null; }

        // Images inline as base64, and request plumbing: nothing a phone renders.
        meta.Remove("content_parts");
        if (meta.Remove("subagents", out var raw) && raw is JsonObject batches)
        {
            var calls = (meta["tool_calls"] as JsonArray)?.OfType<JsonObject>()
                .Where(t => Str(t, "name") == AgentTools.Task).ToArray() ?? [];
            var ids = new JsonArray();
            foreach (var (id, toolId) in ServerSubagents.ExternalChildren(batches, calls.Select(t => Str(t, "id")!)))
            {
                ids.Add(id);
                if (toolId is not null && calls.FirstOrDefault(t => Str(t, "id") == toolId) is { } call)
                    call["agent_id"] = id;
            }
            if (ids.Count > 0) meta["childIds"] = ids;
        }
        if (meta["retry"] is JsonObject retry)
        {
            meta.Remove("retry");
            if (retry["attempts"] is JsonArray attempts) meta["retry_count"] = attempts.Count;
        }
        if (detail != Detail.Full && meta["thinking"]?.GetValueKind() == JsonValueKind.String)
            meta["thinking"] = Cut(meta["thinking"]!.GetValue<string>(), detail == Detail.Compact ? CompactPreview : ThinkingLimit);

        if (meta["tool_calls"] is JsonArray tools)
        {
            foreach (var tool in tools.OfType<JsonObject>())
            {
                ResolveBackgroundTask(tool, taskState);
                TrimTool(tool, detail);
            }
        }
        if (meta["thinking_segments"] is JsonArray segments && detail != Detail.Full)
            foreach (var segment in segments.OfType<JsonObject>())
                CutField(segment, "source", detail == Detail.Compact ? CompactPreview : ThinkingLimit);

        // Names are enough to draw a chip; local paths and inline thumbnails are not sent.
        if (meta["attachments"] is JsonArray attachments)
        {
            var kept = new JsonArray();
            foreach (var item in attachments.OfType<JsonObject>())
                kept.Add(new JsonObject
                {
                    ["filename"] = item["filename"]?.DeepClone(),
                    ["label"] = item["label"]?.DeepClone(),
                    ["kind"] = item["kind"]?.DeepClone(),
                    ["mime"] = item["mime"]?.DeepClone()
                });
            meta["attachments"] = kept;
        }
        return meta;
    }

    public static void TrimTool(JsonObject tool, Detail detail)
    {
        if (Str(tool, "name") == AgentTools.Edit)
        {
            // Cutting the arguments as text would leave nothing a phone could read.
            var budget = detail switch { Detail.Full => int.MaxValue, Detail.Compact => 0, _ => DiffLimit };
            tool["changes"] = FileChanges(AgentFileChange.FromArguments(Str(tool, "arguments_json")), budget, null);
            tool.Remove("arguments_json");
        }
        if (detail == Detail.Full) return;
        var compact = detail == Detail.Compact;
        if (compact || Str(tool, "name") != AgentTools.Command || !CutInside(tool, "arguments_json", "command", ArgumentsLimit))
            CutField(tool, "arguments_json", compact ? 0 : ArgumentsLimit);
        if (compact || !CutInside(tool, "result_preview_json", "content", ResultLimit, onlyPlain: true))
            CutField(tool, "result_preview_json", compact ? 0 : ResultLimit);
        CutField(tool, "detail", compact ? 0 : ResultLimit);
    }

    private static void ResolveBackgroundTask(JsonObject tool, Func<string, string?>? taskState)
    {
        var name = Str(tool, "name");
        var taskId = Str(tool, "background_task_id");
        if (Str(tool, "result_preview_json") is { } preview)
        {
            try
            {
                using var doc = JsonDocument.Parse(preview);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    if (taskId is null
                        && root.TryGetProperty("background", out var background) && background.ValueKind == JsonValueKind.True
                        && root.TryGetProperty("task_id", out var id) && id.ValueKind == JsonValueKind.String)
                        taskId = id.GetString();
                    if (name is "delegate_task" or "send_message"
                        && root.TryGetProperty("task_id", out var dispatch) && dispatch.ValueKind == JsonValueKind.String)
                        tool["agent_id"] = dispatch.GetString();
                    if ((name is SubagentTool.ToolName or SubagentTool.FollowupToolName)
                        && root.TryGetProperty("agent_id", out var agent) && agent.ValueKind == JsonValueKind.String)
                        tool["agent_id"] = agent.GetString();
                }
            }
            catch (JsonException) { }
        }
        if (taskId is null) return;
        tool["background_task_id"] = taskId;
        if (taskState is null) return;
        var stored = Str(tool, "task_state");
        tool["task_state"] = taskState(taskId) ?? (stored is null or "running" ? "interrupted" : stored);
    }

    private static string? Str(JsonObject obj, string name) =>
        obj[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static void CutField(JsonObject owner, string name, int limit)
    {
        if (owner[name]?.GetValueKind() != JsonValueKind.String) return;
        var value = owner[name]!.GetValue<string>();
        if (value.Length <= limit) return;
        if (limit == 0) owner.Remove(name);
        else owner[name] = Cut(value, limit);
    }

    /// <summary>Cut one long value inside a field holding JSON, which cut as text could
    /// not be read any more. False when the field is not of that shape.</summary>
    /// <param name="onlyPlain">The field is the result of an external agent's tool, whose
    /// end matters most.</param>
    private static bool CutInside(JsonObject owner, string name, string key, int limit, bool onlyPlain = false)
    {
        if (Str(owner, name) is not { } text) return false;
        JsonObject? json;
        try { json = JsonNode.Parse(text) as JsonObject; }
        catch (JsonException) { return false; }
        if (json is null || Str(json, key) is not { } value) return false;
        if (onlyPlain && json["plain"]?.GetValueKind() != JsonValueKind.True) return false;
        if (value.Length <= limit) return true;
        json[key] = onlyPlain ? "…\n" + value[^limit..] : Cut(value, limit);
        owner[name] = json.ToJsonString(Relaxed);
        return true;
    }

    private static string Cut(string text, int limit) => text.Length <= limit ? text : text[..limit] + "…";
}
