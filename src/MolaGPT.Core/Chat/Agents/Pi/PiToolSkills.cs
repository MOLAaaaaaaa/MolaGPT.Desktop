using System.Text.Json;
using System.Text.Json.Nodes;
using MolaGPT.Core.Chat.LocalTools;
using MolaGPT.Core.Chat.Tools;
using MolaGPT.Core.Chat.Tools.Browser;
using MolaGPT.Core.Chat.Tools.ComputerUse;

namespace MolaGPT.Core.Chat.Agents.Pi;

/// <summary>Per-turn prerequisites for browser, desktop and delegation tools. Only results in the
/// request that produced an action count, never a sibling call from the same batch.</summary>
internal sealed class PiToolSkills(LocalToolOptions options, string? collaboration = null)
{
    private readonly Dictionary<string, string> _delivered = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _issued = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, JsonElement?> _required = new(StringComparer.OrdinalIgnoreCase);
    private static readonly JsonSerializerOptions OutputJson = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private string? PathFor(string name) => name switch
    {
        "list_agents" or "delegate_task" => collaboration,
        "browser" when options.Browser?.Enabled == true => options.BrowserSkillPath,
        _ when options.ComputerUse?.Enabled == true && ComputerUseOptions.TryStripPrefix(name, out _) =>
            options.ComputerUseSkillPath,
        _ => null
    };

    public void BeginBatch(string body)
    {
        lock (_issued)
        {
            _issued.Clear();
            _required.Clear();
            _delivered.Clear();
            if (!body.Contains("local_read_file", StringComparison.Ordinal)
                || !body.Contains("SKILL.md", StringComparison.OrdinalIgnoreCase)) return;
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            foreach (var msg in Items(root, "messages"))
            {
                if (Text(msg, "role") == "tool") ReadOutput(Field(msg, "content"));
                else
                {
                    foreach (var part in Items(msg, "content"))
                        if (Text(part, "type") == "tool_result") ReadOutput(Field(part, "content"));
                }
            }
            foreach (var item in Items(root, "input"))
                if (Text(item, "type") == "function_call_output") ReadOutput(Field(item, "output"));
            foreach (var msg in Items(root, "contents"))
                foreach (var part in Items(msg, "parts"))
                {
                    var response = Field(Field(part, "functionResponse"), "response");
                    ReadOutput(response);
                    ReadOutput(Field(response, "output"));
                    ReadOutput(Field(response, "result"));
                }
        }
    }

    private static JsonElement Field(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) ? value : default;

    private static string? Text(JsonElement obj, string key) =>
        Field(obj, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static IEnumerable<JsonElement> Items(JsonElement obj, string key) =>
        Field(obj, key) is { ValueKind: JsonValueKind.Array } a ? a.EnumerateArray() : [];

    private void ReadOutput(JsonElement output)
    {
        if (output.ValueKind == JsonValueKind.Array)
        {
            foreach (var part in output.EnumerateArray()) ReadOutput(Field(part, "text"));
            return;
        }
        if (output.ValueKind == JsonValueKind.String)
        {
            var json = output.GetString()!;
            if (!json.Contains("local_read_file", StringComparison.Ordinal)) return;
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind == JsonValueKind.Object) ReadOutput(doc.RootElement);
            }
            catch (JsonException) { } // A truncated tool response cannot establish a read.
            return;
        }
        var read = Field(output, "mola_skill") is { ValueKind: JsonValueKind.Object } skill ? skill : output;
        if (IsComplete(read) && Text(read, "path") is { } path && Path.GetFileName(path).Equals("SKILL.md", StringComparison.OrdinalIgnoreCase)
            && Text(read, "content") is { } content)
            _delivered[path] = content;
    }

    private static bool IsComplete(JsonElement read) =>
        Text(read, "source") == "local_read_file" && Field(read, "success").ValueKind == JsonValueKind.True
        && Field(read, "offset") is { ValueKind: JsonValueKind.Number } offset && offset.TryGetInt32(out var n) && n == 1
        && Field(read, "truncated").ValueKind == JsonValueKind.False && !string.IsNullOrWhiteSpace(Text(read, "content"));

    // Only open the enabled skill on first use. Compare actual contents, so a changed
    // file or a compacted result cannot leave a stale "already loaded" flag.
    private JsonElement? Required(string path)
    {
        lock (_issued)
        {
            if (_required.TryGetValue(path, out var cached)) return cached;
            var read = JsonSerializer.SerializeToElement(FileToolset.ReadFile(
                path, null, null, options.DeniedPathPrefixList, approvedPath: path));
            var present = IsComplete(read) && _delivered.TryGetValue(path, out var previous)
                && previous == Text(read, "content");
            return _required[path] = present ? null : read;
        }
    }

    private string? ExplicitSkill(string? args)
    {
        if (string.IsNullOrEmpty(args) || !args.Contains("SKILL.md", StringComparison.OrdinalIgnoreCase)) return null;
        using var doc = JsonDocument.Parse(args);
        var requested = Text(doc.RootElement, "path");
        if (string.IsNullOrEmpty(requested)) return null;
        if (string.Equals(requested, collaboration, StringComparison.OrdinalIgnoreCase)) return collaboration;
        if (string.Equals(requested, options.BrowserSkillPath, StringComparison.OrdinalIgnoreCase))
            return options.BrowserSkillPath;
        return string.Equals(requested, options.ComputerUseSkillPath, StringComparison.OrdinalIgnoreCase)
            ? options.ComputerUseSkillPath : null;
    }

    public bool HoldPreview(ToolCallDelta tool)
    {
        // Do not leave an orphaned running card if a sibling supplied the same file.
        if (tool.Status == "preparing" && string.IsNullOrEmpty(tool.Name)) return true;
        if (tool.Name == "read_file")
            return tool.Status == "preparing" || ExplicitSkill(tool.ArgumentsJson) is not null;
        return PathFor(tool.Name) is { } path && Required(path) is not null;
    }

    private static readonly ToolExecutionResult Pending = new(
        """{"action_executed":false,"skill_pending":true,"message":"本批已返回技能，请阅读后重新决定操作。"}""");

    public async Task<ToolExecutionResult> InvokeAsync(string name, string args, Func<Task<ToolExecutionResult>> execute, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (name == "read_file" && ExplicitSkill(args) is { } manual)
        {
            // The normal file tool still performs its own access checks. Its result
            // can supply this batch's instructions but cannot authorize sibling actions.
            var result = await execute().ConfigureAwait(false);
            using var doc = JsonDocument.Parse(result.Output);
            if (IsComplete(doc.RootElement))
            {
                lock (_issued)
                    if (!_issued.Add(manual)) return Pending;
            }
            return result;
        }
        if (PathFor(name) is not { } path || Required(path) is not { } read)
            return await execute().ConfigureAwait(false);

        lock (_issued)
            if (!_issued.Add(path)) return Pending;
        if (!IsComplete(read))
            return new(JsonSerializer.Serialize(new { success = false, action_executed = false, skill_error = path,
                error = Text(read, "error") ?? "未能完整加载技能。" }));

        // Discovery has no side effects. All other calls must be planned again with the skill in context.
        var discover = name is "list_agents" or "computer_list_apps" or "computer_list_windows"
            || name == "browser" && BrowserControlTool.IsDiscovery(args);
        var discovery = discover ? await execute().ConfigureAwait(false) : null;
        var payload = discovery is null ? new JsonObject() : JsonNode.Parse(discovery.Output)!.AsObject();
        payload["mola_skill"] = JsonSerializer.SerializeToNode(read);
        payload["action_executed"] = discover;
        if (!discover) payload["message"] = "已加载技能，本次操作未执行。请阅读技能后重新决定下一步。";
        return new(payload.ToJsonString(OutputJson));
    }

    // Keep Pi's original tool_call_id pair intact. Only the transcript projects the
    // attached file as a separate read_file card, both live and during recovery.
    public static IEnumerable<ToolCallDelta> Project(ToolCallDelta tool, LocalToolOptions? options)
    {
        if ((tool.Name is "list_agents" or "delegate_task" or "browser" or "read_file" || tool.Name.StartsWith("computer_", StringComparison.Ordinal))
            && tool.ResultPreviewJson is { } json && json.Contains("\"action_executed\"", StringComparison.Ordinal)
            && JsonNode.Parse(json) is JsonObject payload)
        {
            if (payload["skill_pending"] is not null) yield break;
            var read = payload["mola_skill"];
            var path = read?["path"]?.GetValue<string>() ?? payload["skill_error"]?.GetValue<string>();
            if (path is not null)
            {
                yield return ToolDeltaBuilder.BuildToolDelta(tool.Id + ":skill", "read_file",
                    JsonSerializer.Serialize(new { path }), options, read is null ? "failed" : "completed",
                    read?.ToJsonString(OutputJson) ?? json);
                if (payload["action_executed"]?.GetValue<bool>() != true) yield break;
                payload.Remove("mola_skill");
                payload.Remove("action_executed");
                tool = tool with { ResultPreviewJson = payload.ToJsonString(OutputJson) };
            }
        }
        yield return tool;
    }
}
