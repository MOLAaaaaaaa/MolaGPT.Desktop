using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MolaGPT.Core.Chat.Agents.External;

/// <summary>Turns Codex thread items into tool rows.</summary>
internal static partial class CodexItems
{
    /// <summary>The row an item is shown as, or null for items that are not tool work
    /// (messages, reasoning, plans, bookkeeping).</summary>
    public static ToolCallDelta? ToTool(JsonElement item, string? folder)
    {
        if (item.Str("id") is not { } id) return null;
        return item.Str("type") switch
        {
            "commandExecution" => CommandRow(id, item, folder),
            "fileChange" => new(id, AgentTools.Edit, Status(item),
                ArgumentsJson: AgentFileChange.ToArguments(Changes(item), folder),
                ResultPreviewJson: Finished(item) ? AgentTools.Result(item.Str("status") == "completed", null) : null),
            "mcpToolCall" when item.Str("server") == "molagpt" && item.Str("tool") is "delegate_task" or "send_message" =>
                new(id, item.Str("tool")!, Status(item),
                    ArgumentsJson: item.TryGetProperty("arguments", out var dispatchArgs) ? dispatchArgs.GetRawText() : null,
                    ResultPreviewJson: Finished(item) ? ContentText(item.Obj("result")) : null),
            "mcpToolCall" => new(id, AgentTools.Other, Status(item),
                Label: $"{item.Str("server")} · {item.Str("tool")}",
                ArgumentsJson: item.TryGetProperty("arguments", out var mcpArgs) ? mcpArgs.GetRawText() : null,
                ResultPreviewJson: Finished(item)
                    ? AgentTools.Result(item.Str("status") == "completed", item.Obj("error")?.Str("message") ?? ContentText(item.Obj("result")))
                    : null),
            "dynamicToolCall" => new(id, AgentTools.Other, Status(item),
                Label: item.Str("tool"),
                ArgumentsJson: item.TryGetProperty("arguments", out var args) ? args.GetRawText() : null),
            "webSearch" => new(id, AgentTools.WebSearch, Status(item), ArgumentsJson: AgentTools.SearchArgs(item.Str("query"))),
            "imageView" => new(id, AgentTools.Read, "completed", ArgumentsJson: AgentTools.Args(("path", AgentFileChange.Relative(item.Str("path"), folder)))),
            "collabAgentToolCall" when item.Str("tool") == "spawnAgent" => new(id, AgentTools.Task, Status(item),
                ArgumentsJson: AgentTools.Args(("prompt", item.Str("prompt")))),
            _ => null
        };
    }

    private static ToolCallDelta CommandRow(string id, JsonElement item, string? folder)
    {
        var status = Status(item);
        var result = Finished(item)
            ? AgentTools.Result(item.Str("status") == "completed", item.Str("aggregatedOutput"), (int?)item.Long("exitCode"))
            : null;
        // Codex reads and searches through the shell; it reports what a command amounts to.
        if (item.Array("commandActions") is { } actions && actions.GetArrayLength() == 1)
        {
            var action = actions[0];
            switch (action.Str("type"))
            {
                case "read": return new(id, AgentTools.Read, status, ArgumentsJson: AgentTools.Args(("path", AgentFileChange.Relative(action.Str("path"), folder))), ResultPreviewJson: result);
                case "search" when action.Str("query") is { Length: > 0 } query:
                    return new(id, AgentTools.Grep, status, ArgumentsJson: AgentTools.Args(("pattern", query), ("root", AgentFileChange.Relative(action.Str("path"), folder))), ResultPreviewJson: result);
            }
        }
        return new(id, AgentTools.Command, status, ArgumentsJson: AgentTools.Args(("command", Command(item))), ResultPreviewJson: result);
    }

    /// <summary>The command as the agent wrote it, without the shell Codex wraps it in.</summary>
    public static string Command(JsonElement source)
    {
        if (source.Array("commandActions") is { } actions && actions.GetArrayLength() == 1
            && actions[0].Str("command") is { Length: > 0 } single)
            return single;
        var command = source.Str("command") ?? string.Empty;
        var wrapped = ShellWrapper().Match(command);
        return wrapped.Success ? wrapped.Groups["body"].Value : command;
    }

    [GeneratedRegex("""^\S*(?:bash|zsh|sh|pwsh|powershell)(?:\.exe)?["']?\s+(?:-\w+\s+)*?-(?:lc|c|Command)\s+(?<q>['"])(?<body>.*)\k<q>$""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ShellWrapper();

    public static IReadOnlyList<AgentFileChange> Changes(JsonElement item)
    {
        if (item.Array("changes") is not { } changes) return [];
        return changes.EnumerateArray().Select(change =>
        {
            var path = change.Str("path") ?? string.Empty;
            var diff = change.Str("diff") ?? string.Empty;
            return change.Obj("kind")?.Str("type") switch
            {
                // Added and deleted files come as their plain content.
                "add" => AgentFileChange.Whole(path, AgentFileChangeKind.Add, diff),
                "delete" => AgentFileChange.Whole(path, AgentFileChangeKind.Delete, diff),
                _ => AgentFileChange.Create(path, AgentFileChangeKind.Update, WithoutFileHeader(diff), change.Obj("kind")?.Str("move_path"))
            };
        }).ToArray();
    }

    private static string WithoutFileHeader(string diff)
    {
        var start = diff.StartsWith("@@", StringComparison.Ordinal) ? 0 : diff.IndexOf("\n@@", StringComparison.Ordinal) + 1;
        return diff[start..];
    }

    private static bool Finished(JsonElement item) => item.Str("status") is { } status && status != "inProgress";

    private static string Status(JsonElement item) => item.Str("status") switch
    {
        "inProgress" => "running",
        "failed" => "failed",
        "declined" => "declined",
        // Items without a status of their own are complete once Codex says so.
        null => item.Long("completedAtMs") is null ? "running" : "completed",
        _ => "completed"
    };

    private static string? ContentText(JsonElement? result)
    {
        if (result?.Array("content") is not { } content) return null;
        var text = new StringBuilder();
        foreach (var block in content.EnumerateArray())
            if (block.Str("text") is { } part) text.AppendLine(part);
        return text.ToString();
    }

    public static string TodoText(JsonElement plan) => string.Join('\n', plan.EnumerateArray().Select(step =>
        TodoLine(step.Str("status") switch { "completed" => "completed", "inProgress" => "in_progress", _ => "pending" }, step.Str("step"))));

    internal static string TodoLine(string? status, string? text) =>
        (status switch { "completed" => "✓ ", "in_progress" => "▸ ", _ => "○ " }) + text;
}
