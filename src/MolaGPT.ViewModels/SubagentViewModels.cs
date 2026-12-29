using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using MolaGPT.Core.Chat;
using MolaGPT.Core.Chat.Agents.External;
using MolaGPT.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MolaGPT.Core.Chat.Tasks;

namespace MolaGPT.ViewModels;

public sealed partial class SubagentViewModel : ObservableObject, IDisposable
{
    private readonly AgentHandle? _agent;
    private readonly string? _serverId;
    private JsonObject? _server;
    private string? _serverReport;
    private readonly Action<string>? _stop;
    private AgentTask? _task;

    public SubagentViewModel(AgentHandle agent, Action<string> stop)
    {
        _agent = agent;
        _stop = stop;
    }

    public SubagentViewModel(string id, JsonObject agent, Action<string>? stop = null)
    {
        _stop = stop;
        _serverId = id;
        UpdateServer(agent);
    }

    public string? ConversationId { get; init; }
    [ObservableProperty] private Storage.Repositories.DispatchCard? _dispatch;
    public bool CanStopDispatch => ConversationId is not null && _server?["can_stop"]?.GetValue<bool>() == true;
    public bool IsServer => _serverId is not null;
    public bool CanStop => _stop is not null && IsRunning && (!IsServer || _server?["background"]?.GetValue<bool>() == true);
    public string Id => _serverId ?? _agent!.Id;
    public string Label => _server is { } agent ? ServerSubagents.Text(agent, "label") : _agent!.Label;
    public string? ExternalChildId => (_serverId?.StartsWith("server:codex:", StringComparison.Ordinal) == true
        || _serverId?.StartsWith("server:claude:", StringComparison.Ordinal) == true) && _server is not null
        ? ServerSubagents.Text(_server, "id") : null;
    public string Model => _server is { } agent ? ServerSubagents.Text(agent, "model") : _agent!.ModelId;
    [ObservableProperty] private bool _loadingHistory;
    [ObservableProperty] private string? _historyError;
    private int _readVersion;

    internal async Task ReadExternalAsync(ExternalThread thread, string child, CancellationToken ct)
    {
        var version = ++_readVersion;
        LoadingHistory = true;
        HistoryError = null;
        try
        {
            var (messages, status) = await thread.Provider.ReadChildAsync(thread.SessionId, thread.Folder, child, ct);
            if (ct.IsCancellationRequested || version != _readVersion) return;
            if (_server is { } snapshot && ServerSubagents.Text(snapshot, "status") is "history" or "unknown"
                && status is "completed" or "failed" or "interrupted")
            {
                var updated = (JsonObject)snapshot.DeepClone();
                updated["status"] = status == "interrupted" ? "stopped" : status;
                UpdateServer(updated);
            }
            ClearActivity();
            foreach (var activity in ExternalAgentHistoryMessage.Activities(messages))
                Activity.Add(new SubagentActivityViewModel(activity, false));
            OnPropertyChanged(nameof(HasActivity));
            if (!HasActivity) HistoryError = IsRunning ? "等待子代理回复…" : "暂无回复";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is ExternalAgentException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            if (version == _readVersion) HistoryError = ex.Message;
        }
        finally
        {
            if (version == _readVersion) LoadingHistory = false;
        }
    }

    public string Subtitle => _server is { } agent
        ? string.Join(" · ", new[] { Model, ElapsedText, ReadInteger(agent, "tools") is > 0 and var calls ? $"工具调用 {calls} 次" : "" }
            .Where(text => text.Length > 0))
        : Model;
    public bool IsRunning => _server is { } agent ? ServerSubagents.Text(agent, "status") == "running" : _task?.IsRunning == true;
    public bool IsCompleted => _server is { } agent ? ServerSubagents.Text(agent, "status") == "completed" : _task?.Status == AgentTaskStatus.Completed;
    public bool IsFailed => _server is { } agent ? ServerSubagents.Text(agent, "status") is "failed" or "timeout" or "rejected" : _task?.Status == AgentTaskStatus.Failed;
    public string StatusText => _server is { } agent ? ServerSubagents.Status(agent) : _task?.Status switch
    {
        AgentTaskStatus.Running => "运行中", AgentTaskStatus.Completed => "已完成",
        AgentTaskStatus.Failed => "失败", AgentTaskStatus.Cancelled => "已停止",
        AgentTaskStatus.Interrupted => "已中断", _ => "等待中"
    };
    public string ElapsedText
    {
        get
        {
            if (_server is not { } agent)
                return _task is null || _task.IsRestored ? string.Empty : TaskTools.FormatElapsed(_task.Elapsed);
            var start = ReadInteger(agent, "started_at");
            if (start is null or < 0) return string.Empty;
            var end = ReadInteger(agent, "ended_at") ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (end < 0 || end > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()) return string.Empty;
            return TaskTools.FormatElapsed(TimeSpan.FromMilliseconds(Math.Max(0, end - start.Value)));
        }
    }

    private static long? ReadInteger(JsonObject agent, string name) =>
        agent[name] is JsonValue value && value.TryGetValue<long>(out var number) ? number : null;
    public string? FailureText => _server is { } agent ? ServerSubagents.Text(agent, "error") : _task?.Status == AgentTaskStatus.Failed ? _task.Report : null;
    public bool HasFailure => !string.IsNullOrWhiteSpace(FailureText);
    public string CurrentAction => !IsRunning ? string.Empty : _server is { } agent ? ServerSubagents.Text(agent, "step") : _agent!.RecentOutput.Replace('\n', ' ').Trim();
    public ObservableCollection<SubagentActivityViewModel> Activity { get; } = new();
    public bool HasActivity => Activity.Count > 0;

    public void UpdateServer(JsonObject agent)
    {
        if (ReferenceEquals(_server, agent)) return;
        if (_server is not null && ExternalChildId is not null && ServerSubagents.Text(agent, "status") == "history") return;
        var running = IsRunning;
        var stoppable = CanStopDispatch;
        _server = agent;
        if (stoppable != CanStopDispatch) OnPropertyChanged(nameof(CanStopDispatch));
        var report = ServerSubagents.Report(agent);
        var task = ServerSubagents.Text(agent, "task");
        var signature = task + "\n" + report;
        if (ExternalChildId is null && _serverReport != signature)
        {
            _serverReport = signature;
            ClearActivity();
            if (task.Length > 0) Activity.Add(new SubagentActivityViewModel(new AgentActivity("task", "task", "任务", "completed", task, null, 1), false));
            if (report.Length > 0) Activity.Add(new SubagentActivityViewModel(new AgentActivity("report", "text", "报告", "completed", report, null, 1), false));
        }
        foreach (var name in new[] { nameof(Label), nameof(Subtitle), nameof(Model), nameof(IsCompleted), nameof(IsFailed), nameof(StatusText), nameof(ElapsedText), nameof(FailureText), nameof(HasFailure), nameof(CurrentAction), nameof(HasActivity) })
            OnPropertyChanged(name);
        if (running != IsRunning) OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(CanStop));
    }

    public void UpdateTask(AgentTask? task)
    {
        _task = task;
        if (IsRunning)
        {
            Activity.LastOrDefault()?.ResumeStreaming();
        }
        else Activity.LastOrDefault()?.FinishStreaming();
        foreach (var activity in Activity) activity.SetOwnerRunning(IsRunning);
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(CanStop));
        OnPropertyChanged(nameof(IsCompleted));
        OnPropertyChanged(nameof(IsFailed));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(ElapsedText));
        OnPropertyChanged(nameof(FailureText));
        OnPropertyChanged(nameof(HasFailure));
        OnPropertyChanged(nameof(CurrentAction));
    }

    public void RefreshProgress() => OnPropertyChanged(nameof(CurrentAction));
    public void Tick()
    {
        OnPropertyChanged(nameof(ElapsedText));
        if (IsServer) OnPropertyChanged(nameof(Subtitle));
    }

    public void ApplyActivity(AgentActivity activity)
    {
        var existing = Activity.FirstOrDefault(item => item.Id == activity.Id);
        if (existing is not null)
        {
            existing.Apply(activity);
            return;
        }

        Activity.LastOrDefault()?.FlushBeforeNext();
        Activity.Add(new SubagentActivityViewModel(activity, IsRunning));
        OnPropertyChanged(nameof(HasActivity));
    }

    public void Dispose()
    {
        _readVersion++;
        ClearActivity();
    }

    private void ClearActivity()
    {
        foreach (var activity in Activity) activity.Message?.Dispose();
        Activity.Clear();
    }

    [RelayCommand]
    private void Stop()
    {
        if (IsRunning && (_task?.Id ?? ExternalChildId) is { } id) _stop?.Invoke(id);
    }
}

public sealed class SubagentActivityViewModel : ObservableObject
{
    private long _revision;

    public SubagentActivityViewModel(AgentActivity activity, bool running)
    {
        Id = activity.Id;
        IsText = activity.Kind == "text";
        IsThinking = activity.Kind == "thinking";
        IsTool = activity.Kind == "tool";
        IsTask = activity.Kind == "task";
        Label = activity.Label;
        TaskText = IsTask ? activity.Text : string.Empty;
        if (IsText || IsThinking)
        {
            Message = new MessageViewModel("assistant", activity.IsDelta ? string.Empty : activity.Text,
                DateTimeOffset.UtcNow) { IsStreaming = activity.IsDelta || running };
            if (activity.IsDelta)
            {
                Message.AppendDelta(activity.Text);
                Message.FlushPendingDelta();
            }
        }
        if (IsTool && activity.ToolDeltas is { Count: > 0 } tools)
        {
            Tool = new ToolCallViewModel(tools[0].Id, tools[0].Name);
            foreach (var tool in tools) Tool.Apply(tool);
        }
        _revision = activity.Revision;
        _ownerRunning = running;
    }

    public string Id { get; }
    public string Label { get; }
    public string TaskText { get; }
    public bool IsText { get; }
    public bool IsThinking { get; }
    public bool IsTool { get; }
    public bool IsTask { get; }
    public MessageViewModel? Message { get; }
    public ToolCallViewModel? Tool { get; }
    public string? RenderedMarkdown => Message?.IsStreaming == true ? null : Message?.Content;
    public string? ReportMarkdown => IsText ? RenderedMarkdown : null;

    // A stopped sub-agent can leave its last call marked running.
    private bool _ownerRunning;
    public bool ShowsSpinner => _ownerRunning && Tool?.IsInFlight == true;

    public void SetOwnerRunning(bool running)
    {
        if (_ownerRunning == running) return;
        _ownerRunning = running;
        OnPropertyChanged(nameof(ShowsSpinner));
    }

    public void Apply(AgentActivity activity)
    {
        if (activity.Revision <= _revision) return;
        _revision = activity.Revision;
        if (Message is not null)
        {
            if (activity.IsDelta)
            {
                Message.AppendDelta(activity.Text);
                Message.FlushPendingDelta();
            }
            else Message.ReplaceContent(activity.Text);
            if (!Message.IsStreaming) RefreshMarkdown();
        }
        if (activity.ToolDeltas is { } tools)
        {
            foreach (var tool in tools) Tool?.Apply(tool);
            OnPropertyChanged(nameof(ShowsSpinner));
        }
    }

    private void RefreshMarkdown()
    {
        OnPropertyChanged(nameof(RenderedMarkdown));
        OnPropertyChanged(nameof(ReportMarkdown));
    }

    public void FinishStreaming()
    {
        FlushBeforeNext();
    }

    public void FlushBeforeNext()
    {
        if (Message?.IsStreaming != true) return;
        Message.FlushPendingDelta();
        Message.IsStreaming = false;
        RefreshMarkdown();
    }

    public void ResumeStreaming()
    {
        if (Message is null || Message.IsStreaming) return;
        Message.IsStreaming = true;
        RefreshMarkdown();
    }
}
