namespace MolaGPT.Core.Chat.Agents;

/// <summary>
/// A provider whose turns are agent runs that can still take messages while they
/// are going: a steer (taken in after the current step) or a follow-up (once the
/// agent would stop).
/// </summary>
public interface IAgentRunProvider : IChatProvider
{
    /// <summary>Whether a turn is running for this conversation and can still take a
    /// queued message.</summary>
    bool CanEnqueue(string? conversationId);

    /// <summary>False when no turn is running or it has already settled; the caller
    /// then sends the text as an ordinary message instead.</summary>
    bool TryEnqueue(string? conversationId, string text, bool followUp, string? inputId = null);

    /// <summary>Take a queued message back out of the conversation's running turn.</summary>
    Task<QueueWithdrawal> TryWithdrawAsync(
        string? conversationId, string text, bool followUp, CancellationToken ct = default, string? inputId = null);
}

/// <summary>What became of a message taken back out of a running turn.</summary>
public enum QueueWithdrawal
{
    /// <summary>Removed from the queue before the agent read it.</summary>
    Withdrawn,

    /// <summary>The agent had already read it; the transcript shows it as sent.</summary>
    AlreadyTaken,

    /// <summary>No turn is running, so nothing will deliver it.</summary>
    TurnEnded,
}
