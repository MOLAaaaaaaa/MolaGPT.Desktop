namespace MolaGPT.Core.Remote;

/// <summary>
/// Which conversation the tool call now asking for approval belongs to.
///
/// Set where a tool call enters the tool host and read where approval is asked
/// for, without threading a conversation id through every request type in
/// between. Flows with the call across awaits and nowhere else.
/// </summary>
public static class ApprovalScope
{
    private sealed class Scope(string? id, bool delegated)
    {
        public string? Id => id;
        public bool Delegated => delegated;
        public string? Note;
    }
    private static readonly AsyncLocal<Scope?> Current = new();

    public static string? ConversationId => Current.Value?.Id;
    public static bool Delegated => Current.Value?.Delegated == true;
    public static string? DenialNote
    {
        get => Current.Value?.Note;
        set { if (Current.Value is { } scope) scope.Note = value?.Trim(); }
    }

    public static IDisposable Enter(string? conversationId, bool delegated = false)
    {
        var previous = Current.Value;
        Current.Value = new(conversationId, delegated);
        return new Exit(previous);
    }

    private sealed class Exit(Scope? previous) : IDisposable
    {
        public void Dispose() => Current.Value = previous;
    }
}

public static class RemoteApprovalDecisions
{
    public const string Once = "once";
    public const string Session = "session";
    public const string Deny = "deny";
    /// <summary>A plan accepted, its steps approved as they come.</summary>
    public const string Plan = "plan";
    /// <summary>A plan accepted, its steps reviewed automatically.</summary>
    public const string PlanAuto = "plan_auto";
}

/// <summary>An approval as a phone shows it. Only what is needed to decide: the
/// full arguments stay on the desktop.</summary>
/// <param name="Changes">Files an external agent wants to change.</param>
/// <param name="SessionGrant">The wording of <see cref="RemoteApprovalDecisions.Session"/>
/// where it does not cover the tool itself.</param>
/// <param name="Clipped">The command or arguments go on beyond what is shown.</param>
public sealed record RemoteApprovalPrompt(
    string RequestId,
    string ConversationId,
    string Kind,
    string ToolName,
    string DisplayName,
    string? Summary,
    string? ArgumentsPreview,
    string? CodePreview,
    string? ResolvedPath,
    IReadOnlyList<string> Capabilities,
    IReadOnlyList<string> Options,
    long CreatedAtMs,
    System.Text.Json.Nodes.JsonArray? Changes = null,
    string? SessionGrant = null,
    bool Clipped = false);

/// <summary>
/// One approval offered to paired phones. Whichever side answers first decides;
/// the other is told it is settled.
/// </summary>
public interface IRemoteApprovalTicket
{
    /// <summary>The phone's decision, one of <see cref="RemoteApprovalDecisions"/>.</summary>
    Task<string> Answer { get; }

    /// <summary>The desktop dialog answered first.</summary>
    void SettleOnDesktop(string decision);

    /// <summary>Nobody needs the answer any more: the turn stopped.</summary>
    void Abandon();
}

/// <summary>Where the approval service offers a request to phones.</summary>
public interface IRemoteApprovalChannel
{
    /// <summary>
    /// Offer <paramref name="prompt"/> to paired phones, or return null when no
    /// phone should be asked: remote control is off, nothing is paired, or nobody
    /// on a phone has reason to be watching this conversation.
    /// </summary>
    IRemoteApprovalTicket? Offer(RemoteApprovalPrompt prompt, bool desktopVisible);
}
