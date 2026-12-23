using System.Collections.Concurrent;
using MolaGPT.Core.Memory;
using MemorySection = MolaGPT.Core.Personalization.MemorySection;

namespace MolaGPT.ViewModels.Services;

/// <summary>
/// What a project's conversations leave for the next one: one MEMORY.md per project,
/// kept by project id so that moving the folder does not lose it. It follows the same
/// switches as the user's own memory.
/// </summary>
public sealed partial class MemoryService
{
    private readonly ConcurrentDictionary<string, MemoryFileStore> _projectFiles = new(StringComparer.Ordinal);

    /// <summary>Beside the memory folder, not inside it: any conversation with memory
    /// on may read that folder unasked, and one project's memory is not another's.</summary>
    public string ProjectsRoot => Path.Combine(Path.GetDirectoryName(_files.Root)!, "project-memory");

    private MemoryFileStore ProjectFiles(string projectId) => _projectFiles.GetOrAdd(projectId,
        id => new MemoryFileStore(Path.Combine(ProjectsRoot, id), MemorySectionRules.ForProject));

    public IReadOnlyList<MemoryEntry> ProjectEntries(string projectId) => ProjectFiles(projectId).Read().Entries;

    // ---- by the user -------------------------------------------------------

    public string? ProjectEntryRejection(string text) =>
        MemoryGuards.RejectionReason(text, _settings.MemoryAllowSensitive);

    public MemoryWriteResult AddToProject(string projectId, MemorySection section, string text)
    {
        _index.Unsuppress(SuppressionKey(projectId, text));
        return ProjectFiles(projectId).Add(section, text, MemoryOrigin.Manual);
    }

    public MemoryWriteResult EditInProject(string projectId, MemoryEntry entry, string text) =>
        ProjectFiles(projectId).Replace(entry, text, MemoryOrigin.Manual);

    /// <summary>What the user deletes the model may not write again.</summary>
    public MemoryWriteResult DeleteFromProject(string projectId, MemoryEntry entry)
    {
        var result = ProjectFiles(projectId).Delete(entry);
        if (result.Changed) _index.Suppress(SuppressionKey(projectId, entry.Text), entry.Text);
        return result;
    }

    // ---- by the model ------------------------------------------------------

    /// <summary>
    /// Unlike the user's memory this needs no quote: most of what is worth keeping
    /// about a project was found out by working on it, not said by the user.
    /// </summary>
    private string ExecuteProjectWrite(MemoryToolArgs args, string projectId)
    {
        var files = ProjectFiles(projectId);
        var text = args.Text?.Trim() ?? string.Empty;
        if (args.Op is "add" or "replace" && ProjectEntryRejection(text) is { } reason)
            return MemoryTools.Error(reason);

        if (args.Op == "add")
        {
            if (!MemorySectionRules.TryParse(args.Section, MemorySectionRules.ForProject, out var section))
                return MemoryTools.Error("scope=project 的 section 必须是："
                    + string.Join("、", MemorySectionRules.ForProject.Select(MemorySectionRules.Heading)) + "。");
            if (_index.IsSuppressed(SuppressionKey(projectId, text)))
                return MemoryTools.Error("该记忆已被用户删除，不会再次记录。");
            return Reply(files.Add(section, text, MemoryOrigin.Tool), "已记录。");
        }

        if (args.Op is not ("replace" or "delete"))
            return MemoryTools.Error("op 必须是 add、replace 或 delete。");
        if (ResolveTarget(args.Target, files.Read().Entries) is not { } target)
            return MemoryTools.Error("target 未唯一匹配到本项目的记忆。");
        if (target.Origin == MemoryOrigin.Manual)
            return MemoryTools.Error("该记忆由用户手动维护，只能由用户修改或删除。");

        return args.Op == "replace"
            ? Reply(files.Replace(target, text, MemoryOrigin.Tool), "已更新。")
            : Reply(files.Delete(target), "已删除：" + target.Text);
    }

    private static string Reply(MemoryWriteResult result, string done) => result.Ok
        ? MemoryTools.Ok(new { success = true, message = result.Changed ? done : result.Message })
        : MemoryTools.Error(result.Message ?? "写入失败。");

    private static string SuppressionKey(string projectId, string text) =>
        $"project:{projectId}:{MemoryGuards.NormalizeKey(text)}";

    private void DeleteProjectFiles()
    {
        if (!Directory.Exists(ProjectsRoot)) return;
        foreach (var folder in Directory.EnumerateDirectories(ProjectsRoot))
            File.Delete(Path.Combine(folder, MemoryFileStore.MemoryFileName));
    }
}
