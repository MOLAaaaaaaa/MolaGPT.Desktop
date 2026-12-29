using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MolaGPT.Core.Chat.Attachments;
using MolaGPT.Core.Chat.LocalTools;
using MolaGPT.Core.Chat.Providers;
using MolaGPT.Core.Chat.Tools;
using MolaGPT.Core.Chat.Tools.ComputerUse;
using MolaGPT.Core.Chat.Tools.PythonExecution;
using MolaGPT.Core.Models;

namespace MolaGPT.Core.Chat.Agents.Pi;

/// <summary>
/// The chat engine for <b>Work</b> and every BYOK provider — there is no second
/// one. Pi owns the agent loop, context compaction and retry; MolaGPT keeps the
/// billing endpoint (account quota / BYOK), the sandboxed tools and the approval
/// flow. The LLM stream comes back over JSONL RPC and is translated to
/// <see cref="ChatChunk"/> so the chat UI consumes it unchanged.
///
/// This type is thin on purpose: it shapes one turn and hands it to
/// <see cref="PiRuntime"/>, which owns the processes. Only <c>molagpt-proxy</c>
/// (Chat mode) bypasses it, because Chat has no agent loop to run.
/// </summary>
public sealed class PiWorkProvider : IAgentRunProvider, IStatefulHistoryProvider, IOneShotTarget, IAsyncDisposable
{
    /// <summary>Provider id the sidecar extension registers (must match the value
    /// passed on the <c>pi --provider</c> flag and to <c>set_model</c>).</summary>
    public const string SidecarProviderId = "molagpt-work";

    private PiWorkProviderConfig _config;
    private readonly IChatToolHost _toolHost;
    private readonly HttpClient _http;
    private readonly HttpClient _toolHttp;
    private readonly PiRuntime _runtime;
    private readonly Action<string>? _log;

    /// <summary>How long to keep retrying the transcript rewrite while the sidecar
    /// we just evicted still holds the file open.</summary>
    private const int FileRetryLimit = 5;
    private static readonly TimeSpan FileRetryDelay = TimeSpan.FromMilliseconds(120);

    /// <summary>A turn in flight, and whether Pi has already declared it settled —
    /// past that point nothing queued into it would ever be delivered.</summary>
    private sealed class ActiveTurn(PiSidecarSession session)
    {
        public PiSidecarSession Session { get; } = session;
        public volatile bool Settled;
        public bool SeenPrompt;
    }

    /// <summary>Turns currently streaming, by conversation key, so a message typed
    /// mid-turn reaches the process that is running it.</summary>
    private readonly ConcurrentDictionary<string, ActiveTurn> _activeTurns = new(StringComparer.Ordinal);

    public PiWorkProvider(
        PiWorkProviderConfig config,
        IChatToolHost toolHost,
        HttpClient http,
        HttpClient toolHttp,
        PiRuntime runtime,
        Action<string>? log = null)
    {
        _config = config;
        _toolHost = toolHost;
        _http = http;
        _toolHttp = toolHttp;
        _runtime = runtime;
        _log = log;
    }

    public string Id => _config.ProviderId;
    public const string ResumePrompt = "从暂停处继续任务。使用现有工具结果和工作成果，不要重复已完成的操作。";
    public string DisplayName => _config.DisplayName;
    public ProviderKind Kind => ProviderKind.MolaGptLocalTools;
    public IReadOnlyList<ProviderModel> Models => _config.Models;

    /// <summary>Start this provider's shared Pi process without sending a model
    /// request. The first real turn reuses the same startup.</summary>
    public Task PrewarmAsync(CancellationToken ct = default) =>
        _runtime.PrewarmAsync(_config.Spec, ct);

    public bool TryUpdateConfig(PiWorkProviderConfig config)
    {
        if (_config.Spec.Key != config.Spec.Key) return false;
        _config = config;
        return true;
    }

    public bool SharesSidecarSpec(PiWorkProvider other) => _config.Spec.Key == other._config.Spec.Key;

    public async IAsyncEnumerable<ChatChunk> StreamChatAsync(
        ChatRequest request,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var latestUser = LatestUserMessage(request.Messages);
        var userText = latestUser?.AsText() ?? string.Empty;
        var images = ExtractImages(latestUser);
        var files = ExtractFiles(latestUser);
        if (string.IsNullOrWhiteSpace(userText) && images.Count == 0 && files.Count == 0) yield break;

        var options = LocalToolOptions.FromExtraBody(request.ExtraBody);
        if (request.Dispatch?.Automated == true)
            options = options with { Browser = null, ComputerUse = null, Memory = false, MemoryRecall = false, Subagents = false };
        var activeModel = Models.FirstOrDefault(m => m.Id.Equals(request.ModelId, StringComparison.OrdinalIgnoreCase));
        var modelSupportsVision = activeModel?.SupportsVision ?? false;

        var creds = _config.ResolveCreds(request);
        BuiltinSearchVendor? builtinVendor = null;
        var builtinWebFetch = false;
        if (options.Network
            && _config.BuiltinSearch
            && (string.IsNullOrWhiteSpace(options.SearchProvider)
                || BuiltinWebSearch.IsBuiltinProviderId(options.SearchProvider))
            && activeModel?.SupportsBuiltinSearch == true
            && BuiltinWebSearch.DetectVendor(creds.Endpoint) is { } detectedVendor
            && BuiltinWebSearch.CanUseWireApi(detectedVendor, creds.Api, creds.Model))
        {
            builtinVendor = detectedVendor;
            if (BuiltinWebSearch.ForcesThinking(detectedVendor, creds.Model) && request.UseThinking != true)
            {
                request = request with
                {
                    UseThinking = true,
                    ReasoningEffort = string.IsNullOrWhiteSpace(request.ReasoningEffort)
                        ? "high"
                        : request.ReasoningEffort
                };
            }

            builtinWebFetch = options.WebPage;
            var replacesLocalFetch = builtinWebFetch
                && BuiltinWebSearch.ReplacesLocalWebFetch(detectedVendor, creds.Api, creds.Model, request.UseThinking == true);
            options = options with
            {
                SearchProvider = BuiltinWebSearch.ProviderId(detectedVendor),
                WebPage = replacesLocalFetch ? false : options.WebPage
            };

            var adjusted = BuiltinWebSearch.AdjustEndpoint(detectedVendor, creds.Endpoint, creds.Api);
            if (!string.Equals(adjusted, creds.Endpoint, StringComparison.Ordinal))
            {
                _log?.Invoke($"[builtin-search] 端点改用 {adjusted}");
                creds = creds with { Endpoint = adjusted };
            }
        }
        else if (BuiltinWebSearch.IsBuiltinProviderId(options.SearchProvider))
        {
            options = options with { SearchProvider = "duckduckgo" };
        }

        // Pi launches with --no-builtin-tools, so its only file access is the
        // bridged MolaGPT tool set. read_file / execute_python_code both resolve
        // relative paths against this conversation's workspace — the same folder
        // the composer copied the attachments into — so the `path` values in this
        // section are directly usable by the agent. In a project the tools start in
        // the user's folder instead, and the paths are given in full.
        //
        // Built from the whole attachment list, not just `files`: an image the
        // model is looking at through a content part still needs its workspace
        // name stated here, or analyze_image has nothing to be pointed at.
        var fileSection = AttachedFilePrompt.Build(
            latestUser?.Attachments ?? (IReadOnlyList<Attachment>)Array.Empty<Attachment>(),
            AttachmentPromptOptions.From(options, modelSupportsTools: true)
                with
                {
                    ModelSeesImages = modelSupportsVision,
                    AttachmentRoot = options.ProjectRoot is null
                        ? null
                        : PythonExecutionTool.GetSessionDirectory(request.ConversationId)
                });
        if (!string.IsNullOrWhiteSpace(fileSection))
        {
            userText = string.IsNullOrWhiteSpace(userText)
                ? fileSection!
                : userText.TrimEnd() + "\n\n" + fileSection;
        }

        // LocalHttpClient must be supplied: ChatToolHost refuses search_web /
        // web_fetch / read_file / glob_files / grep_files without it.
        using var desktopTurn = options.ComputerUse?.Enabled == true
            ? new ComputerUseTurn(request.ConversationId, ct) : null;
        var toolContext = new ChatToolContext(request, Id, request.ModelId, modelSupportsVision, Models, _toolHttp,
            DesktopTurn: desktopTurn);

        // MolaGPT's live tool set for this turn, in the same order the direct
        // provider sends it. The sidecar registers exactly these, so names and
        // schemas can never drift from what ChatToolHost dispatches on.
        var localDefs = LocalToolRegistry.BuildOpenAiToolDefinitions(options);
        var hostDefs = await _toolHost.BuildToolDefinitionsAsync(toolContext, options, ct).ConfigureAwait(false);
        var hints = await _toolHost.DescribeAgentToolsAsync(options, ct).ConfigureAwait(false);
        var toolCatalogJson = BuildToolCatalog(localDefs.Concat(hostDefs), hints);

        // Reasoning is asked for twice, on purpose, because neither half covers the
        // other:
        //
        //  · Pi's thinking level is what its own loop reads, and the only way to
        //    reach a nested config like Google's generationConfig.thinkingConfig —
        //    a merged body only ever lands top-level keys.
        //  · The body merge carries the dialect the user picked per model
        //    (ThinkingParamKind). Pi cannot infer that: the shim hides the real
        //    endpoint from its compatibility detection, so it would fall back to
        //    plain reasoning_effort and a model configured for Qwen's
        //    enable_thinking + budget would quietly stop honouring the setting.
        var geminiThinking = ResolveGeminiThinking(activeModel, creds);
        var thinkingLevel = ResolveThinkingLevel(request, creds.Api, geminiThinking);
        if (geminiThinking is null && ThinkingParams.Owns(creds.Api))
            creds = creds with { ExtraBody = MergeThinking(creds.ExtraBody, request, creds, activeModel?.ThinkingConfig) };

        if (builtinVendor is { } activeBuiltin)
        {
            creds = creds with
            {
                AdaptBody = BuiltinWebSearch.Wrap(
                    activeBuiltin,
                    creds.Api,
                    creds.Model,
                    creds.AdaptBody,
                    enableWebFetch: builtinWebFetch,
                    useThinking: request.UseThinking == true)
            };
        }

        if (request.HistorySeed is { } history)
            await WriteHistoryAsync(request.ConversationId, history, creds, ct).ConfigureAwait(false);

        // Personas and per-model prompts arrive as system messages. Pi substitutes
        // its own coding-assistant prompt when nobody says otherwise, so failing to
        // forward these would quietly discard whatever the user selected.
        var systemPrompt = ExtractSystemPrompt(request.Messages);
        var collaboration = request.Dispatch?.CollaborationSkillPath;
        if (request.Dispatch is { Child: false, Plan: false } && !request.IsSubagent)
        {
            systemPrompt += "\n\n跨引擎协作先用 list_agents 查看可用引擎，再用 delegate_task 直接委派给用户指定的执行方（Claude Code 用 claude，Codex 用 codex），不要经由其他引擎转派。需要补充要求时用 send_message。"
                + (request.Dispatch.CrossReviewEnabled && options.FileTools
                    ? "交叉评审前先用 read_file 读取已启用的 cross-review 技能。" : "")
                + "自动回报时不要轮询，结束本轮等待通知。收到回报后用 read_conversation 传 task_id 和 detail=true 核实依据，只汇总一次。";
        }
        else if (request.Dispatch is { Child: true })
            systemPrompt += "\n\n你是接收委派的工作对话，不能继续委派。只完成自己的任务。确需协调时用 send_message 联系主对话，最终回复作为交付结果。";
        if (builtinVendor is { } hintVendor
            && BuiltinWebSearch.BuildSystemHint(hintVendor, creds.Api, creds.Model, builtinWebFetch) is { Length: > 0 } builtinHint)
        {
            systemPrompt = systemPrompt + "\n\n" + builtinHint;
        }

        // The tool set is deliberately NOT part of the sidecar's identity: the
        // extension re-reads this catalogue every turn (before_agent_start) and
        // reconciles Pi's tools in place, so toggling 联网搜索 / 视觉 / MCP costs a
        // catalogue fetch rather than a respawn.
        string? promptError = null;
        RolePromptTrace? promptTrace = null;

        // Search hits become citable here rather than inside the tool: numbering
        // has to run across every search in the turn, and the tool only ever sees
        // one call. The model gets the numbers and the rule; the transcript gets
        // the same list as a ChatChunk below.
        var citations = new SearchCitations();

        var skills = !options.IsSubagent && !request.IsSubagent
            && (options.BrowserSkillPath is not null || options.ComputerUseSkillPath is not null || collaboration is not null)
            ? new PiToolSkills(options, collaboration) : null;
        var serverSources = builtinVendor is null ? null : new ServerSearchSources(options);
        async Task<ToolExecutionResult> ExecuteToolRichAsync(string name, string argsJson, CancellationToken toolCt, Action<string>? report = null)
        {
            using var call = CancellationTokenSource.CreateLinkedTokenSource(toolCt, ct);
            Task<ToolExecutionResult> Execute() => _toolHost.ExecuteRichAsync(
                name, argsJson, toolContext with { ReportActivity = report }, options, call.Token);
            var result = await (skills is null ? Execute() : skills.InvokeAsync(name, argsJson, Execute, call.Token))
                .ConfigureAwait(false);
            return string.Equals(name, "search_web", StringComparison.Ordinal)
                ? result with { Output = citations.Number(result.Output) }
                : result;
        }

        async Task<string> ExecuteToolAsync(string name, string argsJson, CancellationToken toolCt, Action<string>? report = null) =>
            (await ExecuteToolRichAsync(name, argsJson, toolCt, report).ConfigureAwait(false)).Output;

        var binding = new PiWorkToolBridge.TurnBinding(
            (name, argsJson, toolCt) => ExecuteToolAsync(name, argsJson, toolCt),
            () => toolCatalogJson,
            () => systemPrompt,
            request.RolePrompt,
            message => Volatile.Write(ref promptError, message),
            (name, argsJson, report, toolCt) => ExecuteToolAsync(name, argsJson, toolCt, report),
            (name, argsJson, report, toolCt) => ExecuteToolRichAsync(name, argsJson, toolCt, report));

        Action<string>? preparedHook = request.RolePrompt is null
            ? null
            : body => Interlocked.Exchange(ref promptTrace, RolePromptTrace.Read(creds.Api, body));
        if (skills is not null) preparedHook += skills.BeginBatch;
        if (serverSources is not null && builtinVendor is { } loggedVendor)
        {
            var roleHook = preparedHook;
            preparedHook = body =>
            {
                roleHook?.Invoke(body);
                _log?.Invoke(
                    $"[builtin-search] vendor={loggedVendor} api={creds.Api} tools={DescribeWireTools(body)}");
            };
        }

        var accountProvider = MolaGptProviderIds.IsMolaGptAccount(Id);
        ChatRequestError? workError = null;
        ChatRequestError? upstreamError = null;
        var target = new PiWorkLlmShim.ForwardTarget(
            _http,
            creds.Endpoint,
            creds.TokenProvider,
            creds.OnUnauthorized,
            creds.Headers,
            creds.ExtraBody,
            creds.Auth,
            creds.DropBodyKeys ?? PiEndpointQuirks.DropBodyKeysFor(creds.Endpoint),
            creds.PathMode,
            new PiWorkLlmShim.GenerationOptions(
                creds.Api, request.Temperature, request.TopP, request.MaxTokens, request.ReasoningEffort, request.UseThinking),
            preparedHook,
            creds.AdaptBody,
            creds.ResponseReceived,
            ModelId: creds.Model,
            RelayTap: serverSources is null ? null : serverSources.Feed,
            TurnCancellation: ct,
            WorkStatus: request.WorkStatus,
            ReportError: value =>
            {
                if (!accountProvider)
                    Interlocked.Exchange(ref upstreamError, value);
                else if (value is not null)
                    Interlocked.CompareExchange(ref workError, value, null);
            },
            ReadWorkError: () => Volatile.Read(ref workError),
            GeminiThinking: geminiThinking,
            ProviderId: Id);

        var turnKey = request.ConversationId ?? PiRuntime.DraftKey;
        if (request.WorkResumeEntryId is { } entryId
            && PiSessionRecovery.LastEntryId(PiRuntime.ResolveSessionPath(_config.Spec.SessionRoot, turnKey)) != entryId)
        {
            throw new ChatRequestException(new ChatRequestError("work_checkpoint_changed", "任务记录已变化，无法从暂停处继续。"));
        }

        // Waits when every slot is busy, which is the point: three turns really are
        // in flight and a fourth process costs more than the wait.
        await using var lease = await _runtime.AcquireAsync(
            _config.Spec,
            turnKey,
            target,
            binding,
            ct,
            request.IsSubagent).ConfigureAwait(false);

        // A cold sidecar costs a Node boot (~2.7s measured) before the model is even
        // asked anything. Saying so beats a generic "等待模型回答" that makes the wait
        // look like the model being slow.
        if (!lease.WasWarm)
        {
            yield return new ChatChunk(Pending: new PendingStatusDelta(
                "启动 Agent 运行时", "正在拉起本地 Agent 运行时"));
        }

        string? errorMessage = null;
        string? finalStopReason = null;
        var pendingArgs = new Dictionary<string, string>(StringComparer.Ordinal);
        var preview = new ToolPreviewTracker();
        var generationSpeed = new GenerationSpeedTracker();

        if (!string.Equals(creds.Model, request.ModelId, StringComparison.OrdinalIgnoreCase))
            activeModel = Models.FirstOrDefault(m => m.Id.Equals(creds.Model, StringComparison.OrdinalIgnoreCase));

        // The same window Pi was catalogued with, so the gauge is measured against
        // the very number its auto-compaction is thresholded on.
        var contextWindow = ModelContextWindows.ResolveOrDefault(creds.Model, activeModel?.ContextWindow);

        // Pi always reports a cost, but it is only meaningful when it was given
        // rates to work with. Deciding here — from our own price record rather
        // than from whether the number came back as 0 — is what keeps "no price
        // on file" distinct from "this turn happened to cost nothing".
        var priced = activeModel?.Pricing is not null;

        var hadTools = false;
        var turn = new ActiveTurn(lease.Session);
        _activeTurns[turnKey] = turn;
        try
        {
            await foreach (var line in lease.Session
                               .SendTurnAsync(creds.Model, thinkingLevel, userText, images, ct,
                                   autoRetry: !accountProvider)
                               .ConfigureAwait(false))
            {
                if (Volatile.Read(ref promptError) is { } roleError) throw new InvalidOperationException(roleError);
                if (Interlocked.Exchange(ref promptTrace, null) is { } trace) yield return new ChatChunk(PromptTrace: trace);
                if (serverSources is not null && serverSources.TryTakeTools(out var serverTools))
                {
                    foreach (var tool in serverTools)
                        yield return new ChatChunk(Tool: tool);
                }
                var chunk = MapLine(
                    line,
                    options,
                    pendingArgs,
                    preview,
                    generationSpeed,
                    contextWindow,
                    priced,
                    turn,
                    ref errorMessage,
                    ref finalStopReason);
                hadTools |= chunk?.Tool is not null;
                if (skills is not null && chunk?.Tool is { } toolDelta)
                {
                    if (toolDelta.Status is "completed" or "failed")
                    {
                        foreach (var projected in PiToolSkills.Project(toolDelta, options))
                            yield return chunk with { Tool = projected };
                    }
                    else if (!skills.HoldPreview(toolDelta))
                        yield return chunk;
                }
                else if (chunk is not null && (chunk.FinishReason is null || Volatile.Read(ref workError) is null))
                    yield return chunk;
                if (serverSources is not null && serverSources.TryTakeTools(out var postTools))
                {
                    foreach (var tool in postTools)
                        yield return new ChatChunk(Tool: tool);
                }
                // Tool results come back on the bridge thread, so the sources show up
                // between lines rather than on one; polling here is what puts them on
                // the message while the answer is still being written.
                if (citations.TryTakeUpdate(out var found)) yield return new ChatChunk(Sources: found);
                if (serverSources is not null && serverSources.TryTake(out var serverFound))
                    yield return new ChatChunk(Sources: serverFound);
            }
        }
        finally
        {
            turn.Settled = true;
            _activeTurns.TryRemove(KeyValuePair.Create(turnKey, turn));
            var observationRoot = !string.IsNullOrWhiteSpace(options.WorkspaceRoot)
                ? options.WorkspaceRoot
                : !string.IsNullOrWhiteSpace(request.ConversationId)
                    ? PythonExecutionTool.GetSessionDirectory(request.ConversationId)
                    : null;
            ComputerUseRuntime.CleanupObservationFiles(observationRoot);
        }

        // A search that finished after the last line would otherwise be dropped.
        if (citations.TryTakeUpdate(out var trailing)) yield return new ChatChunk(Sources: trailing);
        if (serverSources is not null)
        {
            serverSources.Complete();
            if (serverSources.TryTakeTools(out var trailingTools))
            {
                foreach (var tool in trailingTools)
                    yield return new ChatChunk(Tool: tool);
            }
            if (serverSources.TryTake(out var serverTrailing)) yield return new ChatChunk(Sources: serverTrailing);
        }

        var error = Volatile.Read(ref workError);
        var hasWorkToResume = hadTools || request.WorkResumeEntryId is not null;
        if (error is null && hasWorkToResume && accountProvider && errorMessage is not null)
            error = new ChatRequestError("server_error", HumanizeAgentError(errorMessage), Retryable: true);
        if (error is not null)
        {
            if ((error.Type == "account_restricted" || (hasWorkToResume && (error.Retryable || error.NextAction == "switch_model")))
                && PiSessionRecovery.LastEntryId(PiRuntime.ResolveSessionPath(_config.Spec.SessionRoot, turnKey)) is { } checkpoint)
            {
                error = error with
                {
                    Type = error.Type == "account_restricted" ? "work_account_paused" : "work_paused",
                    Message = "任务已暂停。" + error.Message,
                    Retryable = false,
                    WorkResumeEntryId = checkpoint
                };
            }
            throw new ChatRequestException(error);
        }
        if (errorMessage is not null)
        {
            if (Volatile.Read(ref upstreamError) is { } providerError)
                throw new ChatRequestException(providerError);
            throw new InvalidOperationException(HumanizeAgentError(errorMessage));
        }
    }

    /// <summary>
    /// Summarize a conversation's history on demand, ahead of the threshold.
    ///
    /// Worth doing early: a summary made at 60% is written from a complete view of
    /// the conversation, while one forced at the limit is written from a view that
    /// is already crowded — the agent compacts either way, this only decides whether
    /// the user picks the moment.
    ///
    /// Runs through a full lease because the summary is a real model call and has to
    /// bill to the same endpoint the conversation does. It is the only work in the
    /// slot while it holds it, which is correct: compacting beside a live answer
    /// would have two writers rewriting one transcript.
    /// </summary>
    public async Task<PiCompactionResult?> CompactAsync(
        string? conversationId,
        string modelId,
        string? customInstructions,
        CancellationToken ct)
    {
        await using var lease = await AcquireOperationLeaseAsync(conversationId, modelId, ct)
            .ConfigureAwait(false);
        return await lease.Session.CompactAsync(modelId, customInstructions, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The user's standing answer to "may the agent summarize my history on its
    /// own?". Application-wide and owned by <see cref="PiRuntime"/>, which re-applies
    /// it to every sidecar it hands out — see the property there for why it cannot
    /// live any closer to the session.
    /// </summary>
    public bool AutoCompactionEnabled
    {
        get => _runtime.AutoCompactionEnabled;
        set => _runtime.AutoCompactionEnabled = value;
    }

    /// <summary>
    /// Switch Pi's automatic compaction, now and for every sidecar afterwards.
    ///
    /// Turning it off means the transcript is never summarized behind the user's
    /// back, and equally that a long enough conversation will eventually be refused
    /// upstream. That trade is the user's to make, which is the whole reason this is
    /// reachable.
    ///
    /// Sent explicitly even though the lease already re-applied it, because that
    /// re-apply is deliberately best-effort — it must never fail a turn. A click is
    /// the one moment where a sidecar that refuses the command has to be reported
    /// rather than swallowed, so this path keeps its own throwing round-trip.
    /// </summary>
    public async Task SetAutoCompactionAsync(
        string? conversationId,
        string modelId,
        bool enabled,
        CancellationToken ct)
    {
        AutoCompactionEnabled = enabled;
        await using var lease = await AcquireOperationLeaseAsync(conversationId, modelId, ct)
            .ConfigureAwait(false);
        await lease.Session.SetAutoCompactionAsync(enabled, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// A lease for work that is not a turn: same endpoint and same transcript, but
    /// no tools and no system prompt.
    ///
    /// The empty tool catalogue is safe because the bridge binding is per-lease —
    /// the next real turn installs the full set again — and compaction never calls a
    /// tool anyway. The executor throws rather than returning something bland, so a
    /// future caller that does need tools finds out immediately instead of getting
    /// silently toolless behaviour.
    /// </summary>
    private async Task<PiTurnLease> AcquireOperationLeaseAsync(
        string? conversationId,
        string modelId,
        CancellationToken ct)
    {
        var creds = _config.ResolveCreds(new ChatRequest(modelId, Array.Empty<ChatMessage>()));

        var binding = new PiWorkToolBridge.TurnBinding(
            (name, _, _) => throw new InvalidOperationException(
                $"Pi 在非对话操作中请求了工具 {name}，该通道不提供工具。"),
            () => "[]",
            () => null);

        var target = new PiWorkLlmShim.ForwardTarget(
            _http,
            creds.Endpoint,
            creds.TokenProvider,
            creds.OnUnauthorized,
            creds.Headers,
            creds.ExtraBody,
            creds.Auth,
            creds.DropBodyKeys ?? PiEndpointQuirks.DropBodyKeysFor(creds.Endpoint),
            creds.PathMode,
            AdaptBody: creds.AdaptBody,
            ResponseReceived: creds.ResponseReceived,
            ModelId: creds.Model,
            GeminiThinking: ResolveGeminiThinking(Models.FirstOrDefault(model => model.Id == modelId), creds),
            ProviderId: Id);

        return await _runtime.AcquireAsync(
            _config.Spec,
            conversationId ?? PiRuntime.DraftKey,
            target,
            binding,
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Pi reports an upstream failure as <c>"&lt;status&gt;: &lt;raw body&gt;"</c>,
    /// which puts a wall of JSON in front of the one sentence that says what to do
    /// about it. This peels it back to the human message and names the rate limit
    /// explicitly — 429 is what a long research turn actually dies of, and the bare
    /// status code reads like a crash instead of "you went too fast".
    /// </summary>
    /// <summary>
    /// 把发出去的 <c>tools</c> 归纳成一串短名字，服务端搜索排查用：要看清
    /// <c>deepseek_web_search</c> 到底在不在，以及它排在哪个位置。
    /// </summary>
    private static string DescribeWireTools(string body)
    {
        try
        {
            if (System.Text.Json.Nodes.JsonNode.Parse(body) is not System.Text.Json.Nodes.JsonObject root)
                return "请求体无法解析";
            var enableSearch = root["enable_search"] is System.Text.Json.Nodes.JsonValue flag
                && flag.TryGetValue<bool>(out var searchOn) && searchOn;
            if (root["tools"] is not System.Text.Json.Nodes.JsonArray tools)
                return enableSearch ? "enable_search=true" : "<无 tools>";

            var names = new List<string>(tools.Count + 1);
            if (enableSearch) names.Add("enable_search");
            foreach (var tool in tools)
            {
                if (tool is not System.Text.Json.Nodes.JsonObject entry)
                {
                    names.Add("?");
                    continue;
                }

                if (entry.ContainsKey("googleSearch") || entry.ContainsKey("google_search"))
                {
                    names.Add("googleSearch");
                    continue;
                }
                if (entry.ContainsKey("urlContext") || entry.ContainsKey("url_context"))
                {
                    names.Add("urlContext");
                    continue;
                }

                var type = entry["type"] is System.Text.Json.Nodes.JsonValue typeValue
                    && typeValue.TryGetValue<string>(out var text) ? text : null;
                if (!string.IsNullOrEmpty(type) && !string.Equals(type, "function", StringComparison.Ordinal))
                {
                    names.Add("type:" + type);
                    continue;
                }

                names.Add(entry["name"] is System.Text.Json.Nodes.JsonValue nameValue
                    && nameValue.TryGetValue<string>(out var name)
                        ? name
                        // ChatCompletions 把名字藏在 function.name 里
                        : entry["function"] is System.Text.Json.Nodes.JsonObject function
                          && function["name"] is System.Text.Json.Nodes.JsonValue inner
                          && inner.TryGetValue<string>(out var innerName)
                            ? innerName
                            : "?");
            }

            return $"[{tools.Count}] {string.Join(", ", names)}";
        }
        catch (Exception ex)
        {
            return "请求体无法解析：" + ex.Message;
        }
    }

    internal static string HumanizeAgentError(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "Agent 运行失败。";

        var text = raw.Trim();
        var status = 0;
        var separator = text.IndexOf(':');
        if (separator > 0
            && int.TryParse(text[..separator], out var parsed)
            && parsed is >= 100 and <= 599)
        {
            status = parsed;
            text = text[(separator + 1)..].Trim();
        }

        // MolaGPT 服务端长连接并发满时 nginx 回一页 HTML，里面没有可读的原因
        if (status == 429 && text.StartsWith('<'))
            return "当前使用人数较多，请稍后再试（429）。";

        var detail = ChatApiErrorHelper.ExtractErrorMessage(text);
        if (string.IsNullOrWhiteSpace(detail)) detail = text;

        return status switch
        {
            0 => detail,
            429 => $"请求过于频繁，请稍后重试（429）。{detail}",
            _ => $"HTTP {status}：{detail}"
        };
    }

    /// <summary>
    /// Hand out this provider's upstream target so a one-shot call (conversation
    /// title, vision lookup) can reach the same endpoint without paying for a
    /// sidecar. The creds resolver is the single source of truth for where a turn
    /// bills to, so a one-shot answer can never come from a different endpoint
    /// than the conversation it belongs to.
    /// </summary>
    public OneShotTarget? DescribeOneShot(string modelId)
    {
        if (Models.All(m => !m.Id.Equals(modelId, StringComparison.OrdinalIgnoreCase)))
            return null;

        var creds = _config.ResolveCreds(new ChatRequest(modelId, Array.Empty<ChatMessage>()));
        var endpoint = creds.Api == "google-generative-ai"
            ? creds.Endpoint.Replace("{model}", Uri.EscapeDataString(modelId), StringComparison.Ordinal)
                .Replace(":streamGenerateContent", ":generateContent", StringComparison.Ordinal)
            : creds.Endpoint;
        if (string.Equals(Id, MolaGptProviderIds.LocalTools, StringComparison.OrdinalIgnoreCase))
            MolaGptProxyProvider.RequireLocalToolsChatEndpoint(new Uri(endpoint, UriKind.Absolute));
        return new OneShotTarget(
            endpoint,
            creds.TokenProvider,
            DisplayName,
            creds.Api switch
            {
                "anthropic-messages" => OneShotWireApi.AnthropicMessages,
                "openai-responses" => OneShotWireApi.OpenAiResponses,
                "google-generative-ai" => OneShotWireApi.GoogleGenerativeAi,
                _ => OneShotWireApi.OpenAiCompletions,
            },
            creds.Headers,
            creds.ExtraBody,
            creds.DropBodyKeys,
            creds.StreamOnly);
    }

    /// <summary>Restore the selected history before an explicit session operation.</summary>
    public Task ReplaceHistoryAsync(string? conversationId, string modelId, IReadOnlyList<ChatMessage> history, CancellationToken ct)
    {
        var creds = _config.ResolveCreds(new ChatRequest(modelId, []));
        return WriteHistoryAsync(conversationId, history, creds, ct);
    }

    private async Task WriteHistoryAsync(string? conversationId, IReadOnlyList<ChatMessage> history, PiProviderCreds creds, CancellationToken ct)
    {
        var key = conversationId ?? PiRuntime.DraftKey;
        await _runtime.EvictConversationAsync(key).ConfigureAwait(false);
        var path = PiRuntime.ResolveSessionPath(_config.Spec.SessionRoot, key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temporaryPath,
                PiHistorySnapshot.Create(_config.Spec.WorkingDirectory, creds.Api, creds.Model, history), ct).ConfigureAwait(false);
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally { File.Delete(temporaryPath); }
    }

    /// <summary>Whether a turn is streaming for this conversation and can still take
    /// a queued message.</summary>
    public bool CanEnqueue(string? conversationId) =>
        _activeTurns.TryGetValue(conversationId ?? PiRuntime.DraftKey, out var turn) && !turn.Settled;

    /// <summary>
    /// Queue <paramref name="text"/> into the conversation's running turn: as a steer
    /// (after the current tool calls) or a follow-up (once the agent would stop).
    /// False when no turn is running or it has already settled — the caller then
    /// sends the text as an ordinary message instead.
    /// </summary>
    public bool TryEnqueue(string? conversationId, string text, bool followUp, string? inputId = null)
    {
        if (!_activeTurns.TryGetValue(conversationId ?? PiRuntime.DraftKey, out var turn) || turn.Settled)
            return false;
        return turn.Session.Enqueue(text, followUp);
    }

    /// <summary>Take a queued message back out of the conversation's running turn.</summary>
    public async Task<QueueWithdrawal> TryWithdrawAsync(
        string? conversationId,
        string text,
        bool followUp,
        CancellationToken ct = default, string? inputId = null)
    {
        if (!_activeTurns.TryGetValue(conversationId ?? PiRuntime.DraftKey, out var turn) || turn.Settled)
            return QueueWithdrawal.TurnEnded;
        return await turn.Session.WithdrawAsync(text, followUp, ct).ConfigureAwait(false)
            ? QueueWithdrawal.Withdrawn
            : QueueWithdrawal.AlreadyTaken;
    }

    /// <summary>
    /// Start <paramref name="childKey"/>'s transcript as a copy of the parent's, so a
    /// sub-agent begins with the parent's whole context.
    ///
    /// A byte-for-byte copy on purpose. The child runs on the parent's system prompt
    /// and tool list, so with an identical history its first request shares the
    /// parent's prefix and reads it from the provider's cache instead of paying for
    /// it again. Rebuilding the history from the UI, or filtering it down to answers
    /// only, would cost exactly that.
    ///
    /// The one thing dropped is the tail the parent is in the middle of: the
    /// assistant message that called spawn_agent has no result yet, and a provider
    /// rejects a tool call without its result.
    /// </summary>
    public async Task<bool> ForkSessionAsync(string parentConversationId, string childKey, CancellationToken ct)
    {
        var source = PiRuntime.ResolveSessionPath(_config.Spec.SessionRoot, parentConversationId);
        if (!File.Exists(source)) return false;

        string[] lines;
        using (var stream = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var reader = new StreamReader(stream, Encoding.UTF8))
        {
            var text = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
            lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        }

        var keep = PiSessionFork.KeepCountWithoutOpenToolCalls(lines);
        if (keep <= 0) return false;

        var target = PiRuntime.ResolveSessionPath(_config.Spec.SessionRoot, childKey);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var output = new StringBuilder();
        for (var i = 0; i < keep; i++)
        {
            var line = lines[i].TrimEnd('\r');
            output.Append(i == 0 ? PiSessionFork.WithNewSessionId(line) : line).Append('\n');
        }
        await File.WriteAllTextAsync(target, output.ToString(), new UTF8Encoding(false), ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Give a branched-off conversation its transcript: the source's first
    /// <paramref name="userTurns"/> turns, copied byte for byte, so its first request
    /// reads the source's cached prefix.
    ///
    /// The copy is only trusted when the source file and the app agree on how many
    /// user turns there are — an unsynced edit, or a 续写 prompt the app never shows,
    /// throws the count off. Then the history is rebuilt from what the app shows
    /// instead: correct, just not cached.
    /// </summary>
    public async Task BranchSessionAsync(
        string sourceConversationId,
        string targetConversationId,
        int userTurns,
        int sourceUserTurns,
        IReadOnlyList<ChatMessage> fallbackHistory,
        string modelId,
        CancellationToken ct)
    {
        var source = PiRuntime.ResolveSessionPath(_config.Spec.SessionRoot, sourceConversationId);
        string[]? lines = null;
        if (File.Exists(source))
        {
            using var stream = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            lines = (await reader.ReadToEndAsync(ct).ConfigureAwait(false))
                .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        }

        var keep = lines is not null && PiSessionFork.CountUserMessages(lines) == sourceUserTurns
            ? PiSessionFork.KeepCountThroughUserTurns(lines, userTurns)
            : -1;
        if (keep <= 0 || lines is null)
        {
            await ReplaceHistoryAsync(targetConversationId, modelId, fallbackHistory, ct).ConfigureAwait(false);
            return;
        }

        var target = PiRuntime.ResolveSessionPath(_config.Spec.SessionRoot, targetConversationId);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var output = new StringBuilder();
        for (var i = 0; i < keep; i++)
        {
            var line = lines[i].TrimEnd('\r');
            output.Append(i == 0 ? PiSessionFork.WithNewSessionId(line) : line).Append('\n');
        }
        await File.WriteAllTextAsync(target, output.ToString(), new UTF8Encoding(false), ct).ConfigureAwait(false);
    }

    /// <summary>Whether a child can continue its saved Pi conversation.</summary>
    public bool HasSession(string key) =>
        File.Exists(PiRuntime.ResolveSessionPath(_config.Spec.SessionRoot, key));

    /// <summary>Remove a transcript that is no longer needed.</summary>
    public async Task DeleteSessionAsync(string key)
    {
        await _runtime.EvictConversationAsync(key).ConfigureAwait(false);
        var path = PiRuntime.ResolveSessionPath(_config.Spec.SessionRoot, key);
        for (var attempt = 0; attempt <= FileRetryLimit; attempt++)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
                return;
            }
            catch (IOException) when (attempt < FileRetryLimit)
            {
                await Task.Delay(FileRetryDelay).ConfigureAwait(false);
            }
            catch (IOException) { return; }
            catch (UnauthorizedAccessException) { return; }
        }
    }

    /// <summary>Remove the latest user turn and its responses before regenerating it.</summary>
    public async Task<bool> ForgetLastTurnAsync(string? conversationId, CancellationToken ct = default)
    {
        var key = conversationId ?? PiRuntime.DraftKey;

        // Evict before rewriting: a process still holding this transcript would
        // keep its own in-memory copy of the turn being erased, and write it back.
        await _runtime.EvictConversationAsync(key).ConfigureAwait(false);

        var file = PiRuntime.ResolveSessionPath(_config.Spec.SessionRoot, key);
        if (!File.Exists(file)) return false;

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var lines = await File.ReadAllLinesAsync(file, ct).ConfigureAwait(false);
                var keep = PiSessionRewind.KeepCountBeforeLastUserTurn(lines);
                if (keep < 0) return false;

                var trimmed = new StringBuilder();
                for (var i = 0; i < keep; i++) trimmed.Append(lines[i]).Append('\n');
                await File.WriteAllTextAsync(file, trimmed.ToString(), ct).ConfigureAwait(false);

                _log?.Invoke($"[pi-work] 回退最后一轮：{key}（{lines.Length} → {keep} 行）");
                return true;
            }
            // Kill() returns before Windows has actually torn the process down, so
            // the first read can still meet the sidecar's own handle.
            catch (IOException) when (attempt < FileRetryLimit)
            {
                await Task.Delay(FileRetryDelay, ct).ConfigureAwait(false);
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }
    }

    private ChatChunk? MapLine(
        string line,
        LocalToolOptions options,
        IDictionary<string, string> pendingArgs,
        ToolPreviewTracker preview,
        GenerationSpeedTracker generationSpeed,
        int contextWindow,
        bool priced,
        ActiveTurn turn,
        ref string? errorMessage,
        ref string? finalStopReason)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(line); }
        catch { return null; }

        using (doc)
        {
            var root = doc.RootElement;
            var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
            switch (type)
            {
                case "message_update":
                    if (root.TryGetProperty("assistantMessageEvent", out var ev))
                    {
                        var kind = ev.TryGetProperty("type", out var k) ? k.GetString() : null;
                        var delta = ev.TryGetProperty("delta", out var d) ? d.GetString() : null;
                        generationSpeed.NoteDelta(kind);
                        if (kind == "text_delta" && delta is not null)
                            return new ChatChunk(DeltaText: delta);
                        if (kind == "thinking_delta" && delta is not null)
                            return new ChatChunk(DeltaThinking: delta);

                        // Tool arguments stream in before the call runs. Writing a
                        // long script can take a while, and without these the UI
                        // showed nothing at all until execution began — the model
                        // looked hung when it was busy typing.
                        if (kind is "toolcall_start" or "toolcall_delta")
                            return BuildPreparingCard(ev, options, preview);

                        // The finished block is where the call's id is certain to be
                        // present, whatever order the model streamed it in. It is what
                        // ties the preview card to the execution events below.
                        if (kind == "toolcall_end")
                            NoteFinishedToolCall(ev, preview);
                    }
                    return null;

                case "message_end":
                    if (root.TryGetProperty("message", out var ended)
                        && ended.TryGetProperty("role", out var endedRole)
                        && endedRole.GetString() == "user")
                    {
                        // The first user message of a run is the prompt this turn
                        // sent; any later one was queued into the run while it went.
                        if (!turn.SeenPrompt)
                        {
                            turn.SeenPrompt = true;
                            return null;
                        }
                        var injected = MessageText(ended);
                        return string.IsNullOrWhiteSpace(injected)
                            ? null
                            : new ChatChunk(Injected: new InjectedMessageDelta(injected));
                    }
                    generationSpeed.CompleteMessage(root);
                    return null;

                case "tool_execution_start":
                {
                    var startId = Str(root, "toolCallId");
                    var startArgs = root.TryGetProperty("args", out var a) ? a.GetRawText() : "{}";

                    // Pi reports the arguments when a call starts but not when it
                    // ends, and the finished card needs them — hold on to them.
                    pendingArgs[startId] = startArgs;
                    return new ChatChunk(Tool: ToolDeltaBuilder.BuildToolDelta(
                        preview.CardIdFor(startId), Str(root, "toolName"), startArgs, options, "running"));
                }

                case "tool_execution_update":
                {
                    if (!root.TryGetProperty("partialResult", out var partial)
                        || !partial.TryGetProperty("details", out var details)
                        || !details.TryGetProperty("molaActivity", out var activity)
                        || activity.ValueKind != JsonValueKind.String) return null;
                    var updateId = Str(root, "toolCallId");
                    if (!pendingArgs.ContainsKey(updateId)) return null;
                    if (Str(root, "toolName") == Tasks.SubagentTool.ToolName && activity.GetString() is { } text
                        && text.StartsWith(ToolActivity.SpawnedAgentPrefix, StringComparison.Ordinal))
                        return new ChatChunk(Tool: new ToolCallDelta(preview.CardIdFor(updateId), Tasks.SubagentTool.ToolName,
                            "running", ResultPreviewJson: JsonSerializer.Serialize(new { agent_id = text[ToolActivity.SpawnedAgentPrefix.Length..] })));
                    return new ChatChunk(Tool: new ToolCallDelta(
                        preview.CardIdFor(updateId), Str(root, "toolName"), "running", Activity: activity.GetString()));
                }

                case "tool_execution_end":
                {
                    var isError = root.TryGetProperty("isError", out var er) && er.GetBoolean();
                    var endId = Str(root, "toolCallId");
                    var resultJson = root.TryGetProperty("result", out var r) ? UnwrapToolResult(r) : null;
                    pendingArgs.Remove(endId, out var endArgs);

                    // Built by the same function the direct provider uses, so the
                    // duration, exit code and permission labels that live inside the
                    // tool's own result reach the card here too.
                    var delta = ToolDeltaBuilder.BuildToolDelta(
                        preview.CardIdFor(endId),
                        Str(root, "toolName"),
                        endArgs ?? "{}",
                        options,
                        isError ? "error" : "completed",
                        resultJson);

                    // MapLine's own status vocabulary is what the UI already reacts
                    // to; only the detail-building needed the "error" spelling.
                    return new ChatChunk(Tool: delta with { Status = isError ? "failed" : "completed" });
                }

                case "agent_end":
                {
                    // One agent run is many model calls, so the turn's cost is the
                    // sum rather than the last message's. Pi has been counting all
                    // along — including cache hits and reasoning tokens, which the
                    // chat-completions path never reported.
                    var input = 0;
                    var output = 0;
                    var total = 0;
                    var cacheRead = 0;
                    var counted = false;

                    // The turn's cost is a sum; how full the context is, is not.
                    // Pi sizes the context from the newest assistant message alone
                    // (its token total already includes everything replayed to the
                    // model), and its compaction threshold reads that same number —
                    // so summing here would put the gauge and the trigger on
                    // different scales.
                    int? contextTokens = null;

                    if (root.TryGetProperty("messages", out var msgs) && msgs.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var mm in msgs.EnumerateArray())
                        {
                            var stopReason = mm.TryGetProperty("stopReason", out var sr) ? sr.GetString() : null;
                            if (stopReason == "error")
                                errorMessage = mm.TryGetProperty("errorMessage", out var em) ? em.GetString() : "Pi agent error";
                            // Only assistant messages carry one, and the last of them
                            // is how the answer ended.
                            if (stopReason is not null) finalStopReason = stopReason;

                            if (!mm.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
                                continue;
                            counted = true;
                            input += Int(usage, "input") + Int(usage, "cacheRead") + Int(usage, "cacheWrite");
                            output += Int(usage, "output");
                            cacheRead += Int(usage, "cacheRead");
                            total += Int(usage, "totalTokens");

                            // A failed or cancelled call reports zeroes; taking those
                            // as the context size would empty the gauge exactly when
                            // the context is at its fullest, which is the reading a
                            // user is most likely to act on.
                            if (stopReason is "error" or "aborted") continue;
                            var messageTokens = Int(usage, "totalTokens");
                            if (messageTokens <= 0)
                            {
                                messageTokens = Int(usage, "input") + Int(usage, "output")
                                    + Int(usage, "cacheRead") + Int(usage, "cacheWrite");
                            }
                            if (messageTokens > 0) contextTokens = messageTokens;
                        }
                    }

                    if (!counted) return null;
                    return new ChatChunk(
                        Usage: new Usage(
                            input,
                            output,
                            total,
                            cacheRead,
                            generationSpeed.TokensPerSecond,
                            SumTurnCost(root, priced)),
                        ContextUsage: new ContextUsageDelta(contextTokens, contextWindow));
                }

                // Pi compacts on its own once the context nears the window. It has
                // always emitted these on the same channel as the tool events; they
                // were simply dropped here, which is why a conversation could lose
                // its own history with nothing on screen to say so.
                case "compaction_start":
                    return new ChatChunk(Compaction: new CompactionDelta(
                        Completed: false,
                        Reason: Str(root, "reason")));

                case "compaction_end":
                {
                    var aborted = root.TryGetProperty("aborted", out var ab)
                                  && ab.ValueKind == JsonValueKind.True;
                    var tokensBefore = 0;
                    var tokensAfter = 0;
                    if (root.TryGetProperty("result", out var result)
                        && result.ValueKind == JsonValueKind.Object)
                    {
                        tokensBefore = Int(result, "tokensBefore");
                        tokensAfter = Int(result, "estimatedTokensAfter");
                    }
                    return new ChatChunk(Compaction: new CompactionDelta(
                        Completed: true,
                        Reason: Str(root, "reason"),
                        TokensBefore: tokensBefore,
                        Aborted: aborted,
                        ErrorMessage: root.TryGetProperty("errorMessage", out var em)
                            ? em.GetString()
                            : null,
                        TokensAfter: tokensAfter));
                }

                // A settled run is not necessarily a successful one. Reporting
                // "stop" for a failed turn is how the failure became invisible:
                // consumers break out of the stream on the first finish reason,
                // so the throw at the end of StreamChatAsync never ran and every
                // upstream error rendered as a blank but perfectly normal-looking
                // answer. agent_end has already recorded the message by now, so
                // this can tell the two apart.
                //
                // Hitting the output cap is not a failure, but it is not a normal
                // end either: an answer cut off mid-sentence, or a turn that spent
                // everything on thinking, looks like one that simply ended unless
                // the reason travels with it.
                case "agent_settled":
                    // Nothing queued from here on would be delivered.
                    turn.Settled = true;
                    if (errorMessage is not null) return null;
                    return new ChatChunk(FinishReason: finalStopReason == "length" ? "length" : "stop");

                default:
                    return null;
            }
        }
    }

    /// <summary>
    /// Output throughput across the model calls in one agent turn. Tool execution
    /// time is excluded: each call starts at its first generated delta and ends at
    /// Pi's matching message_end event.
    /// </summary>
    private sealed class GenerationSpeedTracker
    {
        private long? _startedAt;
        private long _elapsedTicks;
        private int _outputTokens;
        private bool _missingMeasurement;

        public double? TokensPerSecond
        {
            get
            {
                if (_missingMeasurement || _outputTokens <= 0 || _elapsedTicks <= 0) return null;
                var seconds = _elapsedTicks / (double)System.Diagnostics.Stopwatch.Frequency;
                return seconds > 0 ? _outputTokens / seconds : null;
            }
        }

        public void NoteDelta(string? kind)
        {
            if (_startedAt is not null) return;
            if (kind is not ("text_delta" or "thinking_delta" or "toolcall_start" or "toolcall_delta")) return;
            _startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        }

        public void CompleteMessage(JsonElement root)
        {
            if (!root.TryGetProperty("message", out var message) || Str(message, "role") != "assistant")
                return;
            var startedAt = _startedAt;
            _startedAt = null;
            if (Str(message, "stopReason") is "error" or "aborted") return;
            if (!message.TryGetProperty("usage", out var usage)
                || usage.ValueKind != JsonValueKind.Object
                || !usage.TryGetProperty("output", out var value)
                || value.ValueKind != JsonValueKind.Number
                || !value.TryGetInt32(out var output))
            {
                _missingMeasurement |= startedAt is not null;
                return;
            }

            if (output <= 0) return;

            if (startedAt is null)
            {
                _missingMeasurement = true;
                return;
            }

            _elapsedTicks += System.Diagnostics.Stopwatch.GetTimestamp() - startedAt.Value;
            _outputTokens += output;
        }
    }

    /// <summary>
    /// Fold the turn's thinking parameters into the model's custom parameters, so
    /// the shim sends both. Custom parameters win on a clash: they are the user's
    /// explicit override.
    ///
    /// The model's own <see cref="ThinkingConfig"/> comes along because switching
    /// reasoning off is decided per model, not per dialect: whether the provider
    /// allows it at all, and which vocabulary its refusal is spelled in.
    /// </summary>
    private static IReadOnlyDictionary<string, JsonElement>? MergeThinking(
        IReadOnlyDictionary<string, JsonElement>? custom,
        ChatRequest request,
        PiProviderCreds creds,
        ThinkingConfig? config)
    {
        var thinking = new Dictionary<string, object?>(StringComparer.Ordinal);
        ThinkingParams.Apply(thinking, request, creds.Endpoint, config, creds.Api);
        if (thinking.Count == 0) return custom;

        var merged = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (key, value) in thinking)
            merged[key] = JsonSerializer.SerializeToElement(value);
        if (custom is not null)
            foreach (var (key, value) in custom)
                merged[key] = value;
        return merged;
    }

    /// <summary>
    /// The turn's reasoning setting as one of Pi's thinking levels, which is what
    /// Pi's own loop reads.
    ///
    /// Responses and adaptive Anthropic models declare their higher levels in
    /// <c>thinkingLevelMap</c>, so Pi can send them unchanged.
    /// Gemini level models use the same model capabilities as the request shim.
    /// </summary>
    internal static string ResolveThinkingLevel(ChatRequest request, string api, ThinkingConfig? geminiThinking)
    {
        var google = api == "google-generative-ai";
        if (geminiThinking is not null)
            return GeminiModelPolicy.NormalizeEffort(geminiThinking,
                request.UseThinking == false ? "off" : request.ReasoningEffort ?? geminiThinking.DefaultEffort);
        if (request.UseThinking == false) return google ? "low" : "off";

        var effort = request.ReasoningEffort?.Trim().ToLowerInvariant();
        return effort switch
        {
            "minimal" when google => "low",
            "minimal" or "low" or "medium" or "high" => effort,
            "xhigh" or "max" when api is "openai-responses" or "anthropic-messages" => effort,
            "xhigh" or "max" => "high",
            // Thinking on without a chosen effort, or a level from a vocabulary Pi
            // does not share: take its middle rather than guessing at an extreme.
            _ => request.UseThinking == true ? "medium" : "off",
        };
    }

    private static ThinkingConfig? ResolveGeminiThinking(ProviderModel? model, PiProviderCreds creds)
    {
        var google = creds.Api switch
        {
            "google-generative-ai" => GeminiModelPolicy.IsRoute("gemini", creds.Endpoint),
            "openai-completions" => GeminiModelPolicy.IsOpenAiCompatEndpoint(creds.Endpoint),
            _ => false
        };
        if (!google) return null;
        var config = model is null ? GeminiModelPolicy.DefaultThinkingFor(creds.Model) : model.ResolveThinkingConfig(googleRoute: true);
        return config?.Kind == ThinkingParamKind.GeminiThinkingLevel ? config : null;
    }

    /// <summary>
    /// Join the turn's system messages, in order.
    ///
    /// Never empty. The extension leaves Pi's prompt in place when given nothing,
    /// and Pi's prompt introduces a coding agent with read/bash/edit/write tools
    /// and a docs directory — none of which exist here. A chat with no persona and
    /// every tool switched off reaches that case.
    /// </summary>
    private static string ExtractSystemPrompt(IReadOnlyList<ChatMessage> messages)
    {
        var parts = messages
            .Where(m => m.Role == ChatMessage.RoleSystem)
            .Select(m => m.AsText())
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .ToArray();
        return parts.Length == 0 ? FallbackSystemPrompt : string.Join("\n\n", parts);
    }

    internal const string FallbackSystemPrompt = "你是一个 AI 助手。";

    private static ChatMessage? LatestUserMessage(IReadOnlyList<ChatMessage> messages)
    {
        for (var i = messages.Count - 1; i >= 0; i--)
            if (messages[i].Role == ChatMessage.RoleUser)
                return messages[i];
        return null;
    }

    /// <summary>Image attachments on the turn, in Pi's wire shape. Pi owns the
    /// conversation history, so only this turn's images need sending — earlier ones
    /// are already in its session.</summary>
    private static IReadOnlyList<PiImage> ExtractImages(ChatMessage? message)
    {
        if (message?.Attachments is not { Count: > 0 } attachments) return Array.Empty<PiImage>();

        var images = new List<PiImage>();
        foreach (var attachment in attachments)
        {
            if (!attachment.IsImage || attachment.Bytes is not { Length: > 0 }) continue;
            images.Add(new PiImage(
                Convert.ToBase64String(attachment.Bytes),
                string.IsNullOrWhiteSpace(attachment.MimeType) ? "image/png" : attachment.MimeType));
        }
        return images;
    }

    /// <summary>File attachments on the turn. Like images, only this turn's are
    /// needed — Pi owns the history, and the workspace copies stay on disk, so an
    /// earlier turn's paths remain valid for the whole session.</summary>
    private static IReadOnlyList<Attachment> ExtractFiles(ChatMessage? message)
    {
        if (message?.Attachments is not { Count: > 0 } attachments) return Array.Empty<Attachment>();
        return attachments.Where(a => a.Kind == AttachmentKind.File).ToList();
    }

    /// <summary>Pi writes the session as <c>&lt;id&gt;.jsonl</c>, so the id must be a
    /// safe filename. Conversation ids are already tame; this is belt-and-braces.
    /// Public so the session-file sweeper can derive the same ids it must match.</summary>
    public static string SanitizeSessionId(string key)
    {
        var chars = key.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray();
        var safe = new string(chars);
        return safe.Length <= 120 ? safe : safe[..120];
    }

    /// <summary>
    /// Pull the tool's own output out of Pi's result envelope
    /// (<c>{content:[{type:"text",text:"…"}], details:…}</c>).
    ///
    /// Showing the envelope raw is what made the tool card display a wall of
    /// escaped JSON instead of the result: the payload the direct provider puts on
    /// the card is the tool's output string, not the transport wrapper around it.
    /// </summary>
    /// <summary>
    /// Per-turn state for the "still writing the call" card. Pi streams tool
    /// arguments as deltas against a content index; the card is rebuilt from the
    /// accumulated text, throttled so a long script does not emit a chunk per token.
    /// </summary>
    internal sealed class ToolPreviewState
    {
        /// <summary>The model's own id for the call, once it has sent one.</summary>
        public string Id = "";

        /// <summary>The id the card is filed under. Equal to <see cref="Id"/> whenever
        /// the model named the call up front; otherwise minted here and kept, because
        /// changing a card's key mid-call leaves the abandoned one on screen forever.</summary>
        public string CardId = "";

        public string Name = "";
        public readonly System.Text.StringBuilder Arguments = new();
        public int LastEmittedLength;
        public long LastEmittedTicks;

        /// <summary>Set once Pi closes the block. A finished call must never take
        /// another call's deltas, however the content index is reused.</summary>
        public bool Finished;

        /// <summary>Same shape of throttle the direct provider uses: emit once a
        /// meaningful amount of new text has arrived, or after a pause.</summary>
        public bool ShouldEmit(long nowTicks) =>
            Arguments.Length - LastEmittedLength >= 120
            || nowTicks - LastEmittedTicks >= TimeSpan.TicksPerMillisecond * 250;
    }

    /// <summary>
    /// Per-turn bookkeeping for Pi's tool cards.
    ///
    /// Pi's agent loop emits one assistant message per step, and <c>contentIndex</c>
    /// numbers blocks <em>within</em> a message — so the tool call in step 2 arrives
    /// at the same index step 1's did. Filing live previews under that index alone
    /// made every later step land on the first step's card: a single card, its name
    /// frozen at whatever ran first, its arguments and result overwritten again and
    /// again by each following call.
    ///
    /// A finished call therefore releases its index, while the id → card mapping it
    /// leaves behind lives for the whole turn — that mapping is what the execution
    /// events still need after the preview slot has been recycled.
    /// </summary>
    internal sealed class ToolPreviewTracker
    {
        private readonly Dictionary<int, ToolPreviewState> _live = new();
        private readonly Dictionary<string, string> _cardIdByCallId = new(StringComparer.Ordinal);

        /// <summary>The state for a block still being written, starting a fresh one
        /// when the slot's previous occupant has already been closed.</summary>
        public ToolPreviewState Live(int contentIndex) =>
            _live.TryGetValue(contentIndex, out var state) && !state.Finished
                ? state
                : _live[contentIndex] = new ToolPreviewState();

        /// <summary>Closes the block and files its card under the id Pi settled on,
        /// so the run/result events can find it.</summary>
        public void Finish(int contentIndex, JsonElement call)
        {
            if (!_live.TryGetValue(contentIndex, out var state)) return;

            if (call.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                state.Id = id.GetString() ?? state.Id;
            if (state.Name.Length == 0
                && call.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String)
                state.Name = name.GetString() ?? "";

            state.Finished = true;
            if (state.Id.Length > 0 && state.CardId.Length > 0)
                _cardIdByCallId[state.Id] = state.CardId;
        }

        /// <summary>The card key for a running/finished call: the key the preview
        /// already put on screen, otherwise Pi's own id. The two are identical in the
        /// common case, where the model named the call before streaming its
        /// arguments.</summary>
        public string CardIdFor(string toolCallId) =>
            _cardIdByCallId.TryGetValue(toolCallId, out var cardId) ? cardId : toolCallId;
    }

    private static ChatChunk? BuildPreparingCard(
        JsonElement ev,
        LocalToolOptions options,
        ToolPreviewTracker preview)
    {
        if (!ev.TryGetProperty("contentIndex", out var idx) || idx.ValueKind != JsonValueKind.Number)
            return null;
        var index = idx.GetInt32();

        var state = preview.Live(index);

        if (ev.TryGetProperty("delta", out var d) && d.ValueKind == JsonValueKind.String)
            state.Arguments.Append(d.GetString());

        // Pi's JSON event carries the call id and name on toolcall_start; partial
        // is removed before the event reaches this provider.
        if (state.Name.Length == 0
            && ev.TryGetProperty("toolName", out var name) && name.ValueKind == JsonValueKind.String)
            state.Name = name.GetString() ?? "";
        if (state.Id.Length == 0
            && ev.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
            state.Id = id.GetString() ?? "";

        // A card needs a stable key — not a known name. Waiting for both is what left
        // the UI blank for the entire time the model spent writing a long script:
        // some models announce the call before its arguments, others only name it once
        // the arguments are finished, and in the second case there was nothing on
        // screen until execution began. Take the real id when it is already there, so
        // the card is the very one the execution events go on to update; otherwise
        // mint a key, keep it, and let the label fill itself in when the name lands.
        if (state.CardId.Length == 0)
            state.CardId = state.Id.Length > 0 ? state.Id : "pi-call-" + Guid.NewGuid().ToString("N");

        var now = DateTime.UtcNow.Ticks;
        if (!state.ShouldEmit(now)) return null;
        state.LastEmittedLength = state.Arguments.Length;
        state.LastEmittedTicks = now;

        return new ChatChunk(Tool: ToolDeltaBuilder.BuildToolDelta(
            state.CardId, state.Name, state.Arguments.ToString(), options, "preparing"));
    }

    /// <summary>Record the id Pi settled on for a finished tool-call block, so the
    /// execution events can be matched back to the card the preview already put on
    /// screen even when the model sent the id last.</summary>
    private static void NoteFinishedToolCall(JsonElement ev, ToolPreviewTracker preview)
    {
        if (!ev.TryGetProperty("contentIndex", out var idx) || idx.ValueKind != JsonValueKind.Number)
            return;
        if (!ev.TryGetProperty("toolCall", out var call) || call.ValueKind != JsonValueKind.Object) return;

        preview.Finish(idx.GetInt32(), call);
    }

    /// <summary>The tool definitions the sidecar registers, each with its agent
    /// hints under <c>molagpt</c>. An extension that predates the hints ignores
    /// the field and declares every tool directly, as before.</summary>
    private static string BuildToolCatalog(
        IEnumerable<object> definitions,
        IReadOnlyDictionary<string, AgentToolHints> hints)
    {
        var catalog = new JsonArray();
        foreach (var definition in definitions)
        {
            var node = JsonSerializer.SerializeToNode(definition)!;
            if (node["function"]?["name"]?.GetValue<string>() is { } name
                && hints.TryGetValue(name, out var hint))
                node["molagpt"] = hint.ToJson();
            catalog.Add(node);
        }
        return catalog.ToJsonString();
    }

    private static string UnwrapToolResult(JsonElement result)
    {
        if (result.ValueKind == JsonValueKind.Object
            && result.TryGetProperty("content", out var content)
            && content.ValueKind == JsonValueKind.Array)
        {
            var parts = new List<string>();
            foreach (var part in content.EnumerateArray())
            {
                if (part.ValueKind != JsonValueKind.Object) continue;
                if (part.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
                    parts.Add(text.GetString() ?? "");
            }
            if (parts.Count > 0)
                return PrettyJson(string.Join("\n", parts));
        }

        // Unrecognised shape (a future Pi change, a non-text part): the raw value
        // beats showing nothing.
        return result.GetRawText();
    }

    /// <summary>Indent the tool's JSON output for the card, the way the direct
    /// provider does. Non-JSON output (plain stdout) is shown as-is.</summary>
    private static string PrettyJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return json;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return JsonSerializer.Serialize(doc.RootElement, DisplayJson);
        }
        catch (JsonException)
        {
            return json;
        }
    }

    private static readonly JsonSerializerOptions DisplayJson = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) ? v.GetString() ?? "" : "";

    /// <summary>The text of a Pi message, whose content is either a string or a list
    /// of parts.</summary>
    private static string MessageText(JsonElement message)
    {
        if (!message.TryGetProperty("content", out var content)) return "";
        if (content.ValueKind == JsonValueKind.String) return content.GetString() ?? "";
        if (content.ValueKind != JsonValueKind.Array) return "";

        var parts = new List<string>();
        foreach (var part in content.EnumerateArray())
        {
            if (part.ValueKind == JsonValueKind.Object
                && part.TryGetProperty("text", out var text)
                && text.ValueKind == JsonValueKind.String)
                parts.Add(text.GetString() ?? "");
        }
        return string.Join("\n", parts);
    }

    private static int Int(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n)
            ? n
            : 0;

    /// <summary>
    /// The turn's USD cost: the sum over every message Pi produced, because a turn
    /// that called tools produces several and only their sum is what the turn cost —
    /// the same reason the token counts above are summed rather than taken from the
    /// last message.
    /// </summary>
    /// <param name="priced">Whether the active model had a price on file. Pi reports
    /// a cost either way, computed from the zeroes it was registered with, so without
    /// this flag an unpriced model would read as costing exactly nothing.</param>
    internal static double? SumTurnCost(JsonElement root, bool priced)
    {
        if (!priced) return null;
        if (!root.TryGetProperty("messages", out var messages) || messages.ValueKind != JsonValueKind.Array)
            return null;

        var total = 0d;
        foreach (var message in messages.EnumerateArray())
        {
            if (message.ValueKind != JsonValueKind.Object) continue;
            if (!message.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
                continue;
            total += ReadCostTotal(usage);
        }
        return total;
    }

    /// <summary>One message's USD cost, as Pi's <c>calculateCost</c> left it on the
    /// usage block. Pi already summed its own input / output / cache components into
    /// <c>total</c>; re-adding them here would double-count.</summary>
    private static double ReadCostTotal(JsonElement usage) =>
        usage.TryGetProperty("cost", out var cost) && cost.ValueKind == JsonValueKind.Object
        && cost.TryGetProperty("total", out var v) && v.ValueKind == JsonValueKind.Number
        && v.TryGetDouble(out var n)
            ? n
            : 0;

    /// <summary>Retiring a provider drops the sidecars shaped for it. The runtime
    /// itself outlives every provider — it is shared — so this deliberately does
    /// not tear it down.</summary>
    public ValueTask DisposeAsync() => new(_runtime.RetireSpecAsync(_config.Spec));
}

/// <summary>Static config for the provider: identity, models, and the shape of the
/// sidecar it needs. <see cref="ResolveCreds"/> is called per request so the
/// account-quota JWT (or a BYOK key) can be supplied live by the DI wiring.</summary>
public sealed record PiWorkProviderConfig(
    string ProviderId,
    string DisplayName,
    IReadOnlyList<ProviderModel> Models,
    PiSidecarSpec Spec,
    Func<ChatRequest, PiProviderCreds> ResolveCreds,
    bool BuiltinSearch = false);

/// <summary>Per-request billing target. Account-quota → the MolaGPT relay URL +
/// the live account JWT; BYOK → the user's own chat endpoint + key. Neither the
/// URL nor the token reaches the sidecar: both are consumed by
/// <see cref="PiWorkLlmShim"/> inside the desktop process.</summary>
/// <param name="Endpoint">Absolute URL of the real chat-completions endpoint.</param>
/// <param name="TokenProvider">Resolves the bearer token at request time, so a
/// rotating account JWT is always current without respawning the sidecar.</param>
/// <param name="DropBodyKeys">Request-body keys this endpoint rejects outright.
/// See <see cref="PiEndpointQuirks"/> for why the sidecar cannot work these out
/// for itself.</param>
/// <param name="StreamOnly">The endpoint answers streamed requests only, so a
/// one-shot call has to stream too.</param>
/// <param name="AdaptBody">Last change to an agent request before it leaves, for
/// an endpoint that takes a different shape of the same API.</param>
/// <param name="ResponseReceived">Sees each upstream response, for figures the
/// endpoint reports in headers.</param>
public sealed record PiProviderCreds(
    string Endpoint,
    Func<CancellationToken, Task<string?>> TokenProvider,
    string Model,
    string Api = "openai-completions",
    bool Reasoning = false,
    Action<string?>? OnUnauthorized = null,
    IReadOnlyList<KeyValuePair<string, string>>? Headers = null,
    IReadOnlyDictionary<string, JsonElement>? ExtraBody = null,
    PiWorkLlmShim.AuthStyle Auth = PiWorkLlmShim.AuthStyle.Bearer,
    IReadOnlyList<string>? DropBodyKeys = null,
    PiWorkLlmShim.TargetPathMode PathMode = PiWorkLlmShim.TargetPathMode.Fixed,
    bool StreamOnly = false,
    Action<System.Text.Json.Nodes.JsonObject>? AdaptBody = null,
    Action<HttpResponseMessage>? ResponseReceived = null);
