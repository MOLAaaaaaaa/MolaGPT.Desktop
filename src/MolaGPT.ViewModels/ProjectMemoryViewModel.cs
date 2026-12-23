using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using MolaGPT.Core.Memory;
using MolaGPT.ViewModels.Services;
using MemorySection = MolaGPT.Core.Personalization.MemorySection;

namespace MolaGPT.ViewModels;

/// <param name="entry">Null for one the user has just added.</param>
public sealed partial class ProjectMemoryRow(MemoryEntry? entry, string text) : ObservableObject
{
    public MemoryEntry? Entry { get; internal set; } = entry;
    public string? Date => Entry?.LastReinforced?.ToString("yyyy-MM-dd");

    [ObservableProperty] private string _text = text;

    internal bool IsChanged => Entry is null || Text.Trim() != Entry.Text;
}

public sealed record ProjectMemoryGroup(MemorySection Section, ObservableCollection<ProjectMemoryRow> Rows)
{
    public string Heading => MemorySectionRules.Heading(Section);
}

/// <summary>A project's memory in the project window. Changes stay here until the
/// window is saved, like everything else in it.</summary>
public sealed partial class ProjectMemoryViewModel : ObservableObject
{
    private readonly MemoryService _memory;
    private readonly string _projectId;
    private readonly List<MemoryEntry> _removed = [];

    public ProjectMemoryViewModel(MemoryService memory, string projectId)
    {
        _memory = memory;
        _projectId = projectId;
        var entries = memory.ProjectEntries(projectId).ToLookup(entry => entry.Section);
        Groups = MemorySectionRules.ForProject.Select(section => new ProjectMemoryGroup(section,
            new(entries[section].Select(entry => new ProjectMemoryRow(entry, entry.Text))))).ToArray();
        _newGroup = Groups[0];
    }

    public IReadOnlyList<ProjectMemoryGroup> Groups { get; }
    public bool IsEmpty => Groups.All(group => group.Rows.Count == 0);
    public bool IsMemoryOff => !_memory.IsMemoryOn(null);

    [ObservableProperty] private ProjectMemoryGroup _newGroup;
    [ObservableProperty] private string _newText = string.Empty;

    public void Add()
    {
        if (string.IsNullOrWhiteSpace(NewText)) return;
        NewGroup.Rows.Add(new ProjectMemoryRow(null, NewText.Trim()));
        NewText = string.Empty;
        OnPropertyChanged(nameof(IsEmpty));
    }

    public void Remove(ProjectMemoryRow row)
    {
        if (row.Entry is { } entry) _removed.Add(entry);
        foreach (var group in Groups) group.Rows.Remove(row);
        OnPropertyChanged(nameof(IsEmpty));
    }

    /// <summary>Writes only what was changed here: a conversation may have added
    /// entries since the window opened. Safe to repeat after a failure.</summary>
    public void Save()
    {
        Add(); // Typed, but 添加 was not pressed.
        var changed = Groups.SelectMany(group => group.Rows, (group, row) => (group.Section, Row: row))
            .Where(item => item.Row.IsChanged).ToArray();
        foreach (var (_, row) in changed)
            if (_memory.ProjectEntryRejection(row.Text) is { } reason) throw new InvalidOperationException(reason);

        foreach (var entry in _removed) Require(_memory.DeleteFromProject(_projectId, entry));
        foreach (var (section, row) in changed)
        {
            if (row.Entry is not { } entry)
            {
                Require(_memory.AddToProject(_projectId, section, row.Text));
                continue;
            }
            Require(_memory.EditInProject(_projectId, entry, row.Text));
            row.Entry = entry with { Text = row.Text.Trim() };
        }
    }

    private static void Require(MemoryWriteResult result)
    {
        if (!result.Ok) throw new InvalidOperationException(result.Message);
    }
}
