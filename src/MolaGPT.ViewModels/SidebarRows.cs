using CommunityToolkit.Mvvm.ComponentModel;

namespace MolaGPT.ViewModels;

public enum ConversationSource { All, Cloud, Local, Image }

/// <summary>A heading in the sidebar: 项目, 对话, or the number of search results.</summary>
public sealed partial class SidebarSection(string title, bool foldable = false) : ObservableObject
{
    [ObservableProperty] private string _title = title;

    public bool IsFoldable { get; } = foldable;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Chevron))]
    private bool _isOpen = true;

    public string Chevron => IsOpen ? "\uE70D" : "\uE76C";

    /// <summary>The source picked from the heading's menu, or null without a choice.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSourceChoice), nameof(IsFiltered), nameof(SourceLabel))]
    private ConversationSource? _source;

    public bool HasSourceChoice => Source is not null;
    public bool IsFiltered => Source is not null and not ConversationSource.All;
    public string SourceLabel => LabelOf(Source ?? ConversationSource.All);

    internal void SetSource(ConversationSource? source) => Source = source;

    public static string LabelOf(ConversationSource source) => source switch
    {
        ConversationSource.Cloud => "网页版",
        ConversationSource.Local => "本地",
        ConversationSource.Image => "图像",
        _ => "全部",
    };
}

/// <summary>A project's row, followed by its conversations while open.</summary>
public sealed partial class SidebarProject(ProjectItemViewModel project) : ObservableObject
{
    public ProjectItemViewModel Project { get; } = project;
    public SidebarRest Rest { get; } = new(project.Id);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Chevron), nameof(FolderGlyph))]
    private bool _isOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConversationCount))]
    private IReadOnlyList<ConversationListItem> _conversations = [];

    /// <summary>Folded away inside: the open conversation, or one still answering.</summary>
    [ObservableProperty] private bool _hidesSelected;
    [ObservableProperty] private bool _hidesGenerating;

    public int ConversationCount => Conversations.Count;
    public string Chevron => IsOpen ? "\uE70D" : "\uE76C";
    public string FolderGlyph => IsOpen ? "\uE838" : "\uE8B7";

    internal void Refresh(string? selectedId)
    {
        HidesSelected = !IsOpen && Conversations.Any(item => item.Id == selectedId);
        HidesGenerating = !IsOpen && Conversations.Any(item => item.IsGenerating);
    }
}

/// <summary>Stands for the conversations a long project does not list yet.</summary>
public sealed partial class SidebarRest(string projectId) : ObservableObject
{
    public string ProjectId { get; } = projectId;

    [ObservableProperty] private int _count;
}

/// <summary>A day heading in 对话.</summary>
public sealed class SidebarDay(string title)
{
    public string Title { get; } = title;

    internal static string TitleFor(DateTime date, DateTime today) =>
        date >= today ? "今天"
        : date == today.AddDays(-1) ? "昨天"
        : date >= today.AddDays(-7) ? "过去 7 天"
        : date >= today.AddDays(-30) ? "过去 30 天"
        : $"{date.Year} 年 {date.Month} 月";
}
