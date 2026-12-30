using System.Text;
using System.Text.Json;
using MolaGPT.Core.Chat.Tools;

namespace MolaGPT.Core.Chat.Agents.External;

/// <summary>Turns Claude Code tool calls into tool rows.</summary>
internal static class ClaudeItems
{
    /// <summary>The row of a tool_use block, or null for tools shown another way: the
    /// question card and the plan.</summary>
    public static ToolCallDelta? ToTool(JsonElement block, string? folder)
    {
        if (block.Str("id") is not { } id || block.Str("name") is not { } name) return null;
        var input = block.Obj("input") ?? default;
        var (tool, label, arguments, detail) = Describe(name, input, folder);
        return tool is null ? null : new(id, tool, "running", Label: label, ArgumentsJson: arguments, Detail: detail);
    }

    internal static (string? Tool, string? Label, string? Arguments, string? Detail) Describe(string name, JsonElement input, string? folder)
    {
        switch (name)
        {
            case "AskUserQuestion" or "ExitPlanMode" or "EnterPlanMode":
                return default;
            case "Bash" or "PowerShell":
                return (AgentTools.Command, null, AgentTools.Args(("command", input.Str("command")), ("description", input.Str("description"))), null);
            case "Read":
                return (AgentTools.Read, null, AgentTools.Args(("path", AgentFileChange.Relative(input.Str("file_path"), folder))), null);
            // Its own draft of a plan, which is shown as the plan.
            case "Write" or "Edit" when IsPlanFile(input.Str("file_path")):
                return default;
            case "Write" or "Edit" or "MultiEdit" or "NotebookEdit":
                return (AgentTools.Edit, null, AgentFileChange.ToArguments(Changes(name, input), folder), null);
            case "Glob":
                return (AgentTools.Glob, null, AgentTools.Args(("pattern", input.Str("pattern")), ("root", AgentFileChange.Relative(input.Str("path"), folder))), null);
            case "Grep":
                return (AgentTools.Grep, null, AgentTools.Args(("pattern", input.Str("pattern")), ("root", AgentFileChange.Relative(input.Str("path"), folder))), null);
            case "WebSearch":
                return (AgentTools.WebSearch, null, AgentTools.SearchArgs(input.Str("query")), null);
            case "WebFetch":
                return (AgentTools.WebFetch, null, AgentTools.Args(("url", input.Str("url"))), null);
            case "mcp__molagpt__delegate_task" or "mcp__molagpt__send_message":
                return (name["mcp__molagpt__".Length..], null, input.ValueKind == JsonValueKind.Object ? input.GetRawText() : null, null);
            case "Task" or "Agent":
                return (AgentTools.Task, null, AgentTools.Args(("prompt", input.Str("description") ?? input.Str("prompt"))), null);
            case "TodoWrite":
                return (AgentTools.Todo, null, null, input.Array("todos") is { } todos
                    ? string.Join('\n', todos.EnumerateArray().Select(t => CodexItems.TodoLine(t.Str("status"), t.Str("content"))))
                    : null);
            default:
                var label = name.StartsWith("mcp__", StringComparison.Ordinal) ? string.Join(" · ", name[5..].Split("__", 2)) : name;
                return (AgentTools.Other, label, input.ValueKind == JsonValueKind.Object ? input.GetRawText() : null, null);
        }
    }

    private static bool IsPlanFile(string? path) =>
        path?.StartsWith(Path.Combine(ClaudeSessionFiles.ConfigFolder, "plans") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>What an editing tool would change, worked out from its input.</summary>
    public static IReadOnlyList<AgentFileChange> Changes(string tool, JsonElement input)
    {
        var path = input.Str("file_path") ?? input.Str("notebook_path") ?? string.Empty;
        return tool switch
        {
            "Write" => [AgentFileChange.Whole(path, AgentFileChangeKind.Add, input.Str("content") ?? string.Empty)],
            "Edit" => [AgentFileChange.Replace(path, [(input.Str("old_string") ?? string.Empty, input.Str("new_string") ?? string.Empty)])],
            "MultiEdit" => [AgentFileChange.Replace(path, input.Array("edits")?.EnumerateArray()
                .Select(e => (e.Str("old_string") ?? string.Empty, e.Str("new_string") ?? string.Empty)).ToArray() ?? [])],
            "NotebookEdit" => [AgentFileChange.Replace(path, [(string.Empty, input.Str("new_source") ?? string.Empty)])],
            _ => []
        };
    }

    /// <summary>The finished row for a tool_result block.</summary>
    /// <param name="detail">The message's structured result, which has the edit as it was
    /// really applied, with line numbers.</param>
    public static ToolCallDelta Finish(ToolCallDelta started, JsonElement result, JsonElement detail, bool declined, string? folder)
    {
        var failed = result.True("is_error");
        var arguments = started.ArgumentsJson;
        if (started.Name == AgentTools.Edit && !failed && Applied(detail) is { } change) arguments = AgentFileChange.ToArguments([change], folder);
        var output = ResultText(result);
        if (failed) output = output?.Replace("<tool_use_error>", null).Replace("</tool_use_error>", null);
        // A finished edit is told by its diff.
        if (IsStockPhrase(output) || started.Name == AgentTools.Edit && !failed) output = null;
        return started with
        {
            Status = declined ? "declined" : failed ? "failed" : "completed",
            ArgumentsJson = arguments,
            ResultPreviewJson = !failed && started.Name is "delegate_task" or "send_message"
                ? output : AgentTools.Result(!failed, output)
        };
    }

    /// <summary>Wording meant for the model that says no more than the row's status.</summary>
    private static bool IsStockPhrase(string? text) =>
        text == "(Bash completed with no output)"
        || text?.StartsWith("The user doesn't want to proceed with this tool use.", StringComparison.Ordinal) == true;

    private static AgentFileChange? Applied(JsonElement detail)
    {
        if (detail.Str("filePath") is not { } path) return null;
        if (detail.Str("type") == "create" && detail.Str("content") is { } content)
            return AgentFileChange.Whole(path, AgentFileChangeKind.Add, content);
        if (detail.Array("structuredPatch") is not { } patch || patch.GetArrayLength() == 0) return null;
        var diff = new StringBuilder();
        foreach (var hunk in patch.EnumerateArray())
        {
            diff.Append("@@ -").Append(hunk.Long("oldStart")).Append(',').Append(hunk.Long("oldLines"))
                .Append(" +").Append(hunk.Long("newStart")).Append(',').Append(hunk.Long("newLines")).Append(" @@\n");
            foreach (var line in hunk.Array("lines")?.EnumerateArray() ?? default) diff.Append(line.GetString()).Append('\n');
        }
        return AgentFileChange.Create(path, AgentFileChangeKind.Update, diff.ToString());
    }

    public static string? ResultText(JsonElement result)
    {
        if (result.Str("content") is { } text) return text;
        return result.Array("content") is { } blocks
            ? string.Join('\n', blocks.EnumerateArray().Select(b => b.Str("text")).OfType<string>())
            : null;
    }

    public static IReadOnlyList<UserQuestion> Questions(JsonElement input) =>
        input.Array("questions")?.EnumerateArray().Select((q, i) => new UserQuestion(
            $"q{i + 1}", q.Str("question") ?? string.Empty, q.Str("header"),
            q.Array("options")?.EnumerateArray()
                .Select((o, n) => new UserQuestionOption($"o{n + 1}", o.Str("label") ?? string.Empty, o.Str("description")))
                .ToArray() ?? [],
            q.True("multiSelect"))).ToArray() ?? [];
}
