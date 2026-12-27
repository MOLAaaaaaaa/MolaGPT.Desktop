using System.Globalization;
using System.Text;
using MolaGPT.Core.Chat;
using MolaGPT.Core.Chat.Agents.Pi;
using MolaGPT.Core.Models;
using MolaGPT.Storage;
using MolaGPT.Storage.Repositories;

namespace MolaGPT.ViewModels.Services;

/// <summary>
/// Generates a better title for the first completed turn of a local conversation.
/// BYOK conversations stay on the user's own provider; Work conversations use the
/// authenticated MolaGPT title endpoint supplied by the desktop host.
/// </summary>
public sealed class ConversationTitleService
{
    public const string AutoTitleEnabledKey = "auto_title_enabled";
    public const string TitleProviderIdKey = "auto_title_provider_id";
    public const string TitleModelIdKey = "auto_title_model_id";

    private static readonly TimeSpan GenerationTimeout = TimeSpan.FromSeconds(30);

    private readonly ConversationRepository _conversations;
    private readonly MessageRepository _messages;
    private readonly ProviderRegistry _providers;
    private readonly SettingsRepository _settings;
    private readonly Func<HttpClient> _httpFactory;
    private readonly Func<string, string, CancellationToken, Task<string?>>? _generateMolaGptTitle;
    private readonly Action<string>? _log;

    public ConversationTitleService(
        ConversationRepository conversations,
        MessageRepository messages,
        ProviderRegistry providers,
        SettingsRepository settings,
        Func<HttpClient> httpFactory,
        Func<string, string, CancellationToken, Task<string?>>? generateMolaGptTitle = null,
        Action<string>? log = null)
    {
        _conversations = conversations;
        _messages = messages;
        _providers = providers;
        _settings = settings;
        _httpFactory = httpFactory;
        _generateMolaGptTitle = generateMolaGptTitle;
        _log = log;
    }

    /// <summary>
    /// Returns the generated title when it was committed, otherwise <see langword="null"/>.
    /// Failures are deliberately silent: the first-message fallback remains a useful title.
    /// </summary>
    public async Task<string?> GenerateAsync(string conversationId, CancellationToken ct = default)
    {
        return await GenerateAsync(conversationId, null, null, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Generates using the provider/model that actually served the completed turn.
    /// Those values are captured by the composer so a mode switch during streaming
    /// cannot accidentally move BYOK content across the MolaGPT account boundary.
    /// </summary>
    public async Task<string?> GenerateAsync(
        string conversationId,
        string? turnProviderId,
        string? turnModelId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(conversationId) || !IsEnabled()) return null;

        try
        {
            var original = _conversations.Get(conversationId);
            if (original is null || original.DeletedAt is not null) return null;
            var providerId = string.IsNullOrWhiteSpace(turnProviderId)
                ? original.ProviderId
                : turnProviderId;
            var modelId = string.IsNullOrWhiteSpace(turnModelId)
                ? original.ModelId
                : turnModelId;
            if (string.Equals(providerId, MolaGptProviderIds.Proxy, StringComparison.OrdinalIgnoreCase))
                return null;

            var rows = _messages.List(conversationId);
            if (IsImageWorkbenchConversation(rows)) return null;

            var window = BuildWindow(rows);
            var firstUser = window.FirstOrDefault(message => message.Role == ChatMessage.RoleUser)?.Text;
            var lastAssistant = window.LastOrDefault(message => message.Role == ChatMessage.RoleAssistant)?.Text;
            if (string.IsNullOrWhiteSpace(firstUser) || string.IsNullOrWhiteSpace(lastAssistant))
                return null;
            // The fallback title comes from the conversation's first question, which a
            // conversation that starts with several exchanges has outside the window.
            var firstStored = rows.First(message =>
                string.Equals(message.Role, ChatMessage.RoleUser, StringComparison.OrdinalIgnoreCase)).Content;
            if (!string.Equals(
                    original.Title,
                    ConversationTitleText.GenerateTitle(firstStored),
                    StringComparison.Ordinal))
            {
                // A non-fallback title means the user (or another source) already
                // named the conversation before this background task began.
                return null;
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(GenerationTimeout);

            string? title;
            if (string.Equals(providerId, MolaGptProviderIds.LocalTools, StringComparison.OrdinalIgnoreCase))
            {
                if (_generateMolaGptTitle is null) return null;
                title = await _generateMolaGptTitle(firstUser, lastAssistant, timeoutCts.Token)
                    .ConfigureAwait(false);
            }
            else
            {
                var target = ResolveByokTarget(providerId, modelId);
                if (target is null) return null;

                var prompt = BuildPrompt(
                    window,
                    CultureInfo.CurrentUICulture.DisplayName);
                var raw = await RequestByokTitleAsync(
                        target.Value.Provider,
                        target.Value.Model,
                        prompt,
                        _httpFactory,
                        timeoutCts.Token)
                    .ConfigureAwait(false);
                title = ConversationTitleText.CleanGeneratedTitle(raw);
            }

            if (string.IsNullOrWhiteSpace(title)
                || string.Equals(title, original.Title, StringComparison.Ordinal))
            {
                return null;
            }

            // The request may take several seconds. Preserve a title the user edited
            // while it was in flight, and never resurrect a deleted conversation.
            var latest = _conversations.Get(conversationId);
            if (latest is null
                || latest.DeletedAt is not null
                || !string.Equals(latest.Title, original.Title, StringComparison.Ordinal))
            {
                return null;
            }

            _conversations.Rename(
                conversationId,
                title,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            return title;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            // Not surfaced to the user — the first-message fallback is still a
            // usable title — but it has to leave a trace. A provider that rejects
            // the request (a reasoning level it does not accept, an expired key)
            // is otherwise indistinguishable from "the model chose not to rename
            // this", and every conversation just keeps its fallback title forever.
            _log?.Invoke(
                $"[title] {turnProviderId ?? "?"}/{turnModelId ?? "?"} 生成标题失败：{ex.Message}");
            return null;
        }
    }

    private bool IsEnabled() =>
        !bool.TryParse(_settings.Get(AutoTitleEnabledKey), out var enabled) || enabled;

    private (IChatProvider Provider, ProviderModel Model)? ResolveByokTarget(
        string? conversationProviderId,
        string? conversationModelId)
    {
        var configuredProviderId = _settings.Get(TitleProviderIdKey);
        var configuredModelId = _settings.Get(TitleModelIdKey);
        var configured = FindPrivateTarget(configuredProviderId, configuredModelId);
        if (configured is not null) return configured;

        return FindPrivateTarget(conversationProviderId, conversationModelId);
    }

    private (IChatProvider Provider, ProviderModel Model)? FindPrivateTarget(
        string? providerId,
        string? modelId)
    {
        if (string.IsNullOrWhiteSpace(providerId) || string.IsNullOrWhiteSpace(modelId))
            return null;

        var target = _providers.FindModel(providerId, modelId);
        if (target is null) return null;

        // A stale/manually-edited setting must never route BYOK conversation text
        // through either MolaGPT account provider.
        if (MolaGptProviderIds.IsMolaGptAccount(target.Value.Provider.Id)
            || target.Value.Provider.Kind is ProviderKind.MolaGptProxy or ProviderKind.ExternalAgent)
        {
            return null;
        }

        return target;
    }

    /// <summary>
    /// Naming a conversation is not a conversation. It goes out as one plain HTTP
    /// call rather than through the provider's streaming path, so it never starts
    /// an agent runtime — which for the agent providers meant a sidecar spawn and
    /// teardown (measured ~2.7s and ~95MB) to produce a dozen characters.
    /// </summary>
    private static async Task<string> RequestByokTitleAsync(
        IChatProvider provider,
        ProviderModel model,
        string prompt,
        Func<HttpClient> httpFactory,
        CancellationToken ct)
    {
        if (provider is not IOneShotTarget describable
            || describable.DescribeOneShot(model.Id) is not { } target)
        {
            return string.Empty;
        }

        var client = new OneShotCompletionClient(httpFactory());
        var text = await client.CompleteAsync(
            target,
            model,
            [new ChatMessage(ChatMessage.RoleUser, prompt)],
            // Deliberately uncapped rather than "a title is short, so cap it low":
            // on a model whose reasoning cannot be switched off, thinking tokens
            // count against the same budget and a tight cap truncates the answer
            // before the title is ever emitted.
            maxTokens: null,
            useThinking: false,
            ct: ct).ConfigureAwait(false);

        return text.Length > TitleMaxChars ? text[..TitleMaxChars] : text;
    }

    private const int TitleMaxChars = 4096;

    private const int MaxMessages = 6;
    private const int MaxCharsPerMessage = 500;
    private const int MaxTotalChars = 3000;

    private static IReadOnlyList<ConversationTitleMessage> BuildWindow(
        IReadOnlyList<MessageRow> messages)
    {
        var picked = new List<ConversationTitleMessage>(MaxMessages);
        var total = 0;

        for (var index = messages.Count - 1; index >= 0; index--)
        {
            if (picked.Count >= MaxMessages || total >= MaxTotalChars) break;

            var message = messages[index];
            if (!string.Equals(message.Role, ChatMessage.RoleUser, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(message.Role, ChatMessage.RoleAssistant, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var text = ChatMessageText.StripSystemHints(message.Content);
            if (string.IsNullOrWhiteSpace(text)) continue;
            if (text.Length > MaxCharsPerMessage) text = text[..MaxCharsPerMessage];

            picked.Add(new ConversationTitleMessage(message.Role.ToLowerInvariant(), text));
            total += text.Length;
        }

        picked.Reverse();
        return picked;
    }

    private static bool IsImageWorkbenchConversation(IReadOnlyList<MessageRow> messages) =>
        messages.Any(message =>
            message.Meta?.Contains("\"image_workbench\"", StringComparison.OrdinalIgnoreCase) == true);

    private static string BuildPrompt(
        IReadOnlyList<ConversationTitleMessage> messages,
        string locale)
    {
        var content = string.Join("\n\n", messages.Select(message =>
            $"{(message.Role == ChatMessage.RoleAssistant ? "Assistant" : "User")}: {message.Text}"));

        return $$"""
            我会在 <content> 块里给你一段对话内容。
            请把这段用户与助手的对话总结成一个简短标题。
            1. 标题语言与用户的主要语言保持一致
            2. 不要使用标点符号或其他特殊符号
            3. 直接回复标题本身，不要任何前缀、引号或解释
            4. 使用 {{locale}} 语言总结
            5. 标题不超过 12 个字

            <content>
            {{content}}
            </content>
            """;
    }

    private sealed record ConversationTitleMessage(string Role, string Text);
}
