using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MolaGPT.Core.Chat.Agents.External;

namespace MolaGPT.ViewModels;

/// <summary>The settings page of external agents: what was found on this computer.</summary>
public sealed partial class ExternalAgentsViewModel : ObservableObject
{
    public ExternalAgentsViewModel(IEnumerable<ExternalAgentProvider> agents, Action<Action> dispatch) =>
        Agents = agents.Select(agent => new ExternalAgentItemViewModel(agent, dispatch)).ToArray();

    public IReadOnlyList<ExternalAgentItemViewModel> Agents { get; }

    [RelayCommand]
    private async Task RefreshAsync(CancellationToken ct)
    {
        try
        {
            await Task.WhenAll(Agents.Select(item => item.Agent.RefreshAsync(ct)));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // A superseded probe is not a failure to rethrow on the UI thread.
        }
    }
}

public sealed class ExternalAgentItemViewModel : ObservableObject
{
    public ExternalAgentItemViewModel(ExternalAgentProvider agent, Action<Action> dispatch)
    {
        Agent = agent;
        agent.Changed += _ => dispatch(() => OnPropertyChanged(string.Empty));
    }

    public ExternalAgentProvider Agent { get; }
    public string Name => Agent.DisplayName;
    public string StatusText => Describe(Agent.Status);
    public string? Detail => Agent.Status.Availability switch
    {
        ExternalAgentAvailability.Ready => Agent.Status.ExecutablePath,
        ExternalAgentAvailability.SignedOut => ExternalAgents.Info(Agent.Agent).Login,
        ExternalAgentAvailability.Failed => Agent.Status.Error,
        _ => null
    };
    public bool HasDetail => !string.IsNullOrEmpty(Detail);
    public bool IsReady => Agent.Status.Availability == ExternalAgentAvailability.Ready;
    public bool IsNotInstalled => Agent.Status.Availability == ExternalAgentAvailability.NotInstalled;
    public string InstallUrl => ExternalAgents.Info(Agent.Agent).InstallUrl;

    public static string Describe(ExternalAgentStatus status) => status.Availability switch
    {
        ExternalAgentAvailability.Ready => status.Version is { Length: > 0 } version ? $"可用 · {version}" : "可用",
        ExternalAgentAvailability.NotInstalled => "未安装",
        ExternalAgentAvailability.SignedOut => "未登录",
        ExternalAgentAvailability.Failed => "检测失败",
        _ => "正在检测"
    };
}
