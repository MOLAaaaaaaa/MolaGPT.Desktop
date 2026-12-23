using MolaGPT.Core.Chat;
using MolaGPT.ViewModels;

namespace MolaGPT.App.Views;

public partial class MainWindow
{
    private const string ProjectNotificationKey = "project";

    private async Task<ProjectItemViewModel?> AddProjectAsync()
    {
        if (await ProjectWindow.PickFoldersAsync(this) is not [var path]) return null;
        try { return _chat.Projects!.Add(path); }
        catch (InvalidOperationException ex)
        {
            _notifications.Error("无法使用这个文件夹", ex.Message, ProjectNotificationKey);
            return null;
        }
    }

    private async void OnProjectFolderRequested(object? sender, EventArgs e)
    {
        if (await AddProjectAsync() is { } project && _composer.CanChooseProject)
            _chat.ActiveProjectId = project.Id;
    }

    private async Task<bool> RelocateProjectAsync(ProjectItemViewModel project)
    {
        if (!await Confirm.AskAsync(this, "无法访问项目文件夹",
                $"请重新选择「{project.Name}」的文件夹。\n{project.Path}", "重新选择")
            || await ProjectWindow.PickFoldersAsync(this) is not [var path]) return false;
        try
        {
            _chat.Projects!.Update(project, project.Name, [path, .. project.Folders.Skip(1)]);
            _chat.RefreshArtifacts();
            return true;
        }
        catch (InvalidOperationException ex)
        {
            _notifications.Error("无法使用这个文件夹", ex.Message, ProjectNotificationKey);
            return false;
        }
    }

    private async void OnNewProjectConversationRequested(object? sender, ProjectItemViewModel project)
    {
        if (!_main.TrySwitchMode(AppMode.Work))
        {
            if (!await _agentRuntime.EnsureUsableAsync())
            {
                _agentRuntime.OfferInstall(OpenProviderSettings);
                return;
            }
            if (!_main.TrySwitchMode(AppMode.Work))
            {
                OpenProviderSettings();
                return;
            }
        }
        NewConversation();
        _chat.ActiveProjectId = project.Id;
    }

    private async void OnRemoveProjectRequested(object? sender, ProjectItemViewModel project)
    {
        if (!await Confirm.AskAsync(this, $"移除项目「{project.Name}」",
                "对话将移至对话列表，仍可访问原文件夹。移除项目不会删除文件。", "移除")) return;
        _chat.Projects!.Remove(project);
        if (_composer.CanChooseProject && _chat.ActiveProject == project) _chat.ActiveProjectId = null;
    }

    private async void OnEditProjectRequested(object? sender, ProjectItemViewModel project)
    {
        if (await new ProjectWindow().ShowForAsync(_chat.Projects!, project, _memory, _notifications, this))
            _chat.RefreshArtifacts();
    }
}
