using System.Text.Json;
using System.Text.Json.Nodes;
using MolaGPT.Core.Chat;
using MolaGPT.Core.Chat.Providers;
using MolaGPT.Core.Models;
using MolaGPT.Storage;
using MolaGPT.Storage.Repositories;

namespace MolaGPT.ViewModels;

public sealed partial class ChatViewModel
{
    private const long UserSeedDedupWindowMs = 2000;

    internal sealed record StreamCheckpointPayload(
        string Content,
        string? Thinking,
        string? ThinkingSegmentsJson,
        string? ToolCallsJson,
        string? SourcesJson,
        string? SubagentsJson);

    internal void PostToUi(Action action)
    {
        if (_post is not null) _post(action);
        else action();
    }

    public bool HasUnsettledOfficialRun(string? conversationId = null)
    {
        var cid = conversationId ?? ConversationId;
        if (string.IsNullOrWhiteSpace(cid)) return false;
        if (string.Equals(ConversationId, cid, StringComparison.Ordinal))
        {
            for (var i = Messages.Count - 1; i >= 0; i--)
            {
                var m = Messages[i];
                if (m.Role == ChatMessage.RoleAssistant
                    && !string.IsNullOrWhiteSpace(m.StreamRunId)
                    && string.Equals(m.StreamRunStatus, "streaming", StringComparison.Ordinal))
                    return true;
            }
        }
        return StreamRunRepo?.GetLatestByConversation(cid) is not null;
    }

    internal MessageViewModel? FindMessageByRunId(string runId)
    {
        if (string.IsNullOrWhiteSpace(runId)) return null;
        for (var i = Messages.Count - 1; i >= 0; i--)
            if (string.Equals(Messages[i].StreamRunId, runId, StringComparison.Ordinal))
                return Messages[i];
        return null;
    }

    public async Task ReloadIfDisplayedAsync(string conversationId)
    {
        if (string.IsNullOrWhiteSpace(conversationId)
            || !string.Equals(ConversationId, conversationId, StringComparison.Ordinal))
            return;
        await LoadConversationAsync(conversationId, loadAllMessagesImmediately: false);
    }

    internal static StreamCheckpointPayload CaptureStreamCheckpoint(MessageViewModel vm)
    {
        var attempt = vm.CaptureRetryAttempt(includePendingThinking: true);
        string? segmentsJson = null;
        if (attempt.ThinkingSegments is { Count: > 0 })
        {
            var arr = new JsonArray(attempt.ThinkingSegments
                .Where(t => !string.IsNullOrWhiteSpace(t.Source))
                .Select(t => (JsonNode)new JsonObject
                {
                    ["source"] = t.Source,
                    ["content_offset"] = t.ContentOffset,
                    ["timeline_index"] = t.TimelineIndex,
                    ["elapsed_seconds"] = t.ElapsedSeconds
                })
                .ToArray());
            if (arr.Count > 0) segmentsJson = arr.ToJsonString(MessageMetaJson);
        }
        var toolsJson = attempt.ToolCalls is { Count: > 0 }
            ? BuildToolCallsJson(attempt.ToolCalls).ToJsonString(MessageMetaJson)
            : null;
        var sourcesJson = attempt.Sources is { Count: > 0 }
            ? BuildSourcesJson(attempt.Sources).ToJsonString(MessageMetaJson)
            : null;
        var subagentsJson = attempt.Subagents?.ToJsonString(MessageMetaJson);
        return new StreamCheckpointPayload(
            attempt.Content,
            attempt.Thinking,
            segmentsJson,
            toolsJson,
            sourcesJson,
            subagentsJson);
    }

    /// <summary>
    /// Ensures a local conversation and placeholder message exist for a server Run
    /// using its <c>run_seed</c> (covers initiator exiting before first placeholder push,
    /// or cross-device discovery).
    /// </summary>
    internal MessageRow? MaterializeRunSeedToStorage(
        string conversationId,
        string runId,
        JsonObject seed,
        string? fallbackModelId,
        long startedAtSec)
    {
        if (_messageRepo is null || _conversationRepo is null
            || string.IsNullOrWhiteSpace(conversationId) || string.IsNullOrWhiteSpace(runId))
            return null;

        var existing = _messageRepo.FindByStreamRunId(conversationId, runId);
        if (existing is not null) return existing;

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var startedMs = startedAtSec > 0 ? startedAtSec * 1000L : now;
        var kind = seed["kind"]?.GetValue<string>() ?? "turn";
        var modelId = seed["model"]?.GetValue<string>() ?? fallbackModelId;
        var modelLabel = seed["model_label"]?.GetValue<string>() ?? modelId;
        var anchorRunId = seed["anchor_run_id"]?.GetValue<string>();
        var convRow = _conversationRepo.Get(conversationId);
        if (convRow is { DeletedAt: not null }) return null;

        // A turn seed carries only the current pair. Wait for earlier messages to sync.
        var active = kind == "turn" ? _messageRepo.List(conversationId) : null;
        if (active is not null && ReadLong(seed, "anchor_count") > active.Count + 2)
            return null;

        var createdConv = false;
        if (convRow is null)
        {
            var rawTitle = seed["conversation_title"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(rawTitle))
                rawTitle = ExtractSeedUserText(seed["user_message"] as JsonObject);
            var title = ConversationTitleText.GenerateTitle(rawTitle);
            convRow = new ConversationRow(
                Id: conversationId,
                Title: title,
                ModelId: modelId ?? "auto",
                ProviderId: MolaGptProviderIds.Proxy,
                CreatedAt: startedMs,
                UpdatedAt: now,
                Pinned: false,
                DeletedAt: null);
            _conversationRepo.Upsert(convRow);
            createdConv = true;
        }

        var srObj = new JsonObject
        {
            ["id"] = runId,
            ["status"] = "streaming",
            ["started_at"] = startedMs
        };
        if (kind is "retry" or "continue") srObj["regen"] = true;
        if (kind == "continue") srObj["continue"] = true;
        if (!string.IsNullOrWhiteSpace(modelId)) srObj["model"] = modelId;
        if (!string.IsNullOrWhiteSpace(modelLabel)) srObj["model_label"] = modelLabel;

        MessageRow? result = null;
        if (kind is "retry" or "continue")
        {
            var target = !string.IsNullOrWhiteSpace(anchorRunId)
                ? _messageRepo.FindByStreamRunId(conversationId, anchorRunId)
                : _messageRepo.List(conversationId).LastOrDefault();
            if (string.IsNullOrWhiteSpace(anchorRunId)
                && (target is not { Role: ChatMessage.RoleAssistant } || target.CreatedAt > startedMs))
                return null;
            if (target is null) return null;

            var meta = ParseJsonObject(target.Meta);
            if (kind == "retry")
                EnsurePreviousRetryAttemptInMeta(meta, target);
            meta["streaming"] = true;
            meta.Remove("stopped");
            meta["stream_run"] = srObj;
            if (!string.IsNullOrWhiteSpace(modelLabel)) meta["model"] = modelLabel;
            var metaStr = meta.ToJsonString(MessageMetaJson);
            if (_messageRepo.Update(target.Id, target.Content, metaStr))
                result = target with { Meta = metaStr };
        }
        else
        {
            var userSeed = seed["user_message"] as JsonObject;
            var userText = ExtractSeedUserText(userSeed);
            var last = active?.LastOrDefault();
            string? parentId = last?.Id;

            if (userSeed is not null && !string.IsNullOrWhiteSpace(userText))
            {
                var userTs = ReadLong(userSeed, "timestamp") ?? startedMs;
                var sameLastUser = last is { Role: ChatMessage.RoleUser }
                    && (Math.Abs(last.CreatedAt - userTs) <= UserSeedDedupWindowMs
                        || string.Equals(last.Content, userText, StringComparison.Ordinal));
                if (!sameLastUser)
                {
                    var userMeta = BuildSeedUserMeta(userSeed);
                    var userId = Guid.NewGuid().ToString("N");
                    _messageRepo.Insert(new MessageRow(
                        userId, conversationId, ChatMessage.RoleUser, userText,
                        userMeta?.ToJsonString(MessageMetaJson), userTs, parentId));
                    parentId = userId;
                }
            }

            var assistantMeta = new JsonObject
            {
                ["streaming"] = true,
                ["stream_run"] = srObj
            };
            if (!string.IsNullOrWhiteSpace(modelLabel)) assistantMeta["model"] = modelLabel;
            var providerName = _providers.GetById(MolaGptProviderIds.Proxy)?.DisplayName;
            if (!string.IsNullOrWhiteSpace(providerName)) assistantMeta["provider"] = providerName;

            var assistantTs = ReadLong(seed, "assistant_timestamp") ?? now;
            var assistantId = Guid.NewGuid().ToString("N");
            var assistantRow = new MessageRow(
                assistantId, conversationId, ChatMessage.RoleAssistant, string.Empty,
                assistantMeta.ToJsonString(MessageMetaJson), assistantTs, parentId);
            _messageRepo.Insert(assistantRow);
            result = assistantRow;
        }

        if (createdConv && convRow is not null)
        {
            var touched = new ConversationTouchedEventArgs(
                convRow.Id, convRow.Title, DateTimeOffset.FromUnixTimeMilliseconds(convRow.UpdatedAt),
                convRow.ProviderId, null);
            PostToUi(() => ConversationTouched?.Invoke(this, touched));
        }
        return result;
    }

    /// <summary>
    /// Precisely writes a settled official v2 run result into the matching assistant message
    /// in SQLite without disturbing sibling branches, parent links, or later turns.
    /// </summary>
    internal bool ApplyRecoveredRunToStorage(
        string conversationId,
        string runId,
        CompletedStreamData data,
        string finalStatus,
        string? modelId,
        string? modelLabel,
        string? continuePrefix,
        bool isRegen,
        bool isContinue,
        long startedAtMs,
        string? targetMessageId = null)
    {
        if (_messageRepo is null || _conversationRepo is null
            || string.IsNullOrWhiteSpace(conversationId) || string.IsNullOrWhiteSpace(runId))
            return false;

        var conv = _conversationRepo.Get(conversationId);
        if (conv is null || conv.DeletedAt is not null) return false;

        MessageRow? target = !string.IsNullOrWhiteSpace(targetMessageId) ? _messageRepo.Get(targetMessageId) : null;
        if (target is null || !string.Equals(target.ConversationId, conversationId, StringComparison.Ordinal))
            target = _messageRepo.FindByStreamRunId(conversationId, runId);
        if (target is null) return false;

        var existingMeta = ParseJsonObject(target.Meta);
        var isStopped = string.Equals(finalStatus, "stopped", StringComparison.Ordinal);

        string finalContent;
        string? finalThinking = data.Thinking is { Count: > 0 }
            ? string.Concat(data.Thinking.Select(s => s.Text))
            : null;
        var finalSegments = new List<ThinkingSegmentDelta>();
        var finalTools = new List<ToolCallDelta>();
        JsonObject? finalSubagents = data.Subagents?.DeepClone() as JsonObject;
        IReadOnlyList<SourceReference>? finalSources = data.Sources;

        if (isContinue)
        {
            var prefix = continuePrefix ?? target.Content ?? string.Empty;
            var offsetShift = prefix.Length;
            var timelineShift = 0;

            using (var existingDoc = JsonDocument.Parse(existingMeta.ToJsonString(MessageMetaJson)))
            {
                var priorSegs = ParseThinkingSegments(existingDoc.RootElement);
                if (priorSegs is { Count: > 0 })
                {
                    finalSegments.AddRange(priorSegs);
                    timelineShift = Math.Max(timelineShift, priorSegs.Max(s => (s.TimelineIndex ?? 0) + 1));
                }
                var priorTools = ParseToolCalls(existingDoc.RootElement);
                if (priorTools is { Count: > 0 })
                {
                    finalTools.AddRange(priorTools);
                    timelineShift = Math.Max(timelineShift, priorTools.Max(t => (t.TimelineIndex ?? 0) + 1));
                }
                var priorThinking = ReadString(existingDoc.RootElement, "thinking");
                if (!string.IsNullOrWhiteSpace(priorThinking))
                    finalThinking = string.IsNullOrWhiteSpace(finalThinking)
                        ? priorThinking
                        : priorThinking + "\n\n" + finalThinking;
                var priorSources = ParseSources(existingDoc.RootElement);
                if (priorSources is { Count: > 0 } && finalSources is not { Count: > 0 })
                    finalSources = priorSources;
            }

            if (data.Thinking is { Count: > 0 })
            {
                foreach (var seg in data.Thinking)
                    finalSegments.Add(new ThinkingSegmentDelta(
                        seg.Text, seg.ContentOffset + offsetShift, 0, seg.TimelineIndex + timelineShift));
            }
            if (data.ToolCalls is { Count: > 0 })
            {
                foreach (var tool in data.ToolCalls)
                    finalTools.Add(tool with
                    {
                        ContentOffset = (tool.ContentOffset ?? 0) + offsetShift,
                        TimelineIndex = (tool.TimelineIndex ?? 0) + timelineShift
                    });
            }

            finalContent = prefix + data.Text;
        }
        else
        {
            if (data.Thinking is { Count: > 0 })
            {
                foreach (var seg in data.Thinking)
                    finalSegments.Add(new ThinkingSegmentDelta(seg.Text, seg.ContentOffset, 0, seg.TimelineIndex));
            }
            if (data.ToolCalls is { Count: > 0 })
                finalTools.AddRange(data.ToolCalls);
            finalContent = data.Text;
        }

        if (isStopped)
            finalContent = MolaGptStreamDecoder.SanitizeStoppedContent(finalContent);

        existingMeta.Remove("streaming");
        if (isStopped) existingMeta["stopped"] = true;
        else existingMeta.Remove("stopped");

        if (!string.IsNullOrWhiteSpace(modelLabel)) existingMeta["model"] = modelLabel;
        if (!string.IsNullOrWhiteSpace(finalThinking)) existingMeta["thinking"] = finalThinking;
        else existingMeta.Remove("thinking");

        if (finalSegments.Count > 0)
        {
            existingMeta["thinking_segments"] = new JsonArray(finalSegments
                .Where(t => !string.IsNullOrWhiteSpace(t.Source))
                .Select(t => (JsonNode)new JsonObject
                {
                    ["source"] = t.Source,
                    ["content_offset"] = t.ContentOffset,
                    ["timeline_index"] = t.TimelineIndex,
                    ["elapsed_seconds"] = t.ElapsedSeconds
                }).ToArray());
        }
        else existingMeta.Remove("thinking_segments");

        if (finalTools.Count > 0)
            existingMeta["tool_calls"] = BuildToolCallsJson(finalTools);
        else existingMeta.Remove("tool_calls");

        if (finalSources is { Count: > 0 })
            existingMeta["sources"] = BuildSourcesJson(finalSources);
        if (finalSubagents is not null)
            existingMeta["subagents"] = finalSubagents;
        if (data.Usage is not null)
            existingMeta["response_stats"] = BuildUsageJson(data.Usage);
        if (!string.IsNullOrWhiteSpace(data.FinishReason) && data.FinishReason != "stop")
            existingMeta["finish_reason"] = data.FinishReason;
        else existingMeta.Remove("finish_reason");
        if (data.Error is not null && !isStopped)
            existingMeta["error"] = JsonSerializer.SerializeToNode(data.Error, MessageMetaJson);
        else existingMeta.Remove("error");

        var sr = existingMeta["stream_run"] as JsonObject ?? new JsonObject();
        sr["id"] = runId;
        sr["status"] = finalStatus;
        if (startedAtMs > 0) sr["started_at"] = startedAtMs;
        if (isRegen || isContinue) sr["regen"] = true;
        if (isContinue) sr["continue"] = true;
        if (!string.IsNullOrWhiteSpace(modelId)) sr["model"] = modelId;
        if (!string.IsNullOrWhiteSpace(modelLabel)) sr["model_label"] = modelLabel;
        existingMeta["stream_run"] = sr;

        if ((isRegen || isContinue) && existingMeta["retry"] is JsonObject retryObj
            && retryObj["attempts"] is JsonArray attempts)
        {
            var settledAttempt = new JsonObject { ["content"] = finalContent };
            if (!string.IsNullOrWhiteSpace(modelLabel)) settledAttempt["model_label"] = modelLabel;
            if (!string.IsNullOrWhiteSpace(finalThinking)) settledAttempt["thinking"] = finalThinking;
            if (isStopped) settledAttempt["stopped"] = true;
            if (data.Usage is not null) settledAttempt["response_stats"] = BuildUsageJson(data.Usage);
            if (finalSources is { Count: > 0 }) settledAttempt["sources"] = BuildSourcesJson(finalSources);
            if (finalTools.Count > 0) settledAttempt["tool_calls"] = BuildToolCallsJson(finalTools);

            // Replace unsettled placeholder tail if present; otherwise append as newest attempt.
            if (attempts.Count >= 2 && string.IsNullOrEmpty(attempts[^1]?["content"]?.GetValue<string>()))
                attempts[^1] = settledAttempt;
            else
                attempts.Add(settledAttempt);
            retryObj["current"] = attempts.Count - 1;
        }

        var updatedId = _messageRepo.TryUpdateByMessageOrRunId(
            conversationId, target.Id, runId, finalContent, existingMeta.ToJsonString(MessageMetaJson));
        if (updatedId is null) return false;

        _conversationRepo.TouchActive(conversationId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        return true;
    }

    private static JsonObject ParseJsonObject(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new JsonObject();
        try { return JsonNode.Parse(json) as JsonObject ?? new JsonObject(); }
        catch (JsonException) { return new JsonObject(); }
    }

    private static void EnsurePreviousRetryAttemptInMeta(JsonObject meta, MessageRow target)
    {
        if (meta["retry"] is not JsonObject retry)
        {
            retry = new JsonObject { ["current"] = 0, ["attempts"] = new JsonArray() };
            meta["retry"] = retry;
        }
        if (retry["attempts"] is not JsonArray attempts)
        {
            attempts = new JsonArray();
            retry["attempts"] = attempts;
        }
        if (attempts.Count == 0 && !string.IsNullOrEmpty(target.Content))
        {
            var prior = new JsonObject { ["content"] = target.Content };
            if (meta["model"] is JsonNode m) prior["model_label"] = m.DeepClone();
            if (meta["thinking"] is JsonNode th) prior["thinking"] = th.DeepClone();
            if (meta["response_stats"] is JsonNode rs) prior["response_stats"] = rs.DeepClone();
            if (meta["sources"] is JsonNode src) prior["sources"] = src.DeepClone();
            if (meta["tool_calls"] is JsonNode tc) prior["tool_calls"] = tc.DeepClone();
            attempts.Add(prior);
            retry["current"] = 0;
        }
    }

    private static string ExtractSeedUserText(JsonObject? userSeed)
    {
        if (userSeed is null) return string.Empty;
        var content = userSeed["content"];
        if (content is JsonValue val && val.TryGetValue<string>(out var s)) return s ?? string.Empty;
        if (content is JsonArray arr)
        {
            var texts = new List<string>();
            foreach (var part in arr.OfType<JsonObject>())
            {
                if (string.Equals(part["type"]?.GetValue<string>(), "text", StringComparison.Ordinal)
                    && part["text"]?.GetValue<string>() is { Length: > 0 } t)
                    texts.Add(t);
            }
            return string.Join("\n", texts);
        }
        return string.Empty;
    }

    private static JsonObject? BuildSeedUserMeta(JsonObject userSeed)
    {
        var meta = userSeed["meta"]?.DeepClone() as JsonObject;
        if (userSeed["content"] is JsonArray arr)
        {
            meta ??= new JsonObject();
            meta["content_parts"] = arr.DeepClone();
        }
        return meta;
    }

    private static long? ReadLong(JsonObject obj, string key) =>
        obj[key] is JsonValue v && v.TryGetValue<long>(out var n) ? n : null;
}
