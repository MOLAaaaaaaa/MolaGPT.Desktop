using System.Text;
using System.Text.Json;
using MolaGPT.Core.Models;

namespace MolaGPT.Core.Chat.Agents.External;

/// <summary>Turns a stored Codex thread into messages.</summary>
internal static class CodexHistory
{
    public static IReadOnlyList<ExternalAgentHistoryMessage> Read(JsonElement thread, string? folder)
    {
        var messages = new List<ExternalAgentHistoryMessage>();
        foreach (var turn in thread.Array("turns")?.EnumerateArray() ?? default)
        {
            // A child may inherit parent turns. Do not present them as its own work.
            if (thread.Str("parentThreadId") is not null && turn.Long("startedAt") < thread.Long("createdAt")) continue;
            var at = turn.Long("startedAt") is { } seconds ? DateTimeOffset.FromUnixTimeSeconds(seconds) : (DateTimeOffset?)null;
            var text = new StringBuilder();
            var thinking = new StringBuilder();
            var tools = new List<ToolCallDelta>();

            void EndReply()
            {
                if (text.Length > 0 || tools.Count > 0)
                    messages.Add(new(ChatMessage.RoleAssistant, text.ToString(), thinking.Length == 0 ? null : thinking.ToString(), tools.ToArray(), at));
                text.Clear();
                thinking.Clear();
                tools.Clear();
            }

            foreach (var item in turn.Array("items")?.EnumerateArray() ?? default)
            {
                switch (item.Str("type"))
                {
                    case "userMessage":
                        EndReply();
                        var said = string.Join("\n", item.Array("content")?.EnumerateArray().Select(c => c.Str("text")).OfType<string>() ?? []);
                        if (said.Length > 0) messages.Add(new(ChatMessage.RoleUser, said, null, [], at));
                        break;
                    case "agentMessage" or "plan":
                        if (text.Length > 0) text.Append("\n\n");
                        text.Append(item.Str("text"));
                        break;
                    case "reasoning":
                        foreach (var part in item.Array("summary")?.EnumerateArray() ?? default)
                        {
                            if (thinking.Length > 0) thinking.Append("\n\n");
                            thinking.Append(part.GetString());
                        }
                        break;
                    default:
                        if (CodexItems.ToTool(item, folder) is { } tool)
                            tools.Add(tool with { Status = tool.Status == "running" ? "cancelled" : tool.Status, ContentOffset = text.Length });
                        break;
                }
            }
            EndReply();
        }
        return messages;
    }
}
