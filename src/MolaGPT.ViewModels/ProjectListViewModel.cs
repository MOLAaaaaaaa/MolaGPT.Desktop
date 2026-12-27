using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using MolaGPT.Core.Chat;
using MolaGPT.Core.Chat.Agents.External;
using MolaGPT.Core.Chat.Tools;
using MolaGPT.Storage;
using MolaGPT.Storage.Repositories;

namespace MolaGPT.ViewModels;

/// <summary>Local folders Work conversations can run in.</summary>
public sealed partial class ProjectItemViewModel : ObservableObject
{
    internal ProjectItemViewModel(ProjectRow row)
    {
        Row = row;
        _name = row.Name;
        _folders = [row.Path, .. JsonSerializer.Deserialize<string[]>(row.ExtraPathsJson)!];
    }

    internal ProjectRow Row { get; set; }

    public string Id => Row.Id;

    public bool IsRemoved => Row.DeletedAt is not null;

    [ObservableProperty] private string _name;

    /// <summary>The main folder first, then the others.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Path), nameof(FolderLines))]
    private IReadOnlyList<string> _folders;

    /// <summary>The main folder: code runs in it, relative paths start there, and its
    /// AGENTS.md is the project's.</summary>
    public string Path => Folders[0];

    public string FolderLines => string.Join('\n', Folders);
}

public sealed class ProjectListViewModel
{
    private readonly ProjectRepository _repo;

    // Read off the UI thread too, when loading conversations.
    private readonly ConcurrentDictionary<string, ProjectItemViewModel> _byId = new(StringComparer.Ordinal);

    public ProjectListViewModel(ProjectRepository repo)
    {
        _repo = repo;
        foreach (var row in repo.ListAll())
        {
            var item = new ProjectItemViewModel(row);
            _byId[item.Id] = item;
            if (!item.IsRemoved) Projects.Add(item);
        }
    }

    /// <summary>Projects on offer, newest first.</summary>
    public ObservableCollection<ProjectItemViewModel> Projects { get; } = [];

    /// <summary>Finds removed projects as well: conversations started in one keep
    /// working in its folders.</summary>
    public ProjectItemViewModel? Find(string? id) => id is null ? null : _byId.GetValueOrDefault(id);

    /// <summary>Why <paramref name="path"/> cannot be a project folder, or null.</summary>
    public static string? Refusal(string path)
    {
        if (WorkspaceScope.ResolveLinks(path) is not { } folder) return "无法访问所选文件夹。";
        if (WorkspaceScope.Covers(folder, Path.GetPathRoot(folder))) return "请选择磁盘下的子文件夹。";
        if (WorkspaceScope.Covers(folder, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)))
            return "请选择用户目录下的子文件夹。";
        var data = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MolaGPT");
        return WorkspaceScope.Covers(folder, data) || WorkspaceScope.Covers(data, folder)
            ? "所选文件夹与 MolaGPT 数据目录重叠，请选择其他文件夹。"
            : null;
    }

    /// <summary>The project whose main folder this is: the one already there, removed or
    /// not, or a new one named after it.</summary>
    public ProjectItemViewModel Add(string path, string? name = null)
    {
        var folder = Resolve(path);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (_byId.Values.FirstOrDefault(p => SameFolder(p.Path, folder)) is { } existing)
        {
            if (!existing.IsRemoved) return existing;
            Save(existing, existing.Row with { DeletedAt = null, UpdatedAt = now });
            Projects.Insert(0, existing);
            return existing;
        }

        var item = new ProjectItemViewModel(new ProjectRow
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = string.IsNullOrWhiteSpace(name) ? Path.GetFileName(folder) : name,
            Path = folder,
            CreatedAt = now,
            UpdatedAt = now
        });
        _repo.Upsert(item.Row);
        _byId[item.Id] = item;
        Projects.Insert(0, item);
        return item;
    }

    /// <summary>The projects an agent knows that could be added here. It also remembers
    /// folders that never can be, such as the one a conversation without a project runs in.</summary>
    public IReadOnlyList<ExternalAgentProject> NotYetAdded(IEnumerable<ExternalAgentProject> projects)
    {
        var known = Projects.Select(p => Path.TrimEndingDirectorySeparator(p.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return projects.Where(p => Refusal(p.Path) is null && known.Add(Path.TrimEndingDirectorySeparator(p.Path))).ToArray();
    }

    /// <param name="folders">The main folder first. Two projects cannot share that one;
    /// the others may belong to any number of projects.</param>
    public void Update(ProjectItemViewModel project, string name, IEnumerable<string> folders, string? instructions = null)
    {
        var kept = new List<string>();
        foreach (var folder in folders)
        {
            // One it already has was checked when it was added, and may be offline now.
            var resolved = project.Folders.Contains(folder) ? folder : Resolve(folder);
            if (!kept.Any(other => WorkspaceScope.Covers(other, resolved))) kept.Add(resolved);
        }
        var main = kept[0];
        if (_byId.Values.Any(p => p != project && SameFolder(p.Path, main)))
            throw new InvalidOperationException("该文件夹已关联其他项目。");
        if (instructions is not null) ProjectInstructions.Save(main, instructions);
        Save(project, project.Row with
        {
            Name = name,
            Path = main,
            ExtraPathsJson = JsonSerializer.Serialize(kept.Skip(1)),
            UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        });
        project.Name = name;
        project.Folders = kept;
    }

    /// <summary>Takes a project off the list. Its folders are left alone, and its
    /// conversations keep working there.</summary>
    public void Remove(ProjectItemViewModel project)
    {
        Save(project, project.Row with { DeletedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
        Projects.Remove(project);
    }

    private void Save(ProjectItemViewModel project, ProjectRow row)
    {
        _repo.Upsert(row);
        project.Row = row;
    }

    private static string Resolve(string path) =>
        Refusal(path) is { } reason
            ? throw new InvalidOperationException(reason)
            : WorkspaceScope.ResolveLinks(path)!;

    private static bool SameFolder(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
