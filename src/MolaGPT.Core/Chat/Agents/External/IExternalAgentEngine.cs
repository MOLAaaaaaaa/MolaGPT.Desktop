using MolaGPT.Core.Chat.Tools;
using MolaGPT.Core.Models;

namespace MolaGPT.Core.Chat.Agents.External;

/// <summary>One agent program, driven over its own protocol.</summary>
internal interface IExternalAgentEngine : IAsyncDisposable
{
    /// <summary>Look the program up and ask it about its sign-in and models.</summary>
    Task<(ExternalAgentStatus Status, IReadOnlyList<ProviderModel> Models)> ProbeAsync(CancellationToken ct);

    /// <summary>Carry the run through. On cancellation the agent is interrupted first,
    /// so that the next run finds it idle.</summary>
    Task RunAsync(ExternalAgentRun run, CancellationToken ct);

    /// <summary>Hand a message to the turn in progress, or queue it when the agent
    /// cannot take one right now.</summary>
    void Steer(ExternalAgentRun run, InjectedMessageDelta message);

    /// <summary>Take back a steer the agent has not read.</summary>
    Task<bool> WithdrawSteerAsync(ExternalAgentRun run, InjectedMessageDelta message, CancellationToken ct);

    /// <summary>Apply a mode picked while the run is going. False when the turn in
    /// progress cannot take it on any more and it starts with the next one.</summary>
    Task<bool> ApplyModeAsync(ExternalAgentRun run, ToolPermissionMode mode, CancellationToken ct);

    /// <summary>Newest first, so the caller can stop once it has enough eligible sessions.</summary>
    IAsyncEnumerable<ExternalAgentSession> ListSessionsAsync(string folder, CancellationToken ct);

    Task<IReadOnlyList<ExternalAgentHistoryMessage>> ReadSessionAsync(string folder, string sessionId, CancellationToken ct);
}
