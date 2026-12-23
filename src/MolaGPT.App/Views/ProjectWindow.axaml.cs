using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using MolaGPT.Core.Chat;
using MolaGPT.Core.Chat.Tools;
using MolaGPT.Desktop.Services;
using MolaGPT.ViewModels;
using MolaGPT.ViewModels.Services;

namespace MolaGPT.App.Views;

public partial class ProjectWindow : MolaContentWindow
{
    private const string NotificationKey = "project";
    private ProjectListViewModel _projects = null!;
    private ProjectItemViewModel _project = null!;
    private ProjectMemoryViewModel _memory = null!;
    private NotificationCenter? _notifications;

    /// <summary>The project's folders besides the main one.</summary>
    private readonly ObservableCollection<string> _others = [];

    /// <summary>The instructions as read from the file; null when they cannot be edited.</summary>
    private string? _loaded;

    public ProjectWindow()
    {
        InitializeComponent();
        PART_Others.ItemsSource = _others;
        PART_AddFolder.Click += async (_, _) =>
        {
            foreach (var path in await PickFoldersAsync(this, allowMultiple: true))
            {
                if (!CanUse(path)) continue;
                var folder = WorkspaceScope.ResolveLinks(path)!;
                if (_others.Append(PART_Path.Text!).Any(other => WorkspaceScope.Covers(other, folder)))
                    _notifications?.Error("无法添加这个文件夹", "它已包含在项目的文件夹中。", NotificationKey);
                else
                    _others.Add(folder);
            }
        };
        PART_ChangeFolder.Click += async (_, _) =>
        {
            if (await PickFoldersAsync(this) is not [var path] || !CanUse(path)) return;
            PART_Path.Text = path;
            // Edits stay; saving then compares them with the file of the new folder.
            if (_loaded is null || PART_Instructions.Text == _loaded) LoadInstructions();
        };
        PART_Cancel.Click += (_, _) => Close(false);
        PART_Save.Click += async (_, _) => await SaveAsync();
    }

    public static async Task<IReadOnlyList<string>> PickFoldersAsync(Window owner, bool allowMultiple = false)
    {
        var folders = await owner.StorageProvider.OpenFolderPickerAsync(
            new FolderPickerOpenOptions { Title = "选择项目文件夹", AllowMultiple = allowMultiple });
        return folders.Select(folder => folder.TryGetLocalPath()).OfType<string>().ToArray();
    }

    private bool CanUse(string path)
    {
        if (ProjectListViewModel.Refusal(path) is not { } reason) return true;
        _notifications?.Error("无法使用这个文件夹", reason, NotificationKey);
        return false;
    }

    public Task<bool> ShowForAsync(ProjectListViewModel projects, ProjectItemViewModel project,
        MemoryService memory, NotificationCenter? notifications, Window owner)
    {
        _projects = projects;
        _project = project;
        _notifications = notifications;
        PART_Memory.DataContext = _memory = new ProjectMemoryViewModel(memory, project.Id);
        PART_Name.Text = project.Name;
        PART_Path.Text = project.Path;
        foreach (var folder in project.Folders.Skip(1)) _others.Add(folder);
        LoadInstructions();
        return ShowDialog<bool>(owner);
    }

    private void OnRemoveFolder(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: string folder }) _others.Remove(folder);
    }

    private void OnAddMemory(object? sender, RoutedEventArgs e) => _memory.Add();

    private void OnRemoveMemory(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: ProjectMemoryRow row }) _memory.Remove(row);
    }

    private void LoadInstructions()
    {
        try { _loaded = ProjectInstructions.Load(PART_Path.Text!); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _loaded = null;
            _notifications?.Error("项目说明读取失败", ex.Message, NotificationKey);
        }
        PART_Instructions.Text = _loaded;
        PART_Instructions.IsEnabled = _loaded is not null;
    }

    private async Task SaveAsync()
    {
        var folder = PART_Path.Text!;
        var text = PART_Instructions.Text ?? string.Empty;
        try
        {
            var edited = _loaded is not null && text != _loaded;
            if (edited && ProjectInstructions.Load(folder) != _loaded)
            {
                if (await Confirm.AskAsync(this, "AGENTS.md 已更改",
                        "重新载入将放弃未保存的修改。", "重新载入"))
                    LoadInstructions();
                return;
            }

            _memory.Save();
            var name = PART_Name.Text?.Trim();
            _projects.Update(_project, string.IsNullOrEmpty(name) ? Path.GetFileName(folder) : name,
                [folder, .. _others], edited ? text : null);
            Close(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _notifications?.Error("项目保存失败", ex.Message, NotificationKey);
        }
    }
}
