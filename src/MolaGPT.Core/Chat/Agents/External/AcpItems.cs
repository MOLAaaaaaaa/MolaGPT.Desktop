using System.Text.Json;
using System.Text.RegularExpressions;
using MolaGPT.Core.Chat.Tools;

namespace MolaGPT.Core.Chat.Agents.External;

/// <summary>ACP tool updates are partial. DeepSeek permissions only identify
/// the call, while Antigravity may first supply the diff in the request.</summary>
internal sealed class AcpItems(string folder)
{
    private readonly Dictionary<string, ToolCallDelta> _tools = [];
    private readonly HashSet<string> _declined = [];

    // DSH's shell result can be a launch receipt, including a foreground
    // command promoted on timeout. It is a reason to keep the session open,
    // never a reason to hold a prompt or expect a particular number of replies.
    public bool StartedBackgroundCommand { get; private set; }

    public void Decline(string key) => _declined.Add(key);

    // agy writes the plan as a user-facing artifact. The final message may
    // contain only a link. Keep the artifact out of project file changes.
    public static bool IsPlan(JsonElement update, out string? plan)
    {
        plan = null;
        var input = update.Obj("rawInput") ?? update.Obj("args") ?? default;
        if (input.Obj("ArtifactMetadata") is not { } metadata
            || !(metadata.True("RequestFeedback") || metadata.True("UserFacing"))
            || Path.GetFileName(input.Str("Path")?.Replace('\\', '/')) != "implementation_plan.md")
            return false;
        return TryReadPlan(update, out plan);
    }

    public static bool TryReadPlan(JsonElement update, out string? plan)
    {
        plan = null;
        if (update.Str("status") == "completed")
        {
            var input = update.Obj("rawInput") ?? update.Obj("args") ?? default;
            plan = update.Array("content")?.EnumerateArray().FirstOrDefault(b => b.Str("type") == "diff").Str("newText")
                ?? input.Str("Content");
        }
        return true;
    }

    public static UserQuestion[] Questions(JsonElement u) =>
        u.Obj("rawInput")?.Array("questions")?.EnumerateArray().Select((q, i) =>
            new UserQuestion($"q{i}", q.Str("question") ?? "", null,
                q.Array("options")?.EnumerateArray().Select((o, j) =>
                    new UserQuestionOption($"o{j}", o.ValueKind == JsonValueKind.String ? o.GetString()! : o.Str("label") ?? ""))
                    .ToArray() ?? [], q.True("is_multi_select"))).ToArray() ?? [];

    public AgentApprovalRequest Approval(JsonElement call, ExternalAgentRun run, bool grant)
    {
        var key = call.Str("toolCallId")!;
        var tool = Update(call) ?? _tools.GetValueOrDefault(key);
        var changes = tool?.Name == AgentTools.Edit ? AgentFileChange.FromArguments(tool.ArgumentsJson) : null;
        var command = tool?.Name == AgentTools.Command ? tool.Summary : null;
        return new(Guid.NewGuid().ToString("N"), run.ConversationId,
            command != null ? AgentApprovalKind.Command : changes?.Count > 0 ? AgentApprovalKind.FileChange : AgentApprovalKind.Tool,
            run.AgentName, Command: command, WorkingDirectory: folder, Changes: changes,
            ToolName: tool?.Label ?? call.Str("title") ?? tool?.Name ?? "工具", ArgumentsJson: tool?.ArgumentsJson,
            Reason: tool?.Detail, SessionGrant: grant ? call.Str("title") ?? "此操作" : null);
    }

    public ToolCallDelta? Update(JsonElement u)
    {
        if (u.Str("toolCallId") is not { } key) return null;
        var row = _tools.GetValueOrDefault(key);
        var input = u.Obj("rawInput") ?? u.Obj("args") ?? default;
        var changes = Diffs(u).ToArray();
        if (changes.Length > 0)
            row = new(key, AgentTools.Edit, "running", ArgumentsJson: AgentFileChange.ToArguments(changes, folder));
        else if (row is null || row.Name == AgentTools.Other && input.ValueKind == JsonValueKind.Object)
            row = Describe(key, u, input);
        if (u.Str("status") is "completed" or "failed")
        {
            var output = u.Str("rawOutput") ?? string.Join('\n', u.Array("content")?.EnumerateArray()
                .Select(b => b.Obj("content")?.Str("text")).OfType<string>() ?? []);
            if (row.Name == AgentTools.Command && u.Str("status") == "completed" &&
                Regex.IsMatch(output, @"(?:\Astarted background job |(?:\A|\n)\[still running after \d+ms; moved to background job )(?:pwsh|bash)-[0-9a-f]+\]?\s*\z"))
                StartedBackgroundCommand = true;
            int? exit = null;
            if (row.Name == AgentTools.Command && Regex.Match(output, @"\[exit code: (-?\d+)\]\s*\z") is { Success: true } match
                && int.TryParse(match.Groups[1].Value, out var code)) exit = code;
            var status = _declined.Contains(key) ? "declined"
                : u.Str("status") == "failed" || exit is not (null or 0) ? "failed" : "completed";
            row = row with { Status = status, ResultPreviewJson = AgentTools.Result(status == "completed", output, exit) };
        }
        _tools[key] = row;
        return row;
    }

    private ToolCallDelta Describe(string key, JsonElement u, JsonElement input)
    {
        var name = u.Str("name") ?? u.Str("title") ?? "工具";
        var kind = u.Str("kind");
        var path = input.Str("Path") ?? input.Str("file_path") ?? input.Str("AbsolutePath")
            ?? u.Array("locations")?.EnumerateArray().FirstOrDefault().Str("path");
        // agy also uses kind=execute for MCP, including delegated work.
        if (input.Str("ServerName") is { } server && input.Str("ToolName") is { } mcp)
        {
            name = $"mcp__{server}__{mcp}";
            input = input.Obj("Arguments") ?? default;
        }
        if (name is "bash" or "pwsh" or "run_command" || kind == "execute" && !name.StartsWith("mcp__", StringComparison.Ordinal))
        {
            var command = input.Str("command") ?? input.Str("CommandLine") ?? u.Str("title");
            return new(key, AgentTools.Command, "running", Summary: command, Detail: input.Str("justification"),
                ArgumentsJson: AgentTools.Args(("command", command), ("description", input.Str("description") ?? input.Str("toolSummary"))));
        }
        if (name == "apply_patch" && input.Str("input") is { } patch)
        {
            var changes = Patch(patch).ToArray();
            if (changes.Length > 0) return new(key, AgentTools.Edit, "running", ArgumentsJson: AgentFileChange.ToArguments(changes, folder));
        }
        if (path != null && name is "write" or "edit" or "edit_file" or "write_file")
        {
            var change = name is "write" or "write_file"
                ? AgentFileChange.Whole(path, AgentFileChangeKind.Add, input.Str("content") ?? input.Str("Content") ?? input.Str("CodeContent") ?? "")
                : AgentFileChange.Replace(path, [(input.Str("old_string") ?? input.Str("Target") ?? "",
                    input.Str("new_string") ?? input.Str("Replacement") ?? "")]);
            return new(key, AgentTools.Edit, "running", ArgumentsJson: AgentFileChange.ToArguments([change], folder));
        }
        if (name is "read" or "read_image" || kind == "read")
            return new(key, AgentTools.Read, "running", ArgumentsJson: AgentTools.Args(("path", AgentFileChange.Relative(path, folder))));
        if (name == "web_search" && input.Array("queries") != null)
            return new(key, AgentTools.WebSearch, "running", ArgumentsJson: input.GetRawText());
        var mapped = name switch
        {
            "glob" => "Glob", "grep" => "Grep", "web_search" => "WebSearch", "web_fetch" => "WebFetch",
            "subagent" or "subagent_fork" => "Task", "todo_write" => "TodoWrite", _ => name
        };
        var (tool, label, args, detail) = ClaudeItems.Describe(mapped, input, folder);
        return new(key, tool ?? AgentTools.Other, "running", Label: label, Detail: detail, ArgumentsJson: args);
    }

    private static IEnumerable<AgentFileChange> Diffs(JsonElement u)
    {
        if (u.Array("content") is not { } blocks) yield break;
        foreach (var b in blocks.EnumerateArray())
        {
            if (b.Str("type") != "diff" || b.Str("path") is not { } path) continue;
            var after = b.Str("newText") ?? "";
            yield return b.Str("oldText") is { } before ? AgentFileChange.Replace(path, [(before, after)])
                : AgentFileChange.Whole(path, AgentFileChangeKind.Add, after);
        }
    }

    private static IEnumerable<AgentFileChange> Patch(string patch)
    {
        string? path = null, moved = null;
        var kind = AgentFileChangeKind.Update;
        var diff = new System.Text.StringBuilder();
        foreach (var line in patch.ReplaceLineEndings("\n").Split('\n'))
        {
            if (line.StartsWith("*** Move to: ")) { moved = line[13..]; continue; }
            if (!line.StartsWith("*** "))
            {
                if (path != null) diff.Append(line).Append('\n');
                continue;
            }
            if (path != null) yield return AgentFileChange.Create(path, kind, diff.ToString(), moved);
            path = moved = null;
            diff.Clear();
            var pos = line.IndexOf(" File: ", StringComparison.Ordinal);
            if (pos <= 4) continue;
            path = line[(pos + 7)..];
            kind = line[4..pos] switch { "Add" => AgentFileChangeKind.Add, "Delete" => AgentFileChangeKind.Delete, _ => AgentFileChangeKind.Update };
        }
        if (path != null) yield return AgentFileChange.Create(path, kind, diff.ToString(), moved);
    }
}
