using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using MolaGPT.Core.Auth;
using MolaGPT.Core.Chat;
using MolaGPT.Core.Chat.Providers;
using MolaGPT.Core.Chat.Tools;
using MolaGPT.Core.Models;
using MolaGPT.Presentation;
using MolaGPT.Storage;
using MolaGPT.Storage.Repositories;
using MolaGPT.ViewModels.Services;

namespace MolaGPT.ViewModels;

public sealed partial class ComposerViewModel
{
    private static class StreamRunPolicy
    {
        public static readonly TimeSpan LeaseRenewInterval = TimeSpan.FromSeconds(15);
        public const int BackoffMaxSeconds = 15;
        public const int BackoffMaxShift = 4;
        public const int MaxMissingProbesInitial = 2;
        public const int MaxMissingProbes = 3;
        public const int ClaimMaxAttempts = 6;
        public const int ClaimRetryMinSeconds = 1;
        public const int ClaimRetryMaxSeconds = 3;

        public static TimeSpan ExponentialBackoff(int attempt) =>
            TimeSpan.FromSeconds(Math.Min(BackoffMaxSeconds, 1 << Math.Min(attempt, BackoffMaxShift)));
    }

    private readonly SemaphoreSlim _reconcileGate = new(1, 1);
    private readonly ConcurrentDictionary<string, byte> _reconcilingConversations = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _activeRecoveredRuns = new(StringComparer.Ordinal);

    public Action<string>? StreamRunLog { get; set; }

    private void LogStreamRun(string message) => StreamRunLog?.Invoke(message);

    internal bool IsReconcilingConversation(string conversationId) =>
        _reconcilingConversations.ContainsKey(conversationId);

    private static string CreateOfficialRunId() =>
        $"sess_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}_{Guid.NewGuid().ToString("N")[..24]}";

    private MolaGptProxyProvider? ResolveOfficialProxy() =>
        _chat.Providers.GetById(MolaGptProviderIds.Proxy) as MolaGptProxyProvider;

    private void NotifyTurnEligibilityChanged()
    {
        _chat.PostToUi(() =>
        {
            SendCommand.NotifyCanExecuteChanged();
            RetryCommand.NotifyCanExecuteChanged();
            ContinueCommand.NotifyCanExecuteChanged();
        });
    }

    private void UpsertInitialStreamRun(BackgroundStreamTask turn)
    {
        if (StreamRunRepo is null || string.IsNullOrWhiteSpace(turn.SessionId)) return;
        try
        {
            var cp = ChatViewModel.CaptureStreamCheckpoint(turn.AssistantMessage);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            StreamRunRepo.Upsert(new StreamRunRow(
                RunId: turn.SessionId,
                ConversationId: turn.ConversationId,
                MessageId: turn.AssistantMessage.MessageId ?? string.Empty,
                Kind: turn.RunKind,
                ModelId: turn.ModelId,
                ModelLabel: turn.ModelLabel,
                Status: "streaming",
                Cursor: Volatile.Read(ref turn.ConfirmedCursor),
                StopRequested: false,
                StopCursor: null,
                Content: cp.Content,
                Thinking: cp.Thinking,
                ThinkingSegmentsJson: cp.ThinkingSegmentsJson,
                ToolCallsJson: cp.ToolCallsJson,
                SourcesJson: cp.SourcesJson,
                SubagentsJson: cp.SubagentsJson,
                ContinuePrefix: turn.ContinuePrefix,
                StartedAt: turn.StartedAtMs > 0 ? turn.StartedAtMs : now,
                UpdatedAt: now));
        }
        catch (Exception ex)
        {
            LogStreamRun($"upsert initial checkpoint failed run={turn.SessionId} type={ex.GetType().Name}");
        }
    }

    private void SaveOfficialCheckpoint(BackgroundStreamTask turn)
    {
        if (StreamRunRepo is null || string.IsNullOrWhiteSpace(turn.SessionId)) return;
        try
        {
            var cp = ChatViewModel.CaptureStreamCheckpoint(turn.AssistantMessage);
            StreamRunRepo.UpdateCheckpoint(
                turn.SessionId,
                Volatile.Read(ref turn.ConfirmedCursor),
                cp.Content,
                cp.Thinking,
                cp.ThinkingSegmentsJson,
                cp.ToolCallsJson,
                cp.SourcesJson,
                cp.SubagentsJson,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }
        catch (Exception ex)
        {
            LogStreamRun($"save checkpoint failed run={turn.SessionId} type={ex.GetType().Name}");
        }
    }

    private void AttachRunSeed(
        Dictionary<string, object> extras,
        BackgroundStreamTask turn,
        MessageViewModel? userMsg,
        ProviderModel model,
        string? anchorRunId)
    {
        if (turn.IsPrivacyMode || IsCloudSyncEnabled?.Invoke() != true) return;
        JsonObject? userSeed = null;
        if (userMsg is not null)
        {
            if (BuildCloudMessageJson is not null && !string.IsNullOrWhiteSpace(userMsg.MessageId)
                && _chat.MessageRepo?.Get(userMsg.MessageId) is { } userRow)
            {
                userSeed = BuildCloudMessageJson(userRow);
            }
            else
            {
                userSeed = new JsonObject
                {
                    ["role"] = ChatMessage.RoleUser,
                    ["content"] = userMsg.FullContent,
                    ["timestamp"] = userMsg.Timestamp.ToUnixTimeMilliseconds()
                };
            }
        }

        var seed = new JsonObject
        {
            ["kind"] = turn.RunKind,
            ["assistant_timestamp"] = turn.StartedAtMs > 0
                ? turn.StartedAtMs
                : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            ["model"] = model.Id,
            ["model_label"] = model.DisplayName,
            ["anchor_count"] = _chat.Messages.Count
        };
        if (userSeed is not null) seed["user_message"] = userSeed;
        if (!string.IsNullOrWhiteSpace(anchorRunId)) seed["anchor_run_id"] = anchorRunId;
        if (!string.IsNullOrWhiteSpace(_chat.ConversationTitle) && _chat.ConversationTitle != "新对话")
            seed["conversation_title"] = _chat.ConversationTitle;
        if (turn.IsContinuation && turn.ContinuePrefix is not null)
            seed["continue_prefix"] = turn.ContinuePrefix;

        extras[InternalExtraBodyKeys.RunSeed] = seed;
    }

    private void BindQuestions(MolaGptStreamDecoder decoder, MolaGptProxyProvider proxy, BackgroundStreamTask turn,
        string runId, long accountGeneration, CancellationToken ct)
    {
        decoder.QuestionChanged = frame =>
        {
            if (ct.IsCancellationRequested || proxy.AccountSessionGeneration != accountGeneration) return;
            if (frame is not { } data)
            {
                UserQuestions.SetChatQuestion(turn.ConversationId, runId, null);
                return;
            }
            var raw = data.GetProperty("pendingQuestion");
            if (!UserQuestionTool.TryParseQuestions("{\"questions\":" + raw.GetProperty("questions").GetRawText() + "}",
                out var questions, out _)) return;
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var remaining = raw.GetProperty("deadlineAtMs").GetInt64() - data.GetProperty("serverNowMs").GetInt64();
            var pending = new PendingUserQuestionSet(turn.ConversationId, raw.GetProperty("requestId").GetString()!,
                now, now + Math.Max(0, remaining), raw.GetProperty("timeoutPolicy").GetString() == "skipped"
                    ? UserQuestionTimeoutPolicy.Skipped : UserQuestionTimeoutPolicy.Delegated, questions);
            UserQuestions.SetChatQuestion(turn.ConversationId, runId, pending, (requestId, answers) =>
            {
                if (proxy.AccountSessionGeneration != accountGeneration) throw new OperationCanceledException();
                return proxy.AnswerQuestionAsync(runId, requestId, answers, ct);
            });
        };
    }

    private async Task RunOfficialV2StreamLoopAsync(
        MolaGptProxyProvider proxy,
        ChatRequest request,
        BackgroundStreamTask turn)
    {
        var assistant = turn.AssistantMessage;
        assistant.MarkRequestStarted();
        RememberArtifactContext(assistant, PythonArtifactMarkdownRewriter.CreateWorkspaceContext(request.ConversationId));
        var ct = turn.Cts.Token;
        var runId = turn.SessionId!;
        var decoder = new MolaGptStreamDecoder();
        var accountGeneration = proxy.AccountSessionGeneration;

        BindQuestions(decoder, proxy, turn, runId, accountGeneration, ct);
        assistant.RoutesModelKey = null;
        assistant.RoutesModelName = null;
        request = request with
        {
            ResolvedEndpoint = _ => turn.IsDispatched = true,
            ResolvedRoutesModel = (key, name) =>
            {
                assistant.RoutesModelKey = key;
                assistant.RoutesModelName = name;
            }
        };

        using var loopBgCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var checkpointTask = SaveStreamProgressAsync(turn, loopBgCts.Token);
        var leaseTask = RenewOfficialLeaseLoopAsync(proxy, runId, turn, loopBgCts.Token);

        turn.IsReadingStream = true;
        if (ReferenceEquals(_activeTask, turn)) NotifyInjectState();

        ChatRequestException? transportError = null;
        try
        {
            try
            {
                await foreach (var chunk in proxy.StreamChatAsync(request, decoder, ct).WithCancellation(ct))
                {
                    SyncConfirmedCursor(turn, decoder);
                    turn.HasUnsavedChanges = true;
                    if (chunk.Tool is { } tool) TrackTool(turn, tool);
                    ApplyStreamChunk(assistant, chunk, request.ConversationId);
                }
                SyncConfirmedCursor(turn, decoder);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && turn.IsDispatched && IsStreamTransportFailure(ex))
            {
                transportError = ex as ChatRequestException;
            }

            // Reconnect via stream_runs.php?action=attach until authoritative run_end arrives.
            await DrainOfficialAttachUntilEndAsync(proxy, runId, decoder, turn, accountGeneration, transportError, ct);

            ct.ThrowIfCancellationRequested();
            if (proxy.AccountSessionGeneration != accountGeneration)
                throw new OperationCanceledException("账户已切换，原请求已取消。");

            await FinalizeDecodedOfficialRunStateAsync(proxy, runId, decoder, turn, ct);
        }
        finally
        {
            turn.IsReadingStream = false;
            if (ReferenceEquals(_activeTask, turn)) NotifyInjectState();
            UserQuestions.SetChatQuestion(turn.ConversationId, runId, null);
            loopBgCts.Cancel();
            try { await checkpointTask; } catch (OperationCanceledException) { }
            try { await leaseTask; } catch (OperationCanceledException) { }
        }
    }

    private async Task DrainOfficialAttachUntilEndAsync(
        MolaGptProxyProvider proxy,
        string runId,
        MolaGptStreamDecoder decoder,
        BackgroundStreamTask turn,
        long accountGeneration,
        ChatRequestException? initialTransportError,
        CancellationToken ct)
    {
        var assistant = turn.AssistantMessage;
        var backoffAttempt = 0;
        var missingProbes = 0;

        while (decoder.RunEndStatus is null)
        {
            ct.ThrowIfCancellationRequested();
            if (proxy.AccountSessionGeneration != accountGeneration)
                throw new OperationCanceledException("账户已切换，原请求已取消。");

            if (decoder.WaitingForQuestion) await Task.Delay(2000, ct);
            else if (!decoder.RotateRequested)
            {
                await Task.Delay(StreamRunPolicy.ExponentialBackoff(backoffAttempt++), ct);
            }

            if (proxy.AccountSessionGeneration != accountGeneration)
                throw new OperationCanceledException("账户已切换，原请求已取消。");

            try
            {
                await foreach (var chunk in proxy.AttachStreamAsync(runId, decoder, ct).WithCancellation(ct))
                {
                    backoffAttempt = 0;
                    missingProbes = 0;
                    SyncConfirmedCursor(turn, decoder);
                    turn.HasUnsavedChanges = true;
                    if (chunk.Tool is { } tool) TrackTool(turn, tool);
                    ApplyStreamChunk(assistant, chunk, turn.ConversationId);
                }
                SyncConfirmedCursor(turn, decoder);
            }
            catch (ChatRequestException ex) when (ex.Error.Type == "stream_unavailable")
            {
                missingProbes++;
                if (turn.IsExplicitStop)
                {
                    turn.StreamRunFinalStatus = "stopped";
                    return;
                }
                if (Volatile.Read(ref turn.ConfirmedCursor) == 0 && missingProbes >= StreamRunPolicy.MaxMissingProbesInitial)
                {
                    if (initialTransportError is not null) throw initialTransportError;
                    throw;
                }
                if (missingProbes >= StreamRunPolicy.MaxMissingProbes)
                {
                    turn.StreamRunFinalStatus = "lost";
                    return;
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && IsStreamTransportFailure(ex))
            {
                LogStreamRun($"attach transport failure run={runId} type={ex.GetType().Name}");
                initialTransportError ??= ex as ChatRequestException;
            }
        }
    }

    private async Task FinalizeDecodedOfficialRunStateAsync(
        MolaGptProxyProvider proxy,
        string runId,
        MolaGptStreamDecoder decoder,
        BackgroundStreamTask turn,
        CancellationToken ct)
    {
        var assistant = turn.AssistantMessage;
        var finalStatus = decoder.RunEndStatus ?? turn.StreamRunFinalStatus ?? (turn.IsExplicitStop ? "stopped" : "completed");
        turn.StreamRunFinalStatus = finalStatus;
        turn.ServerStopCursor = decoder.RunEndStopCursor ?? turn.ServerStopCursor;

        if (string.Equals(finalStatus, "completed", StringComparison.Ordinal))
        {
            turn.IsExplicitStop = false;
            assistant.IsStopPending = false;
            assistant.WasStopped = false;
            if (ChatApiErrorHelper.ReadLegacySharedQuota(assistant.FullContent) is { } quotaError)
            {
                assistant.ReplaceContent(string.Empty);
                throw new ChatRequestException(quotaError);
            }
            turn.CompletedSuccessfully = true;
            return;
        }

        if (string.Equals(finalStatus, "stopped", StringComparison.Ordinal))
        {
            assistant.IsStopPending = false;
            assistant.WasStopped = true;
            var serverCursor = turn.ServerStopCursor;
            var needAuthoritativeReplay = serverCursor.HasValue
                && (decoder.ConfirmedCursor > serverCursor.Value || turn.IsExplicitStop);
            if (needAuthoritativeReplay)
            {
                try
                {
                    var full = await proxy.FetchFullStreamLogAsync(runId, includeSeed: false, ct);
                    if (full is { LastPage.NotFound: false } log)
                    {
                        var replayed = await proxy.ReplayRawSseAsync(log.RawSse, stopped: true, runStatus: "stopped", ct);
                        ApplyReplayedDataToMessage(assistant, replayed, turn, isStopped: true);
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && IsStreamTransportFailure(ex))
                {
                    // Keep local content up to stop point if replay fetch fails transiently.
                    assistant.ReplaceContent(MolaGptStreamDecoder.SanitizeStoppedContent(assistant.FullContent));
                }
            }
            else
            {
                assistant.ReplaceContent(MolaGptStreamDecoder.SanitizeStoppedContent(assistant.FullContent));
            }
            return;
        }

        assistant.IsStopPending = false;
        if (string.Equals(finalStatus, "lost", StringComparison.Ordinal))
        {
            if (assistant.RequestError is null)
                assistant.SetRequestError(new ChatRequestError("interrupted", "连接中断，回答没有完成。", Retryable: true));
            return;
        }

        if (string.Equals(finalStatus, "error", StringComparison.Ordinal))
        {
            if (assistant.RequestError is null)
                assistant.SetRequestError(new ChatRequestError("server_error", "请求暂时无法完成，请稍后重试。", Retryable: true));
        }
    }

    private void ApplyReplayedDataToMessage(
        MessageViewModel assistant,
        CompletedStreamData data,
        BackgroundStreamTask turn,
        bool isStopped)
    {
        turn.HasUnsavedChanges = true;
        if (turn.IsContinuation && turn.ContinuePrefix is { } prefix)
        {
            var offsetShift = prefix.Length;
            assistant.ReplaceContent(isStopped
                ? MolaGptStreamDecoder.SanitizeStoppedContent(prefix + data.Text)
                : prefix + data.Text);
            assistant.StopThinking();
            var segs = new List<ThinkingSegmentDelta>();
            var timelineShift = 0;
            if (turn.ContinueBaseThinkingSegments is { Count: > 0 } baseSegs)
            {
                segs.AddRange(baseSegs);
                timelineShift = Math.Max(timelineShift, baseSegs.Max(s => (s.TimelineIndex ?? 0) + 1));
            }
            if (turn.ContinueBaseToolCalls is { Count: > 0 } baseTools)
                timelineShift = Math.Max(timelineShift, baseTools.Max(t => (t.TimelineIndex ?? 0) + 1));
            if (data.Thinking is { Count: > 0 })
            {
                foreach (var s in data.Thinking)
                    segs.Add(new ThinkingSegmentDelta(s.Text, s.ContentOffset + offsetShift, 0, s.TimelineIndex + timelineShift));
            }
            var newThinking = data.Thinking is { Count: > 0 } ? string.Concat(data.Thinking.Select(s => s.Text)) : null;
            assistant.Thinking = string.IsNullOrWhiteSpace(turn.ContinueBaseThinking)
                ? newThinking
                : (string.IsNullOrWhiteSpace(newThinking) ? turn.ContinueBaseThinking : turn.ContinueBaseThinking + "\n\n" + newThinking);
            if (segs.Count > 0) assistant.RestoreThinkingSegments(segs);

            assistant.ToolCalls.Clear();
            if (turn.ContinueBaseToolCalls is { Count: > 0 })
                foreach (var tool in turn.ContinueBaseToolCalls) assistant.ApplyToolDelta(tool);
            if (data.ToolCalls is { Count: > 0 })
                foreach (var tool in data.ToolCalls)
                    assistant.ApplyToolDelta(tool with
                    {
                        ContentOffset = (tool.ContentOffset ?? 0) + offsetShift,
                        TimelineIndex = (tool.TimelineIndex ?? 0) + timelineShift
                    });
        }
        else
        {
            assistant.ReplaceContent(isStopped
                ? MolaGptStreamDecoder.SanitizeStoppedContent(data.Text)
                : data.Text);
            if (data.Thinking is { } thinking)
            {
                assistant.StopThinking();
                assistant.Thinking = thinking.Count == 0 ? null : string.Concat(thinking.Select(segment => segment.Text));
                assistant.RestoreThinkingSegments(thinking
                    .Select(segment => new ThinkingSegmentDelta(segment.Text, segment.ContentOffset,
                        TimelineIndex: segment.TimelineIndex)).ToArray());
            }
            if (data.ToolCalls is { } tools)
            {
                assistant.ToolCalls.Clear();
                foreach (var tool in tools) assistant.ApplyToolDelta(tool);
            }
        }
        if (data.Usage is not null) assistant.Usage = data.Usage;
        if (data.FinishReason is not null) assistant.FinishReason = data.FinishReason;
        if (data.Subagents is not null) assistant.ServerSubagents = data.Subagents;
        if (data.Sources is { Count: > 0 }) assistant.Sources = data.Sources;
        _chat.RefreshServerSubagents();
    }

    private static void SyncConfirmedCursor(BackgroundStreamTask turn, MolaGptStreamDecoder decoder)
    {
        var c = decoder.ConfirmedCursor;
        long prev;
        do
        {
            prev = Volatile.Read(ref turn.ConfirmedCursor);
            if (c <= prev) return;
        }
        while (Interlocked.CompareExchange(ref turn.ConfirmedCursor, c, prev) != prev);
    }

    private async Task RenewOfficialLeaseLoopAsync(
        MolaGptProxyProvider proxy,
        string runId,
        BackgroundStreamTask turn,
        CancellationToken ct)
    {
        if (turn.IsPrivacyMode) return;
        using var timer = new PeriodicTimer(StreamRunPolicy.LeaseRenewInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (!turn.IsDispatched) continue;
                try { await proxy.ClaimStreamRunAsync(runId, release: false, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    LogStreamRun($"lease renew failed run={runId} type={ex.GetType().Name}");
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private void RequestOfficialStop(BackgroundStreamTask turn)
    {
        var runId = turn.SessionId;
        // Before chat POST is dispatched (e.g. during Auto routing), cancel locally without server stop.
        if (!turn.IsDispatched || string.IsNullOrWhiteSpace(runId))
        {
            turn.StreamRunFinalStatus = "stopped";
            if (!string.IsNullOrWhiteSpace(runId)) StreamRunRepo?.Delete(runId);
            turn.Cts.Cancel();
            return;
        }

        if (turn.IsExplicitStop) return;
        turn.IsExplicitStop = true;
        var stopCursor = Volatile.Read(ref turn.ConfirmedCursor);
        turn.StopCursor ??= stopCursor;
        StreamRunRepo?.MarkStopRequested(runId, turn.StopCursor, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        turn.AssistantMessage.IsStopPending = true;

        var proxy = ResolveOfficialProxy();
        if (proxy is null) return;

        var stopCts = CancellationTokenSource.CreateLinkedTokenSource(turn.Cts.Token);
        turn.StopRetryCts = stopCts;
        _ = SendOfficialStopWithRetryAsync(proxy, turn, runId, turn.StopCursor.Value, stopCts.Token);
    }

    private async Task SendOfficialStopWithRetryAsync(
        MolaGptProxyProvider proxy,
        BackgroundStreamTask turn,
        string runId,
        long stopCursor,
        CancellationToken ct)
    {
        for (var attempt = 0; !ct.IsCancellationRequested && turn.IsInFlight; attempt++)
        {
            try
            {
                var resp = await proxy.StopStreamRunAsync(runId, stopCursor, ct);
                if (resp is not null)
                {
                    if (string.Equals(resp.Status, "completed", StringComparison.Ordinal))
                    {
                        turn.IsExplicitStop = false;
                        _chat.PostToUi(() => turn.AssistantMessage.IsStopPending = false);
                        return;
                    }
                    if (resp.Accepted)
                    {
                        turn.ServerStopCursor = resp.StopCursor ?? stopCursor;
                        _chat.PostToUi(() => turn.AssistantMessage.IsStopPending = false);
                        return;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                LogStreamRun($"stop retry failed run={runId} attempt={attempt} type={ex.GetType().Name}");
            }

            try { await Task.Delay(StreamRunPolicy.ExponentialBackoff(attempt), ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task PrepareOfficialFinalizationAsync(
        BackgroundStreamTask turn,
        bool cancelled,
        string? failureMessage)
    {
        var assistant = turn.AssistantMessage;
        var runId = turn.SessionId;
        var finalStatus = turn.StreamRunFinalStatus
            ?? (cancelled || turn.IsExplicitStop || assistant.WasStopped ? "stopped"
                : failureMessage is not null ? "error" : "completed");
        turn.StreamRunFinalStatus = finalStatus;
        assistant.IsStopPending = false;

        if (!turn.IsDispatched || string.IsNullOrWhiteSpace(runId))
        {
            assistant.StreamRunStatus = finalStatus;
            assistant.WasStopped = string.Equals(finalStatus, "stopped", StringComparison.Ordinal);
            return;
        }

        if (!turn.IsPrivacyMode && ResolveOfficialProxy() is { } proxy)
        {
            for (var attempt = 0; attempt < StreamRunPolicy.ClaimMaxAttempts; attempt++)
            {
                StreamClaimResponse? claim = null;
                try { claim = await proxy.ClaimStreamRunAsync(runId, release: false, CancellationToken.None); }
                catch (Exception ex)
                {
                    LogStreamRun($"claim before finalize failed run={runId} type={ex.GetType().Name}");
                    break;
                }

                if (claim is null || claim.NotFound || claim.Granted) break;
                if (claim.Acked)
                {
                    turn.SettledByOtherClient = true;
                    return;
                }
                var waitSec = Math.Clamp(claim.RetryInSeconds, StreamRunPolicy.ClaimRetryMinSeconds, StreamRunPolicy.ClaimRetryMaxSeconds);
                await Task.Delay(TimeSpan.FromSeconds(waitSec));
            }
        }

        assistant.StreamRunStatus = finalStatus;
        assistant.WasStopped = string.Equals(finalStatus, "stopped", StringComparison.Ordinal);
    }

    private async Task CompleteOfficialConversationTurnAsync(
        string conversationId,
        string runId,
        bool isPrivacyMode,
        bool isDispatched)
    {
        var proxy = ResolveOfficialProxy();
        if (isPrivacyMode)
        {
            if (isDispatched && proxy is not null)
                await proxy.AckStreamRunAsync(runId, CancellationToken.None);
            return;
        }

        var cloudConfirmed = false;
        try
        {
            if (ConversationCompletedWithConfirmAsync is not null)
            {
                var (title, confirmed) = await ConversationCompletedWithConfirmAsync(conversationId, runId, CancellationToken.None);
                cloudConfirmed = confirmed;
                if (!string.IsNullOrWhiteSpace(title))
                    _chat.ApplyExternalConversationTitle(conversationId, title);
            }
            else if (ConversationCompletedAsync is not null)
            {
                var title = await ConversationCompletedAsync(conversationId, CancellationToken.None);
                cloudConfirmed = true;
                if (!string.IsNullOrWhiteSpace(title))
                    _chat.ApplyExternalConversationTitle(conversationId, title);
            }
        }
        catch (Exception ex)
        {
            LogStreamRun($"complete turn cloud push failed conv={conversationId} run={runId} type={ex.GetType().Name}");
            cloudConfirmed = false;
        }

        if (cloudConfirmed && isDispatched && proxy is not null)
            await proxy.AckStreamRunAsync(runId, CancellationToken.None);
    }

    private async Task RefreshSettledConversationAsync(string conversationId, string runId)
    {
        try
        {
            if (RefreshConversationRunAsync is not null
                && await RefreshConversationRunAsync(conversationId, runId, true, CancellationToken.None))
            {
                StreamRunRepo?.Delete(runId);
                _chat.PostToUi(() => _ = _chat.ReloadIfDisplayedAsync(conversationId));
            }
        }
        catch (Exception ex)
        {
            LogStreamRun($"refresh settled conv failed conv={conversationId} run={runId} type={ex.GetType().Name}");
        }
    }

    public async Task StopAndDiscardConversationRunAsync(string conversationId)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) return;
        var proxy = ResolveOfficialProxy();
        string? activeRunId = null;
        long? activeCursor = null;

        if (StreamFor(conversationId) is { } live)
        {
            if (live.IsOfficialV2)
            {
                activeRunId = live.SessionId;
                activeCursor = Volatile.Read(ref live.ConfirmedCursor);
                live.StreamRunFinalStatus = "stopped";
                live.SettledByOtherClient = true; // Do not recreate deleted conversation on finalization
            }
            live.Cts.Cancel();
        }

        var cp = StreamRunRepo?.GetLatestByConversation(conversationId);
        activeRunId ??= cp?.RunId;
        activeCursor ??= cp?.StopCursor ?? cp?.Cursor;
        StreamRunRepo?.DeleteByConversation(conversationId);

        if (proxy is not null && !string.IsNullOrWhiteSpace(activeRunId))
        {
            try { await proxy.StopStreamRunAsync(activeRunId, activeCursor, CancellationToken.None); }
            catch (Exception ex)
            {
                LogStreamRun($"discard stop failed run={activeRunId} type={ex.GetType().Name}");
            }
        }
    }

    /// <summary>
    /// Reconciles local checkpoints, offline stop intents, and server-side official v2 runs
    /// (including runs initiated on Web or Mobile). Safe to call on startup, conversation open,
    /// and network recovery.
    /// </summary>
    public async Task ReconcileOfficialRunsAsync(string? focusConversationId = null, CancellationToken ct = default)
    {
        var proxy = ResolveOfficialProxy();
        if (proxy is null) return;
        if (!await _reconcileGate.WaitAsync(0, ct).ConfigureAwait(false)) return;

        var accountGeneration = proxy.AccountSessionGeneration;
        var isPrivacy = _settings is not null && !_settings.TracksEnabled;
        var cloudSyncOn = IsCloudSyncEnabled?.Invoke() ?? false;
        try
        {
            var localRuns = StreamRunRepo?.ListAll() ?? [];
            var localByRunId = localRuns.ToDictionary(r => r.RunId, StringComparer.Ordinal);

            // 1) Retry any persisted offline explicit stop intents immediately.
            foreach (var row in localRuns)
            {
                if (!row.StopRequested || IsRunHandledLive(row.ConversationId, row.RunId)) continue;
                try
                {
                    await proxy.StopStreamRunAsync(row.RunId, row.StopCursor ?? row.Cursor, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    LogStreamRun($"offline stop retry failed run={row.RunId} type={ex.GetType().Name}");
                }
            }

            // 2) Query server runs for the signed-in account.
            IReadOnlyList<ServerStreamRun>? serverRuns;
            try
            {
                serverRuns = await proxy.ListStreamRunsAsync(ct: ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                LogStreamRun($"list stream runs failed type={ex.GetType().Name}");
                return;
            }
            if (serverRuns is null || proxy.AccountSessionGeneration != accountGeneration || ct.IsCancellationRequested) return;

            var seenRunIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var run in serverRuns)
            {
                if (ct.IsCancellationRequested || proxy.AccountSessionGeneration != accountGeneration) return;
                seenRunIds.Add(run.RunId);
                if (string.IsNullOrWhiteSpace(run.ConversationId)) continue;
                var cid = run.ConversationId!;
                if (IsRunHandledLive(cid, run.RunId)) continue;

                var localCp = localByRunId.GetValueOrDefault(run.RunId);
                var convRow = _chat.ConversationRepo?.Get(cid);
                if (convRow is { DeletedAt: not null })
                {
                    // Never resurrect a locally deleted conversation; stop if still running.
                    if (run.Status is "running" or "streaming" or "stopping")
                        _ = proxy.StopStreamRunAsync(run.RunId, run.StopCursor, CancellationToken.None);
                    StreamRunRepo?.Delete(run.RunId);
                    continue;
                }

                if (run.Privacy && localCp is null
                    && _chat.MessageRepo?.FindByStreamRunId(cid, run.RunId) is null)
                    continue;

                var isRunning = run.Status is "running" or "streaming" or "stopping";
                if (isRunning)
                {
                    var localPlaceholder = _chat.MessageRepo?.FindByStreamRunId(cid, run.RunId);
                    var shouldAttach = localCp is not null
                        || localPlaceholder is not null
                        || string.Equals(cid, focusConversationId, StringComparison.Ordinal)
                        || (cloudSyncOn && !isPrivacy && run.HasSeed);
                    if (!shouldAttach) continue;

                    await AttachRecoveredOfficialRunAsync(proxy, run, localPlaceholder, localCp, ct).ConfigureAwait(false);
                }
                else
                {
                    await SettleFinishedServerRunAsync(proxy, run, localCp, cloudSyncOn, isPrivacy, ct).ConfigureAwait(false);
                }
            }

            // 3) Check local checkpoints that are no longer listed on the server.
            foreach (var row in localRuns)
            {
                if (ct.IsCancellationRequested || proxy.AccountSessionGeneration != accountGeneration) return;
                if (seenRunIds.Contains(row.RunId) || IsRunHandledLive(row.ConversationId, row.RunId)) continue;

                var log = await proxy.FetchStreamLogAsync(row.RunId, 0, includeSeed: false, ct).ConfigureAwait(false);
                if (log is null) continue; // Network issue — retry later.
                if (log.NotFound)
                {
                    var fallbackStatus = row.StopRequested ? "stopped" : "lost";
                    var fallbackData = new CompletedStreamData(
                        row.Content,
                        Sources: null,
                        Error: row.StopRequested ? null : new ChatRequestError("interrupted", "连接中断，回答没有完成。", Retryable: true),
                        FinishReason: row.StopRequested ? "stopped" : null);
                    var updated = _chat.ApplyRecoveredRunToStorage(
                        row.ConversationId,
                        row.RunId,
                        fallbackData,
                        fallbackStatus,
                        row.ModelId,
                        row.ModelLabel,
                        row.ContinuePrefix,
                        isRegen: row.Kind is "retry" or "continue",
                        isContinue: row.Kind == "continue",
                        startedAtMs: row.StartedAt,
                        targetMessageId: row.MessageId);
                    StreamRunRepo?.Delete(row.RunId);
                    if (updated)
                    {
                        if (cloudSyncOn && !isPrivacy)
                            _ = CompleteOfficialConversationTurnAsync(row.ConversationId, row.RunId, isPrivacyMode: false, isDispatched: false);
                        _chat.PostToUi(() => _ = _chat.ReloadIfDisplayedAsync(row.ConversationId));
                    }
                    continue;
                }

                if (log.Status is "completed" or "stopped" or "error" or "lost")
                {
                    var synthetic = new ServerStreamRun(
                        row.RunId, row.ConversationId, log.Status, log.EndReason,
                        row.StopRequested, log.StopCursor, false,
                        row.StartedAt / 1000, row.UpdatedAt / 1000, null, log.Size,
                        row.ModelId, Acked: false, Protocol: 2, Privacy: isPrivacy, ClaimMine: true, ClaimFree: true);
                    await SettleFinishedServerRunAsync(proxy, synthetic, row, cloudSyncOn, isPrivacy, ct).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _reconcileGate.Release();
            NotifyTurnEligibilityChanged();
        }
    }

    private bool IsRunHandledLive(string conversationId, string runId)
    {
        if (_activeRecoveredRuns.ContainsKey(runId)) return true;
        if (StreamFor(conversationId) is { SessionId: var sid } && string.Equals(sid, runId, StringComparison.Ordinal))
            return true;
        return false;
    }

    private async Task<MessageRow?> EnsurePlaceholderRowForRunAsync(
        MolaGptProxyProvider proxy,
        ServerStreamRun run,
        JsonObject? preloadedSeed,
        CancellationToken ct)
    {
        var cid = run.ConversationId!;
        var existing = _chat.MessageRepo?.FindByStreamRunId(cid, run.RunId);
        if (existing is not null) return existing;

        if (!run.Privacy && RefreshConversationRunAsync is not null)
        {
            await RefreshConversationRunAsync(cid, run.RunId, false, ct).ConfigureAwait(false);
            existing = _chat.MessageRepo?.FindByStreamRunId(cid, run.RunId);
            if (existing is not null) return existing;
        }

        if (!run.Privacy && (preloadedSeed is not null || run.HasSeed))
        {
            var seed = preloadedSeed ?? await proxy.FetchStreamSeedAsync(run.RunId, ct).ConfigureAwait(false);
            if (seed is not null)
            {
                var created = _chat.MaterializeRunSeedToStorage(cid, run.RunId, seed, run.Model, run.StartedAt);
                if (created is not null && ReloadConversationListAsync is not null)
                    _chat.PostToUi(() => _ = ReloadConversationListAsync());
                return created;
            }
        }

        return null;
    }

    private async Task SettleFinishedServerRunAsync(
        MolaGptProxyProvider proxy,
        ServerStreamRun run,
        StreamRunRow? localCp,
        bool cloudSyncOn,
        bool isPrivacy,
        CancellationToken ct)
    {
        var cid = run.ConversationId!;
        var localPlaceholder = _chat.MessageRepo?.FindByStreamRunId(cid, run.RunId);
        var localHasStreaming = localCp is not null
            || (localPlaceholder?.Meta?.Contains("\"status\":\"streaming\"", StringComparison.Ordinal) ?? false);

        if (run.Acked)
        {
            if (!localHasStreaming) return;
            if (!run.Privacy && cloudSyncOn)
                await RefreshSettledConversationAsync(cid, run.RunId).ConfigureAwait(false);
            return;
        }

        if (run.Protocol < 2) return;
        if (!run.ClaimMine && !run.ClaimFree) return;
        if (!localHasStreaming && !run.HasSeed && (!cloudSyncOn || isPrivacy)) return;

        _reconcilingConversations[cid] = 1;
        NotifyTurnEligibilityChanged();
        try
        {
            if (!run.Privacy)
            {
                var claim = await proxy.ClaimStreamRunAsync(run.RunId, release: false, ct).ConfigureAwait(false);
                if (claim is null) return;
                if (claim.Acked)
                {
                    if (cloudSyncOn)
                        await RefreshSettledConversationAsync(cid, run.RunId).ConfigureAwait(false);
                    return;
                }
                if (!claim.Granted && !claim.NotFound) return;
            }

            var full = await proxy.FetchFullStreamLogAsync(run.RunId, includeSeed: true, ct).ConfigureAwait(false);
            if (full is null || full.Value.LastPage.NotFound) return;
            var (rawSse, logPage) = full.Value;

            var targetRow = await EnsurePlaceholderRowForRunAsync(proxy, run, logPage.Seed, ct).ConfigureAwait(false);
            if (targetRow is null) return;

            var isStopped = string.Equals(run.Status, "stopped", StringComparison.Ordinal);
            var replayed = await proxy.ReplayRawSseAsync(rawSse, stopped: isStopped, runStatus: run.Status, ct).ConfigureAwait(false);

            var seedKind = logPage.Seed?["kind"]?.GetValue<string>() ?? localCp?.Kind ?? "turn";
            var isContinue = string.Equals(seedKind, "continue", StringComparison.Ordinal);
            var isRegen = isContinue || string.Equals(seedKind, "retry", StringComparison.Ordinal);
            var continuePrefix = localCp?.ContinuePrefix ?? logPage.Seed?["continue_prefix"]?.GetValue<string>();
            var modelId = localCp?.ModelId ?? logPage.Seed?["model"]?.GetValue<string>() ?? run.Model;
            var modelLabel = localCp?.ModelLabel ?? logPage.Seed?["model_label"]?.GetValue<string>() ?? modelId;

            var applied = _chat.ApplyRecoveredRunToStorage(
                cid,
                run.RunId,
                replayed,
                run.Status,
                modelId,
                modelLabel,
                continuePrefix,
                isRegen,
                isContinue,
                run.StartedAt > 0 ? run.StartedAt * 1000L : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                targetMessageId: targetRow.Id);
            StreamRunRepo?.Delete(run.RunId);
            if (!applied) return;

            if (run.Privacy || !cloudSyncOn)
            {
                await proxy.AckStreamRunAsync(run.RunId, ct).ConfigureAwait(false);
            }
            else if (ConversationCompletedWithConfirmAsync is not null)
            {
                var (title, confirmed) = await ConversationCompletedWithConfirmAsync(cid, run.RunId, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(title))
                    _chat.PostToUi(() => _chat.ApplyExternalConversationTitle(cid, title));
                if (confirmed)
                    await proxy.AckStreamRunAsync(run.RunId, ct).ConfigureAwait(false);
            }

            if (ReloadConversationListAsync is not null)
                _chat.PostToUi(() => _ = ReloadConversationListAsync());
            _chat.PostToUi(() => _ = _chat.ReloadIfDisplayedAsync(cid));
        }
        finally
        {
            _reconcilingConversations.TryRemove(cid, out _);
            NotifyTurnEligibilityChanged();
        }
    }

    private async Task AttachRecoveredOfficialRunAsync(
        MolaGptProxyProvider proxy,
        ServerStreamRun run,
        MessageRow? existingPlaceholder,
        StreamRunRow? localCp,
        CancellationToken ct)
    {
        var cid = run.ConversationId!;
        if (!_activeRecoveredRuns.TryAdd(run.RunId, 1)) return;

        try
        {
            var placeholderRow = existingPlaceholder
                ?? await EnsurePlaceholderRowForRunAsync(proxy, run, preloadedSeed: null, ct).ConfigureAwait(false);
            if (placeholderRow is null)
            {
                _activeRecoveredRuns.TryRemove(run.RunId, out _);
                return;
            }

            var conv = _chat.ConversationRepo?.Get(cid);
            var isContinue = localCp?.Kind == "continue"
                || (placeholderRow.Meta?.Contains("\"continue\":true", StringComparison.Ordinal) ?? false);
            var isRegen = isContinue || localCp?.Kind == "retry"
                || (placeholderRow.Meta?.Contains("\"regen\":true", StringComparison.Ordinal) ?? false);
            var modelId = localCp?.ModelId ?? run.Model ?? conv?.ModelId;
            var modelLabel = localCp?.ModelLabel ?? modelId;
            var startedMs = run.StartedAt > 0 ? run.StartedAt * 1000L : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            var continuePrefix = isContinue ? (localCp?.ContinuePrefix ?? placeholderRow.Content) : null;
            var started = false;
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            _chat.PostToUi(() =>
            {
                try
                {
                    if (StreamFor(cid) is not null)
                    {
                        tcs.TrySetResult(false);
                        return;
                    }

                    MessageViewModel assistant;
                    var isCurrentConv = string.Equals(_chat.ConversationId, cid, StringComparison.Ordinal);
                    if (isCurrentConv && _chat.FindMessageByRunId(run.RunId) is { } liveMsg)
                    {
                        assistant = liveMsg;
                    }
                    else
                    {
                        assistant = new MessageViewModel(ChatMessage.RoleAssistant,
                            isContinue ? (continuePrefix ?? string.Empty) : string.Empty,
                            DateTimeOffset.FromUnixTimeMilliseconds(placeholderRow.CreatedAt))
                        {
                            MessageId = placeholderRow.Id,
                            ParentMessageId = placeholderRow.ParentId,
                            ModelLabel = modelLabel,
                            ProviderLabel = proxy.DisplayName,
                            StreamRunId = run.RunId,
                            StreamRunStatus = "streaming",
                            StreamRunStartedAt = startedMs,
                            StreamRunIsRegen = isRegen,
                            StreamRunIsContinue = isContinue,
                            StreamRunModelId = modelId,
                            StreamRunModelLabel = modelLabel
                        };
                    }

                    // Capture pre-continue state when continuing so authoritative stop_cursor replay preserves it.
                    string? baseThinking = null;
                    IReadOnlyList<ThinkingSegmentDelta>? baseSegments = null;
                    IReadOnlyList<ToolCallDelta>? baseTools = null;
                    if (isContinue)
                    {
                        var baseAttempt = assistant.CaptureRetryAttempt(includePendingThinking: true);
                        baseThinking = baseAttempt.Thinking;
                        baseSegments = baseAttempt.ThinkingSegments;
                        baseTools = baseAttempt.ToolCalls;
                        assistant.ReplaceContent(continuePrefix ?? string.Empty);
                    }
                    else
                    {
                        assistant.ReplaceContent(string.Empty);
                        assistant.Thinking = null;
                        assistant.ThinkingSegments.Clear();
                        assistant.ToolCalls.Clear();
                    }

                    // Always replay from cursor 0 into a clean bubble (preserving continue prefix) so
                    // there is never any gap between checkpoint and server SSE stream.
                    var decoder = new MolaGptStreamDecoder();
                    assistant.IsStreaming = true;
                    assistant.WasStopped = false;
                    assistant.IsStopPending = localCp?.StopRequested == true;
                    if (!assistant.IsStopPending) assistant.StartPending(routes: false);

                    var turn = new BackgroundStreamTask
                    {
                        ConversationId = cid,
                        ConversationTitle = conv?.Title ?? "新对话",
                        ModelLabel = modelLabel,
                        ModelId = modelId,
                        ProviderId = MolaGptProviderIds.Proxy,
                        ProviderKind = ProviderKind.MolaGptProxy,
                        AssistantMessage = assistant,
                        Cts = new CancellationTokenSource(),
                        SessionId = run.RunId,
                        IsOfficialV2 = true,
                        IsPrivacyMode = run.Privacy,
                        RunKind = isContinue ? "continue" : (isRegen ? "retry" : "turn"),
                        StartedAtMs = startedMs,
                        IsDispatched = true,
                        IsExplicitStop = localCp?.StopRequested == true,
                        StopCursor = localCp?.StopCursor,
                        IsRegeneration = isRegen,
                        IsContinuation = isContinue,
                        ContinuePrefix = continuePrefix,
                        ContinueBaseThinking = baseThinking,
                        ContinueBaseThinkingSegments = baseSegments,
                        ContinueBaseToolCalls = baseTools
                    };

                    if (isCurrentConv)
                    {
                        _chat.AttachTransientMessage(assistant);
                        AttachTurn(turn);
                    }
                    else if (_backgroundStreams is not null)
                    {
                        turn.IsDetached = true;
                        _backgroundStreams.Register(turn);
                    }

                    // Start on UI thread so all awaits in the attach/finalization loop resume on UI SynchronizationContext.
                    _ = RunRecoveredOfficialAttachTaskAsync(proxy, run.RunId, decoder, turn);
                    tcs.TrySetResult(true);
                }
                catch (Exception ex)
                {
                    LogStreamRun($"attach recovered UI init failed run={run.RunId} type={ex.GetType().Name}");
                    tcs.TrySetResult(false);
                }
            });

            started = await tcs.Task.ConfigureAwait(false);
            if (!started)
                _activeRecoveredRuns.TryRemove(run.RunId, out _);
        }
        catch (Exception ex)
        {
            LogStreamRun($"attach recovered failed run={run.RunId} type={ex.GetType().Name}");
            _activeRecoveredRuns.TryRemove(run.RunId, out _);
        }
    }

    private async Task RunRecoveredOfficialAttachTaskAsync(
        MolaGptProxyProvider proxy,
        string runId,
        MolaGptStreamDecoder decoder,
        BackgroundStreamTask turn)
    {
        using var lease = _activity.Acquire("chat-turn-recover");
        var accountGeneration = proxy.AccountSessionGeneration;
        var ct = turn.Cts.Token;
        using var bgCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var checkpointTask = SaveStreamProgressAsync(turn, bgCts.Token);
        var leaseTask = RenewOfficialLeaseLoopAsync(proxy, runId, turn, bgCts.Token);

        var wasCancelled = false;
        string? failureMessage = null;
        try
        {
            BindQuestions(decoder, proxy, turn, runId, accountGeneration, ct);
            turn.IsReadingStream = true;
            await DrainOfficialAttachUntilEndAsync(proxy, runId, decoder, turn, accountGeneration, initialTransportError: null, ct);
            ct.ThrowIfCancellationRequested();
            await FinalizeDecodedOfficialRunStateAsync(proxy, runId, decoder, turn, ct);
        }
        catch (OperationCanceledException)
        {
            wasCancelled = true;
            turn.AssistantMessage.WasStopped = true;
        }
        catch (Exception ex)
        {
            failureMessage = ex.Message;
            ClassifyActionableError(turn.AssistantMessage, ex);
        }
        finally
        {
            turn.IsReadingStream = false;
            UserQuestions.SetChatQuestion(turn.ConversationId, runId, null);
            bgCts.Cancel();
            try { await checkpointTask; } catch (OperationCanceledException) { }
            try { await leaseTask; } catch (OperationCanceledException) { }
            _activeRecoveredRuns.TryRemove(runId, out _);
            await CompleteStreamContextAsync(turn, publishNotification: !wasCancelled, failureMessage, wasCancelled);
        }
    }
}
