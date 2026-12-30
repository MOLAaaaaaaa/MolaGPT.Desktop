using MolaGPT.Core.Chat.Tools;
using MolaGPT.Core.Chat.Tasks;
using MolaGPT.Core.Models;

namespace MolaGPT.Core.Chat.Agents.External;

public enum ExternalAgentKind
{
    ClaudeCode,
    Codex,
    DeepSeek,
    Antigravity
}

public sealed record ExternalAgentInfo(ExternalAgentKind Kind, string Id, string Name, string Key,
    string Command, string InstallUrl, string Login);

public sealed record ExternalAgentFeatures(bool PlanMode = true, bool AutoReview = true,
    bool ForkFromMessage = true, bool TerminalSessions = true, bool RetryAfterFirst = true);

public static class ExternalAgents
{
    public const string ClaudeCodeProviderId = "external-agent-claude-code";
    public const string CodexProviderId = "external-agent-codex";
    public const string DeepSeekProviderId = "external-agent-deepseek";
    public const string AntigravityProviderId = "external-agent-antigravity";
    public const string DefaultModelId = "default";

    public static IReadOnlyList<ExternalAgentInfo> All { get; } =
    [
        new(ExternalAgentKind.Codex, CodexProviderId, "Codex", "codex", "codex",
            "https://developers.openai.com/codex/cli", "在终端运行 codex login 完成登录"),
        new(ExternalAgentKind.ClaudeCode, ClaudeCodeProviderId, "Claude Code", "claude", "claude",
            "https://code.claude.com/docs/en/setup", "在终端运行 claude 完成登录"),
        new(ExternalAgentKind.DeepSeek, DeepSeekProviderId, "DeepSeek Harness", "deepseek", "dsh",
            "https://github.com/deepseek-ai/deepseek-harness", "请在 DeepSeek Harness 登录或配置 API Key"),
        new(ExternalAgentKind.Antigravity, AntigravityProviderId, "Antigravity", "antigravity", "agy",
            "https://antigravity.google/docs/getting-started/?tab=cli", "在终端运行 agy login 完成登录")
    ];

    public static ExternalAgentInfo Info(ExternalAgentKind kind) => All.First(a => a.Kind == kind);
    public static string ProviderIdOf(ExternalAgentKind kind) => Info(kind).Id;
    public static string NameOf(ExternalAgentKind kind) => Info(kind).Name;
    public static bool IsExternal(string? providerId) => All.Any(a => a.Id == providerId);
    public static string? NameOfProvider(string? providerId) => All.FirstOrDefault(a => a.Id == providerId)?.Name;
    public static bool IsBatch(string key) => All.Any(a => key.StartsWith(a.Key + ":", StringComparison.Ordinal));
}

// Claude Code materializes a fork only when it receives the first message.
public sealed record ClaudeFork(string SourceDirectory, string SessionId, string MessageId);

/// <summary>What a conversation keeps about the external agent it runs on.</summary>
public sealed class ExternalAgentState
{
    /// <summary>The agent's own session: the Claude Code session id or Codex thread id.</summary>
    public string? SessionId { get; set; }
    public ClaudeFork? PendingFork { get; set; }
    public ToolPermissionMode ApprovalMode { get; set; }
    public bool PlanMode { get; set; }
    public string? ReasoningEffort { get; set; }
}

/// <summary>How one turn is to be run, taken from the conversation when it is sent.</summary>
/// <param name="AttachmentRoot">The folder the turn's file attachments were copied to.</param>
public sealed record ExternalAgentTurnOptions(
    string WorkingDirectory,
    string? SessionId,
    ToolPermissionMode ApprovalMode,
    bool PlanMode,
    string? AttachmentRoot = null,
    ClaudeFork? PendingFork = null,
    AgentMcpEndpoint? Mcp = null,
    ToolPermissionMode? Ceiling = null);

/// <summary>Something the run changed about the conversation's agent state. Only the
/// fields that changed are set.</summary>
public sealed record ExternalAgentStateDelta(
    string? SessionId = null,
    ToolPermissionMode? ApprovalMode = null,
    bool? PlanMode = null,
    string? ReasoningEffort = null,
    ClaudeFork? PendingFork = null);

public enum ExternalAgentAvailability
{
    Unknown,
    NotInstalled,
    SignedOut,
    Ready,
    Failed
}

public sealed record ExternalAgentStatus(
    ExternalAgentAvailability Availability,
    string? Version = null,
    string? ExecutablePath = null,
    string? Error = null);

/// <summary>A session of the agent found on disk, started outside MolaGPT.</summary>
public sealed record ExternalAgentSession(
    ExternalAgentKind Agent,
    string Id,
    string Title,
    DateTimeOffset UpdatedAt);

/// <summary>One message of an imported session.</summary>
public sealed record ExternalAgentHistoryMessage(
    string Role,
    string Text,
    string? Thinking,
    IReadOnlyList<ToolCallDelta> Tools,
    DateTimeOffset? CreatedAt,
    string? AgentMessageId = null)
{
    /// <summary>What such a thread did, its text and tool calls in the order they came.</summary>
    public static IReadOnlyList<AgentActivity> Activities(IEnumerable<ExternalAgentHistoryMessage> messages)
    {
        var items = new List<AgentActivity>();
        void Text(string kind, string text)
        {
            if (!string.IsNullOrWhiteSpace(text)) items.Add(new($"{items.Count}", kind, kind == "task" ? "任务" : "回复", "completed", text, null, 1));
        }
        foreach (var message in messages)
        {
            var at = 0;
            foreach (var tool in message.Tools.OrderBy(t => t.ContentOffset ?? 0))
            {
                var next = Math.Clamp(tool.ContentOffset ?? 0, at, message.Text.Length);
                Text("text", message.Text[at..next]);
                at = next;
                items.Add(new($"{items.Count}", "tool", string.Empty, tool.Status, string.Empty, [tool], 1));
            }
            Text(message.Role == ChatMessage.RoleUser ? "task" : "text", message.Text[at..]);
        }
        return items;
    }
}

public enum AgentApprovalKind
{
    Command,
    FileChange,
    Tool,
    Plan
}

/// <param name="SessionGrant">What "allow for this conversation" would cover, or null
/// when the agent offers no such grant for this request.</param>
public sealed record AgentApprovalRequest(
    string Id,
    string ConversationId,
    AgentApprovalKind Kind,
    string AgentName,
    string? Command = null,
    string? WorkingDirectory = null,
    IReadOnlyList<AgentFileChange>? Changes = null,
    string? ToolName = null,
    string? ArgumentsJson = null,
    string? Plan = null,
    string? Reason = null,
    string? SessionGrant = null,
    bool AllowPlanAuto = true)
{
    public string? SessionGrantLabel => SessionGrant is not { Length: > 0 } grant ? null
        : char.IsAscii(grant[0]) ? $"本对话内允许 {grant}" : $"本对话内允许{grant}";
}

public enum AgentApprovalDecision
{
    AllowOnce,
    AllowSession,
    Deny,
    /// <summary>Plan accepted, carried out under <see cref="ToolPermissionMode.Approval"/>.</summary>
    ApprovePlan,
    /// <summary>Plan accepted, carried out under <see cref="ToolPermissionMode.AutoReview"/>.</summary>
    ApprovePlanAutoReview
}

/// <param name="Note">With <see cref="AgentApprovalDecision.Deny"/>: what the agent
/// should do instead. Without one a denial ends the turn.</param>
public sealed record AgentApprovalAnswer(AgentApprovalDecision Decision, string? Note = null);

/// <summary>The app side of a run: whatever the agent has to wait for a person to answer.</summary>
public interface IExternalAgentHost
{
    Task<AgentApprovalAnswer> ApproveAsync(AgentApprovalRequest request, CancellationToken ct);

    Task<UserQuestionResult> AskAsync(
        string conversationId, IReadOnlyList<UserQuestion> questions, CancellationToken ct);
}

/// <summary>A failure worded for the user.</summary>
public sealed class ExternalAgentException(string message, Exception? inner = null) : Exception(message, inner);
