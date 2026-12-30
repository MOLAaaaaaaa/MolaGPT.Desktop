using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MolaGPT.Core.Chat.Agents.External;

internal sealed partial class AcpEngine
{
    public async IAsyncEnumerable<ExternalAgentSession> ListSessionsAsync(string folder,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (DeepSeek || ExternalAgentLocator.Find(kind) is null) yield break;
        using var lease = await RentAsync(ct).ConfigureAwait(false);
        if (!Features.TerminalSessions) yield break;
        string? cursor = null;
        do
        {
            var args = new JsonObject { ["cwd"] = folder };
            if (cursor != null) args["cursor"] = cursor;
            var page = await lease.Server.CallAsync("session/list", args, ct).ConfigureAwait(false);
            if (page.Array("sessions") is not { } sessions) yield break;
            foreach (var s in sessions.EnumerateArray())
            {
                if (s.Str("sessionId") is not { } id || !DateTimeOffset.TryParse(s.Str("updatedAt"), out var at)
                    || at < ExternalAgentProvider.OldestSession || s.Str("cwd") is not { } cwd
                    || !Path.TrimEndingDirectorySeparator(folder).Equals(Path.TrimEndingDirectorySeparator(cwd), StringComparison.OrdinalIgnoreCase))
                    continue;
                yield return new(kind, id, s.Str("title") ?? id, at);
            }
            cursor = page.Str("nextCursor");
        } while (!string.IsNullOrEmpty(cursor));
    }

    public async Task<IReadOnlyList<ExternalAgentHistoryMessage>> ReadSessionAsync(string folder, string sessionId, CancellationToken ct)
    {
        using var lease = await RentAsync(ct).ConfigureAwait(false);
        if (!Features.TerminalSessions) throw new ExternalAgentException("此引擎不支持读取终端会话。");
        var messages = new List<ExternalAgentHistoryMessage>();
        var text = new StringBuilder();
        var thought = new StringBuilder();
        var items = new AcpItems(folder);
        var tools = new List<ToolCallDelta>();
        string? role = null, messageId = null;
        void Finish()
        {
            if (role != null)
                messages.Add(new(role, text.ToString(), thought.ToString(), tools.ToArray(), null, messageId));
            text.Clear();
            thought.Clear();
            tools.Clear();
            messageId = null;
        }
        void Read(JsonElement update)
        {
            var type = update.Str("sessionUpdate");
            if (type is not ("agent_message_chunk" or "agent_thought_chunk" or "user_message_chunk" or "tool_call" or "tool_call_update")) return;
            var next = type == "user_message_chunk" ? "user" : "assistant";
            if (role != next || next == "user") Finish();
            role = next;
            var block = update.Obj("content")?.Str("text");
            if (type == "agent_thought_chunk") thought.Append(block);
            else if (type is "tool_call" or "tool_call_update")
            {
                if (items.Update(update) is not { } tool) return;
                var i = tools.FindIndex(t => t.Id == tool.Id);
                if (i < 0) tools.Add(tool with { ContentOffset = text.Length });
                else tools[i] = tool with { ContentOffset = tools[i].ContentOffset };
            }
            else
            {
                if (update.Str("messageId") is { } id)
                {
                    if (messageId != null && messageId != id) text.Append("\n\n");
                    messageId = id;
                }
                text.Append(block);
            }
        }
        if (!_updates.TryAdd(sessionId, Read)) throw new ExternalAgentException("此会话正在使用中。");
        try
        {
            await lease.Server.CallAsync("session/load", Params(folder, sessionId, null), ct).ConfigureAwait(false);
            Finish();
            await CloseAsync(lease.Server, sessionId).ConfigureAwait(false);
            return messages;
        }
        finally { _updates.TryRemove(sessionId, out _); }
    }

    public async Task<(string? SessionId, ClaudeFork? PendingFork)> ForkAsync(string folder, string sessionId,
        ClaudeFork? pending, IReadOnlyList<string> prompts, bool retry, CancellationToken ct, string? messageId = null)
    {
        if (retry && prompts.Count == 1) return (null, null);
        if (retry || DeepSeek || string.IsNullOrEmpty(messageId))
            throw new ExternalAgentException("此回答没有可用的分支位置。");
        using var lease = await RentAsync(ct).ConfigureAwait(false);
        if (!Features.ForkFromMessage) throw new ExternalAgentException("此引擎不支持创建分支。");
        var args = Params(folder, sessionId, null);
        args["_meta"] = new JsonObject
        {
            ["jetbrains"] = new JsonObject { ["air"] = new JsonObject
            {
                ["fork"] = new JsonObject { ["version"] = 1, ["messageId"] = messageId }
            } }
        };
        var fork = await lease.Server.CallAsync("session/fork", args, ct).ConfigureAwait(false);
        if (fork.Str("sessionId") is not { Length: > 0 } id || id == sessionId)
            throw new ExternalAgentException("无法创建独立分支。");
        await CloseAsync(lease.Server, id).ConfigureAwait(false);
        return (id, null);
    }
}
