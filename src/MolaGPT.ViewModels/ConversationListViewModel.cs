using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using MolaGPT.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MolaGPT.Core.Chat;
using MolaGPT.Storage.Repositories;

namespace MolaGPT.ViewModels;

/// <summary>
/// Sidebar conversation list view model. Backed by SQLite via
/// <see cref="ConversationRepository"/> when one is supplied; otherwise (M1
/// boot) falls back to in-memory mock data. Selection changes always raise
/// <see cref="ConversationSelected"/> so MainViewModel can swap the chat.
///
/// <see cref="Items"/> is the master collection that sync, search and upsert work
/// on. <see cref="Rows"/> is what the sidebar draws, derived from it: the projects
/// with their conversations, then all others newest first under day headings, or a
/// plain list of matches during a search.
/// </summary>
public sealed partial class ConversationListViewModel : ObservableObject
{
    public const string ImageWorkbenchProviderId = "byok-image-workbench";
    private const string SettingProjectsOpenKey = "sidebar_projects_expanded";
    private const string SettingOpenProjectsKey = "sidebar_open_projects";

    /// <summary>How many conversations an open project lists before the disclosure row.</summary>
    private const int ProjectPreviewCount = 5;

    /// <summary>Beyond this many rows coming or going, one reset is cheaper than an
    /// event for each.</summary>
    private const int MaxRowEdits = 200;

    private readonly BulkObservableCollection<ConversationListItem> _items = new();
    private readonly BulkObservableCollection<object> _rows = new();
    private readonly SidebarSection _projectsSection = new("项目", foldable: true);
    private readonly SidebarSection _conversationsSection = new("对话");
    private readonly SidebarSection _resultsSection = new(string.Empty);
    private readonly Dictionary<string, SidebarDay> _days = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SidebarProject> _sidebarProjects = new(StringComparer.Ordinal);
    private readonly HashSet<string> _openProjects = new(StringComparer.Ordinal);
    private readonly HashSet<string> _fullProjects = new(StringComparer.Ordinal);
    private bool _hasBothSources;
    private DateTime _today = DateTime.Today;

    public void RefreshDate()
    {
        var today = DateTime.Today;
        if (today == _today) return;
        _today = today;
        RefreshRows();
        foreach (var item in Items) item.RefreshTimeLabel();
    }

    public ObservableCollection<ConversationListItem> Items => _items;

    /// <summary>The sidebar's rows, top to bottom: <see cref="SidebarSection"/>,
    /// <see cref="SidebarProject"/>, <see cref="ConversationListItem"/>,
    /// <see cref="SidebarRest"/> and <see cref="SidebarDay"/>.</summary>
    public ObservableCollection<object> Rows => _rows;

    /// <summary>Which conversations outside projects are listed.</summary>
    public ConversationSource Source { get; private set; }

    [ObservableProperty] private string? _selectedId;
    [ObservableProperty] private string _searchQuery = string.Empty;
    [ObservableProperty] private int _selectedCount;

    /// <summary>True while a just-deleted batch can still be undone — drives the
    /// sidebar's undo toast. Set false when the window expires or is consumed.</summary>
    [ObservableProperty] private bool _hasPendingUndo;
    [ObservableProperty] private string _pendingUndoMessage = string.Empty;
    /// <summary>
    /// False when 显示 MolaGPT 账号入口 is off. The account chats (Chat and Work)
    /// go with the rest of the account surface. Hidden, not filtered: the rows
    /// come back the moment the switch does.
    /// </summary>
    [ObservableProperty] private bool _showAccountConversations = true;
    /// <summary>Nothing for the sidebar to list, so it says so instead of leaving a
    /// blank column. Counts what is shown rather than what is stored: account chats
    /// hidden by 显示 MolaGPT 账号入口 do not count.</summary>
    public bool IsSidebarEmpty => Rows.Count == 0;

    // Read off the query the list was last filtered by, not the box: while the
    // debounce runs, the rows on screen still answer the previous query.
    private bool IsSearchEmpty => IsSidebarEmpty && _appliedSearchQuery.Trim().Length > 0;
    public string EmptyStateGlyph => IsSearchEmpty ? "\uE721" : "\uE8BD";
    public string EmptyStateTitle => !IsSearchEmpty ? "还没有对话"
        : _isSearching ? "正在搜索对话"
        : _searchError is not null ? "搜索未完成" : "没有匹配的对话";
    public string EmptyStateHint => !IsSearchEmpty ? "对话记录会保存在这里"
        : _searchError ?? (_isSearching ? string.Empty : "试试其他关键词");

    private void RaiseEmptyStateChanged()
    {
        OnPropertyChanged(nameof(IsSidebarEmpty));
        OnPropertyChanged(nameof(EmptyStateGlyph));
        OnPropertyChanged(nameof(EmptyStateTitle));
        OnPropertyChanged(nameof(EmptyStateHint));
    }

    partial void OnShowAccountConversationsChanged(bool value)
    {
        RefreshRows();
        if (!string.IsNullOrWhiteSpace(SearchQuery)) StartSearch(SearchQuery, debounce: true);
    }

    private readonly ConversationRepository? _repository;
    private readonly PersonaListViewModel? _personas;
    private readonly SettingsRepository? _settingsRepo;
    private readonly ProjectListViewModel? _projects;
    private readonly HashSet<string> _selectedIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _generatingIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _awaitingQuestionIds = new(StringComparer.Ordinal);
    private bool _bulkUpdatingItems;

    // Sidebar search debounce. OnSearchQueryChanged fires once per keystroke
    // (and per IME composition character); the old path ran a full SQLite read
    // plus list rebuild on each one and cleared the bulk selection. We wait for
    // a typing pause, read off the UI thread, then reconcile the visible rows.
    private const int SearchDebounceMilliseconds = 250;
    private const int CloudSearchDebounceMilliseconds = 600;
    private CancellationTokenSource? _searchDebounceCts;
    private string _appliedSearchQuery = string.Empty;
    private Dictionary<string, string> _messageMatches = new(StringComparer.Ordinal);
    private IReadOnlyDictionary<string, string> _cloudMatches = new Dictionary<string, string>();
    private bool _isSearching;
    private string? _searchError;

    public Func<string, CancellationToken, Task<IReadOnlyDictionary<string, string>>>? SearchCloudAsync { get; set; }
    public event EventHandler<string>? SearchFailed;

    // --- Undo of the most recent soft-delete ---
    // 10s, not 6: the toast is the only safety net for a mis-clicked delete, and
    // 6s was not enough to notice it, read it, and reach for the mouse.
    private const int UndoWindowMs = 10000;
    private readonly object _undoGate = new();
    private List<string>? _pendingUndoIds;
    private System.Threading.Timer? _undoTimer;

    /// <summary>Raised whenever the active conversation changes (click, new, programmatic).</summary>
    public event EventHandler<string>? ConversationSelected;
    public event EventHandler<IReadOnlyList<string>>? ConversationsDeleted;
    /// <summary>Raised once the undo window expires or is superseded by a new delete.</summary>
    public event EventHandler<IReadOnlyList<string>>? ConversationsDeletionConfirmed;
    public event EventHandler<IReadOnlyList<string>>? SelectionRestoreRequested;
    /// <summary>The list now answers another query, so its old scroll position is meaningless.</summary>
    public event EventHandler? QueryApplied;

    public bool IsPendingUndo(string conversationId)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) return false;
        lock (_undoGate)
            return _pendingUndoIds?.Contains(conversationId) == true;
    }

    public IReadOnlyList<string> FlushPendingDeletes()
    {
        List<string>? ids;
        lock (_undoGate)
        {
            ids = _pendingUndoIds;
            _pendingUndoIds = null;
            _undoTimer?.Dispose();
            _undoTimer = null;
        }
        HasPendingUndo = false;
        PendingUndoMessage = string.Empty;
        return ids ?? (IReadOnlyList<string>)[];
    }

    public IRelayCommand DeleteSelectedConversationsCommand { get; }

    /// <summary>
    /// True iff the user has multi-selected (≥2) conversations — drives the
    /// bulk-action bar's visibility. A single click on a row counts as a
    /// navigation, not a bulk selection, so this stays false at count == 1.
    /// </summary>
    public bool HasSelectedConversations => SelectedCount >= 2;
    public string SelectionSummary => SelectedCount < 2 ? string.Empty : $"已选 {SelectedCount} 个对话";

    public ConversationListViewModel() : this(null, null, null) { }

    public ConversationListViewModel(ConversationRepository? repository)
        : this(repository, null, null) { }

    public ConversationListViewModel(ConversationRepository? repository, PersonaListViewModel? personas)
        : this(repository, personas, null) { }

    public ConversationListViewModel(
        ConversationRepository? repository,
        PersonaListViewModel? personas,
        SettingsRepository? settingsRepo,
        ProjectListViewModel? projects = null)
    {
        _repository = repository;
        _personas = personas;
        _settingsRepo = settingsRepo;
        _projects = projects;

        Items.CollectionChanged += (_, _) => RefreshRows();

        if (_settingsRepo is not null)
        {
            _projectsSection.IsOpen = _settingsRepo.Get(SettingProjectsOpenKey) != bool.FalseString;
            _openProjects.UnionWith((_settingsRepo.Get(SettingOpenProjectsKey) ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries));
        }

        DeleteSelectedConversationsCommand = new RelayCommand(
            DeleteSelectedConversations,
            () => HasSelectedConversations);

        // Re-render the sidebar badges when persona names change (rename in
        // Settings) so cached labels don't go stale.
        if (_personas is not null)
            _personas.PersonasChanged += (_, _) => RefreshAllPersonaLabels();
        // A project added or removed takes its conversations out of 对话 or gives them back.
        if (_projects is not null)
            _projects.Projects.CollectionChanged += (_, _) => RefreshRows();

        Reload();
    }

    private bool InProject(ConversationListItem item) => _projects?.Find(item.ProjectId) is { IsRemoved: false };

    [RelayCommand]
    private void ToggleProjects()
    {
        _projectsSection.IsOpen = !_projectsSection.IsOpen;
        SaveOpenProjects();
        RefreshRows();
    }

    [RelayCommand]
    private void ToggleProject(SidebarProject? row)
    {
        if (row is null) return;
        if (!_openProjects.Remove(row.Project.Id)) _openProjects.Add(row.Project.Id);
        _fullProjects.Remove(row.Project.Id);
        SaveOpenProjects();
        RefreshRows();
    }

    [RelayCommand]
    private void ShowRest(SidebarRest? row)
    {
        if (row is null) return;
        _fullProjects.Add(row.ProjectId);
        RefreshRows();
    }

    private void SaveOpenProjects()
    {
        _settingsRepo?.Set(SettingProjectsOpenKey, _projectsSection.IsOpen.ToString());
        _settingsRepo?.Set(SettingOpenProjectsKey, string.Join(',', _openProjects));
    }

    public void ShowSource(ConversationSource source)
    {
        Source = source;
        RefreshRows();
    }

    /// <summary>How many conversations outside projects come from <paramref name="source"/>.</summary>
    public int CountOf(ConversationSource source) =>
        Items.Count(item => !InProject(item) && IsFrom(item, source));

    private static bool IsFrom(ConversationListItem item, ConversationSource source) =>
        source == ConversationSource.All || item.IsByok == (source == ConversationSource.Byok);

    /// <summary>Opens or clears whatever keeps the conversation off the list.</summary>
    private void Uncover(ConversationListItem item)
    {
        if (InProject(item))
        {
            var folded = !_projectsSection.IsOpen;
            _projectsSection.IsOpen = true;
            if (_openProjects.Add(item.ProjectId!) || folded) SaveOpenProjects();
        }
        else if (!IsFrom(item, Source)) Source = ConversationSource.All;
        if (!Rows.Contains(item)) RefreshRows();
    }

    private void RefreshRows()
    {
        if (_bulkUpdatingItems) return;
        var visible = Items.Where(item => ShowAccountConversations || item.IsByok).ToList();
        visible.Sort(CompareSidebarItems);

        var rows = new List<object>(visible.Count + 16);
        if (_appliedSearchQuery.Trim().Length > 0) AddMatches(rows, visible);
        else
        {
            _hasBothSources = visible.Any(item => item.IsByok) && visible.Any(item => !item.IsByok);
            AddProjects(rows, visible.Where(InProject).ToLookup(item => item.ProjectId!));
            AddConversations(rows, visible.Where(item => !InProject(item)).ToList());
        }
        SetRows(rows);
    }

    private string SourceTag(ConversationListItem item) => _hasBothSources && item.IsByok ? "BYOK" : string.Empty;

    private void AddMatches(List<object> rows, List<ConversationListItem> matches)
    {
        if (matches.Count == 0) return;
        _resultsSection.Title = $"{matches.Count} 个结果";
        rows.Add(_resultsSection);
        foreach (var item in matches)
        {
            item.Place(InProject(item) ? _projects!.Find(item.ProjectId)!.Name : SourceTag(item));
            rows.Add(item);
        }
    }

    private void AddProjects(List<object> rows, ILookup<string, ConversationListItem> conversations)
    {
        if (_projects is not { Projects.Count: > 0 }) return;
        rows.Add(_projectsSection);
        foreach (var project in _projects.Projects)
        {
            var own = conversations[project.Id].ToList();
            if (!_sidebarProjects.TryGetValue(project.Id, out var row))
                _sidebarProjects[project.Id] = row = new SidebarProject(project);
            row.IsOpen = _openProjects.Contains(project.Id);
            row.Conversations = own;
            row.Refresh(SelectedId);
            if (!_projectsSection.IsOpen) continue;
            rows.Add(row);
            if (!row.IsOpen) continue;

            foreach (var item in own) item.Place(SourceTag(item), inProject: true);
            // A row saying one more is left would take the place of that one.
            var isShort = own.Count > ProjectPreviewCount + 1 && !_fullProjects.Contains(project.Id)
                && !own.Skip(ProjectPreviewCount).Any(item => item.Id == SelectedId);
            rows.AddRange(isShort ? own.Take(ProjectPreviewCount) : own);
            if (!isShort) continue;
            row.Rest.Count = own.Count - ProjectPreviewCount;
            rows.Add(row.Rest);
        }
    }

    private void AddConversations(List<object> rows, List<ConversationListItem> conversations)
    {
        var hasChoice = conversations.Any(item => item.IsByok) && conversations.Any(item => !item.IsByok);
        if (!hasChoice) Source = ConversationSource.All;
        _conversationsSection.SetSource(hasChoice ? Source : null);
        // On its own the heading would say nothing 对话历史 above does not.
        if (conversations.Count > 0 && (hasChoice || rows.Count > 0)) rows.Add(_conversationsSection);

        var today = DateTime.Today;
        string? current = null;
        foreach (var item in conversations.Where(item => IsFrom(item, Source)))
        {
            var day = item.Pinned ? "置顶" : SidebarDay.TitleFor(item.UpdatedAt.LocalDateTime.Date, today);
            if (day != current)
            {
                if (!_days.TryGetValue(day, out var heading)) _days[day] = heading = new SidebarDay(day);
                rows.Add(heading);
                current = day;
            }
            item.Place(Source == ConversationSource.All ? SourceTag(item) : string.Empty, underDay: !item.Pinned);
            rows.Add(item);
        }
    }

    private void SetRows(List<object> rows)
    {
        if (rows.SequenceEqual(Rows)) return;

        // A conversation no longer listed leaves the selection for good, so a bulk
        // delete never takes a row nobody can see. One that only moved gets it back.
        var selected = _selectedIds.ToHashSet(StringComparer.Ordinal);
        var before = Rows.ToHashSet();
        var after = rows.ToHashSet();
        if (before.Count(row => !after.Contains(row)) + after.Count(row => !before.Contains(row)) > MaxRowEdits)
            _rows.ReplaceAll(rows);
        else
        {
            // Row by row keeps the scroll position, and a reset leaves the hover
            // highlight on whichever row inherits the item under the pointer.
            for (var i = Rows.Count - 1; i >= 0; i--)
                if (!after.Contains(Rows[i])) Rows.RemoveAt(i);
            for (var i = 0; i < rows.Count; i++)
            {
                if (i < Rows.Count && ReferenceEquals(Rows[i], rows[i])) continue;
                Rows.Remove(rows[i]);
                Rows.Insert(i, rows[i]);
            }
        }

        var listed = rows.OfType<ConversationListItem>().Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        selected.IntersectWith(listed);
        if (selected.Count == 0 && SelectedId is not null && listed.Contains(SelectedId)) selected.Add(SelectedId);
        SetSelectedIds(selected);
        SelectionRestoreRequested?.Invoke(this, selected.ToArray());
        RaiseEmptyStateChanged();
    }

    private void RefreshAllPersonaLabels()
    {
        if (_repository is null || _personas is null) return;
        var byId = _repository.ListActivePersonaAssignments();
        foreach (var item in Items)
            item.PersonaLabel = _personas.Find(byId.GetValueOrDefault(item.Id))?.Name;
    }

    /// <summary>Reload from SQLite (or use mocks when no repository is wired).</summary>
    public void Reload()
    {
        if (_repository is null)
        {
            Items.Clear();
            SetSelectedIds(Array.Empty<string>());
            // M1 fallback so the empty UI isn't completely barren.
            Items.Add(new ConversationListItem("mock-1", "欢迎使用 MolaGPT 桌面版", DateTimeOffset.UtcNow, false));
            return;
        }

        if (!string.IsNullOrWhiteSpace(SearchQuery))
        {
            StartSearch(SearchQuery, debounce: false);
            return;
        }
        ApplyRows(_repository.ListActive());
    }

    /// <summary>
    /// Reload from SQLite without doing the database read on the dispatcher.
    /// The caller should still invoke this from the UI thread so collection
    /// replacement happens on the owning context.
    /// </summary>
    public async Task ReloadAsync(CancellationToken cancellationToken = default)
    {
        if (_repository is null)
        {
            Reload();
            return;
        }

        if (!string.IsNullOrWhiteSpace(SearchQuery))
        {
            StartSearch(SearchQuery, debounce: false);
            return;
        }

        var rows = await Task.Run(() => _repository.ListActive(), cancellationToken)
            .ConfigureAwait(true);
        if (cancellationToken.IsCancellationRequested) return;
        ApplyRows(rows);
    }

    private void ApplyRows(IReadOnlyList<ConversationRow> rows)
    {
        if (!string.IsNullOrWhiteSpace(SearchQuery))
        {
            StartSearch(SearchQuery, debounce: false);
            return;
        }

        // The reload already owns a fresh snapshot. Cancel any older search and
        // render this snapshot using the query that is currently in the box.
        CancelPendingSearch();
        ApplyRowsForQuery(rows, SearchQuery);
    }

    public void ApplyCloudSyncChanges(
        IReadOnlyList<ConversationRow> changedRows,
        IReadOnlyList<string> removedIds)
    {
        if (!string.IsNullOrWhiteSpace(SearchQuery) || !string.IsNullOrWhiteSpace(_appliedSearchQuery))
        {
            StartSearch(SearchQuery, debounce: true);
            return;
        }

        var removed = removedIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .ToHashSet(StringComparer.Ordinal);
        var changed = changedRows
            .Where(row => !string.IsNullOrWhiteSpace(row.Id))
            .GroupBy(row => row.Id, StringComparer.Ordinal)
            .Select(group => group.OrderBy(row => row.UpdatedAt).Last())
            .ToDictionary(row => row.Id, StringComparer.Ordinal);

        // If a query change is waiting in the debounce window, restart it after
        // applying the cloud delta so it reads a post-sync repository snapshot.
        var restartPendingSearch = _searchDebounceCts is not null;
        CancelPendingSearch();
        if (removed.Count == 0 && changed.Count == 0)
        {
            if (restartPendingSearch)
                StartSearch(SearchQuery, debounce: false);
            return;
        }

        var existingById = Items.ToDictionary(item => item.Id, StringComparer.Ordinal);
        var nextItems = new List<ConversationListItem>(Items.Count + changed.Count);
        foreach (var item in Items)
        {
            if (removed.Contains(item.Id) || changed.ContainsKey(item.Id))
                continue;
            nextItems.Add(item);
        }

        foreach (var row in changed.Values.Where(row => RowMatchesQuery(row, _appliedSearchQuery)))
        {
            existingById.TryGetValue(row.Id, out var existing);
            nextItems.Add(BuildItem(row, existing));
        }

        nextItems.Sort(CompareSidebarItems);
        ReplaceAllItems(nextItems);

        if (SelectedId is not null && !nextItems.Any(item => item.Id == SelectedId))
            SelectedId = null;

        if (restartPendingSearch || !string.Equals(_appliedSearchQuery, SearchQuery, StringComparison.Ordinal))
            StartSearch(SearchQuery, debounce: false);
    }

    private ConversationListItem BuildItem(ConversationRow row, ConversationListItem? existing = null)
    {
        var item = new ConversationListItem(
            row.Id,
            string.IsNullOrWhiteSpace(row.Title) ? "新对话" : row.Title,
            DateTimeOffset.FromUnixTimeMilliseconds(row.UpdatedAt),
            ClassifyGroup(row.ProviderId),
            _personas?.Find(row.PersonaId)?.Name ?? existing?.PersonaLabel,
            IsImageWorkbenchProvider(row.ProviderId),
            row.Pinned) { ProjectId = row.ProjectId };

        if (_generatingIds.Contains(row.Id) || existing?.IsGenerating == true)
            item.IsGenerating = true;
        if (_awaitingQuestionIds.Contains(row.Id))
            item.IsAwaitingQuestion = true;
        item.UpdateSearchMatch(_appliedSearchQuery.Trim(), _messageMatches.GetValueOrDefault(row.Id) ?? string.Empty);

        return item;
    }

    private void ApplyRowsForQuery(IReadOnlyList<ConversationRow> rows, string query, Dictionary<string, string>? messageMatches = null)
    {
        _messageMatches = messageMatches ?? new Dictionary<string, string>(StringComparer.Ordinal);
        var visibleRows = rows.Where(row => RowMatchesQuery(row, query)).ToList();
        var isNewQuery = _appliedSearchQuery.Trim() != query.Trim();
        _appliedSearchQuery = query;
        // An empty list can stay empty while the reason changes (no rows at all →
        // no rows matching), and the early return below would skip the repaint.
        RaiseEmptyStateChanged();
        if (RowsMatchCurrentItems(visibleRows))
        {
            foreach (var item in Items)
                item.UpdateSearchMatch(query.Trim(), _messageMatches.GetValueOrDefault(item.Id) ?? string.Empty);
            RefreshRows();
            if (isNewQuery) QueryApplied?.Invoke(this, EventArgs.Empty);
            return;
        }

        var existingById = Items.ToDictionary(item => item.Id, StringComparer.Ordinal);
        var items = new List<ConversationListItem>(visibleRows.Count);
        foreach (var row in visibleRows)
        {
            existingById.TryGetValue(row.Id, out var existing);
            items.Add(BuildItem(row, existing));
        }
        ReplaceAllItems(items);
        if (isNewQuery) QueryApplied?.Invoke(this, EventArgs.Empty);
    }

    private bool RowMatchesQuery(ConversationRow row, string query)
    {
        var needle = query.Trim();
        if (needle.Length == 0) return true;
        var title = string.IsNullOrWhiteSpace(row.Title) ? "新对话" : row.Title;
        return title.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0
            || _messageMatches.ContainsKey(row.Id);
    }

    private void ReplaceAllItems(IReadOnlyList<ConversationListItem> items)
    {
        var existingById = Items.ToDictionary(item => item.Id, StringComparer.Ordinal);
        var reconciled = new List<ConversationListItem>(items.Count);
        foreach (var candidate in items)
        {
            if (existingById.TryGetValue(candidate.Id, out var existing))
            {
                existing.UpdateFrom(candidate);
                reconciled.Add(existing);
            }
            else
            {
                reconciled.Add(candidate);
            }
        }

        UpdateItems(() => _items.ReplaceAll(reconciled));
    }

    /// <summary>Several changes to <see cref="Items"/>, drawn once.</summary>
    private void UpdateItems(Action change)
    {
        _bulkUpdatingItems = true;
        try { change(); }
        finally { _bulkUpdatingItems = false; }
        RefreshRows();
    }

    private static int CompareSidebarItems(ConversationListItem left, ConversationListItem right)
    {
        var pinned = right.Pinned.CompareTo(left.Pinned);
        if (pinned != 0) return pinned;

        var updated = right.UpdatedAt.CompareTo(left.UpdatedAt);
        if (updated != 0) return updated;

        return string.CompareOrdinal(left.Id, right.Id);
    }

    private bool RowsMatchCurrentItems(IReadOnlyList<ConversationRow> rows)
    {
        if (Items.Count != rows.Count) return false;

        for (int i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            var item = Items[i];
            var title = string.IsNullOrWhiteSpace(row.Title) ? "新对话" : row.Title;
            if (item.Id != row.Id
                || item.Title != title
                || item.UpdatedAt != DateTimeOffset.FromUnixTimeMilliseconds(row.UpdatedAt)
                || item.Group != ClassifyGroup(row.ProviderId)
                || item.IsImageTask != IsImageWorkbenchProvider(row.ProviderId)
                || item.Pinned != row.Pinned)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Mirror in-memory state so the sidebar updates without a full reload.
    /// Called from <see cref="ChatViewModel"/> when it auto-creates a
    /// conversation on first message, or when a streaming answer finalizes
    /// and the title / updated_at move. If the id is already present we
    /// update the title and move it to the top on message commit.
    /// </summary>
    public void UpsertItem(
        string id,
        string title,
        DateTimeOffset updatedAt,
        string? providerId = null,
        string? personaLabel = null,
        bool? pinned = null)
    {
        if (string.IsNullOrEmpty(id)) return;
        if (!string.IsNullOrWhiteSpace(SearchQuery))
        {
            StartSearch(SearchQuery, debounce: true);
            return;
        }
        var existingIdx = -1;
        for (int i = 0; i < Items.Count; i++)
        {
            if (Items[i].Id == id) { existingIdx = i; break; }
        }

        var normalized = string.IsNullOrWhiteSpace(title) ? "新对话" : title;
        var group = providerId is null && existingIdx >= 0
            ? Items[existingIdx].Group
            : ClassifyGroup(providerId);
        var isImageTask = providerId is null && existingIdx >= 0
            ? Items[existingIdx].IsImageTask
            : IsImageWorkbenchProvider(providerId);
        var isPinned = pinned ?? (existingIdx >= 0 && Items[existingIdx].Pinned);
        var wasGenerating = existingIdx >= 0 && Items[existingIdx].IsGenerating;
        var wasAwaiting = _awaitingQuestionIds.Contains(id);
        // Caller passes null personaLabel when it has no info to add (e.g.
        // sidebar refresh from cloud sync). Preserve the existing label in
        // that case so the badge doesn't flicker to "自定义" then back.
        // Pass "" to explicitly clear (e.g. user un-bound the persona).
        string? resolvedPersonaLabel = personaLabel switch
        {
            null => existingIdx >= 0 ? Items[existingIdx].PersonaLabel : null,
            "" => null,
            _ => personaLabel
        };
        var next = new ConversationListItem(id, normalized, updatedAt, group, resolvedPersonaLabel, isImageTask, isPinned)
        {
            ProjectId = existingIdx >= 0 ? Items[existingIdx].ProjectId : _repository?.Get(id)?.ProjectId
        };
        if (wasGenerating) next.IsGenerating = true;
        if (wasAwaiting) next.IsAwaitingQuestion = true;

        UpdateItems(() =>
        {
            if (existingIdx < 0)
            {
                Items.Insert(0, next);
                return;
            }
            // The row object stays, and with it the ListBox selection.
            Items[existingIdx].UpdateFrom(next);
            if (existingIdx > 0) Items.Move(existingIdx, 0);
        });
        if (existingIdx < 0 && id == SelectedId) Uncover(next);
    }

    /// <summary>
    /// Remove a conversation from the sidebar without hitting SQLite
    /// (the repo-facing soft-delete path is <see cref="DeleteConversationCommand"/>).
    /// Useful when ChatViewModel detects a stale id externally.
    /// </summary>
    public void RemoveItem(string id)
    {
        if (string.IsNullOrEmpty(id)) return;
        for (int i = 0; i < Items.Count; i++)
        {
            if (Items[i].Id == id)
            {
                Items.RemoveAt(i);
                if (SelectedId == id) SelectedId = null;
                _selectedIds.Remove(id);
                RefreshSelectionProperties();
                return;
            }
        }
    }

    public void ClearSelection()
    {
        SelectedId = null;
        SetSelectedIds(Array.Empty<string>());
    }

    public void SelectById(string id)
    {
        if (string.IsNullOrEmpty(id)) return;
        SelectedId = id;
    }

    public string CreateImageWorkbenchConversation(string? title = null, string? modelId = null)
    {
        var id = $"image_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}_{Guid.NewGuid():N}";
        var now = DateTimeOffset.UtcNow;
        var row = new ConversationRow(
            Id: id,
            Title: string.IsNullOrWhiteSpace(title) ? "图像工作台" : title.Trim(),
            ModelId: modelId,
            ProviderId: ImageWorkbenchProviderId,
            CreatedAt: now.ToUnixTimeMilliseconds(),
            UpdatedAt: now.ToUnixTimeMilliseconds(),
            Pinned: false,
            DeletedAt: null);
        _repository?.Upsert(row);
        UpsertItem(row.Id, row.Title, now, row.ProviderId, "图像");
        return id;
    }

    public ConversationListItem? FindItem(string id) =>
        Items.FirstOrDefault(item => string.Equals(item.Id, id, StringComparison.Ordinal));

    public void SetSelectedIds(IEnumerable<string> ids)
    {
        _selectedIds.Clear();
        foreach (var id in ids)
        {
            if (!string.IsNullOrEmpty(id)) _selectedIds.Add(id);
        }
        RefreshSelectionProperties();
    }

    [RelayCommand]
    private void NewConversation()
    {
        ClearSelection();
    }

    [RelayCommand]
    private void DeleteConversation(string? id)
    {
        if (string.IsNullOrEmpty(id)) return;
        DeleteConversations(new[] { id });
    }

    private void DeleteSelectedConversations()
    {
        DeleteConversations(_selectedIds.ToArray());
    }

    private void DeleteConversations(IReadOnlyCollection<string> ids)
    {
        if (ids.Count == 0) return;

        var idSet = new HashSet<string>(ids, StringComparer.Ordinal);
        var deleted = new List<string>();
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        UpdateItems(() =>
        {
            for (int i = Items.Count - 1; i >= 0; i--)
            {
                var item = Items[i];
                if (!idSet.Contains(item.Id)) continue;

                Items.RemoveAt(i);
                deleted.Add(item.Id);
                _selectedIds.Remove(item.Id);
            }
        });

        if (deleted.Count == 0) return;

        if (SelectedId is not null && idSet.Contains(SelectedId))
            SelectedId = null;

        RefreshSelectionProperties();
        BeginUndoWindow(deleted, timestamp);
        ConversationsDeleted?.Invoke(this, deleted);
    }

    /// <summary>Arm the undo toast for a freshly soft-deleted batch. Only the most
    /// recent batch is undoable (last-action semantics); the previous window, if
    /// any, is discarded. Auto-expires after <see cref="UndoWindowMs"/>.</summary>
    private void BeginUndoWindow(List<string> ids, long timestamp)
    {
        if (_repository is null || ids.Count == 0) return;

        List<string>? superseded;
        var uiContext = SynchronizationContext.Current;
        lock (_undoGate)
        {
            _repository.SoftDeleteMany(ids, timestamp);
            superseded = _pendingUndoIds;
            _pendingUndoIds = ids;
            _undoTimer?.Dispose();
            _undoTimer = new System.Threading.Timer(
                _ =>
                {
                    if (uiContext is null) ExpireUndo(ids);
                    else uiContext.Post(_ => ExpireUndo(ids), null);
                }, null, UndoWindowMs, System.Threading.Timeout.Infinite);
        }

        PendingUndoMessage = ids.Count == 1 ? "已删除 1 个对话" : $"已删除 {ids.Count} 个对话";
        HasPendingUndo = true;
        if (superseded is not null)
            ConversationsDeletionConfirmed?.Invoke(this, superseded);
    }

    private void ExpireUndo(List<string> ids)
    {
        lock (_undoGate)
        {
            if (!ReferenceEquals(_pendingUndoIds, ids)) return;
            _pendingUndoIds = null;
            _undoTimer?.Dispose();
            _undoTimer = null;
        }
        HasPendingUndo = false;
        PendingUndoMessage = string.Empty;
        ConversationsDeletionConfirmed?.Invoke(this, ids);
    }

    /// <summary>Restore the last soft-deleted batch. Reloads from SQLite so the
    /// rows return to their exact prior sort position, and re-highlights the
    /// previously active conversation (a no-op swap for the open chat). Gated by
    /// the toast's visibility (bound to <see cref="HasPendingUndo"/>) rather than
    /// CanExecute, so the timer thread never has to raise CanExecuteChanged.</summary>
    [RelayCommand]
    private void UndoDelete()
    {
        if (_repository is null) return;
        lock (_undoGate)
        {
            if (_pendingUndoIds is not { } ids) return;
            _repository.RestoreMany(ids);
            _pendingUndoIds = null;
            _undoTimer?.Dispose();
            _undoTimer = null;
        }

        HasPendingUndo = false;
        PendingUndoMessage = string.Empty;

        var keepSelected = SelectedId;
        ApplyRows(_repository.ListActive());
        if (!string.IsNullOrEmpty(keepSelected) && FindItem(keepSelected) is not null)
            SelectedId = keepSelected;
    }

    /// <summary>Generated by [ObservableProperty] on _selectedId — fires the public event.</summary>
    partial void OnSelectedIdChanged(string? value)
    {
        if (value is not null && FindItem(value) is { } item) Uncover(item);
        RefreshFoldedProjects();
        if (!string.IsNullOrEmpty(value))
            ConversationSelected?.Invoke(this, value);
    }

    /// <summary>Drives the search box's clear (×) button visibility.</summary>
    public bool HasSearchQuery => !string.IsNullOrEmpty(SearchQuery);

    [RelayCommand]
    private void ClearSearch() => SearchQuery = string.Empty;

    partial void OnSearchQueryChanged(string value)
    {
        OnPropertyChanged(nameof(HasSearchQuery));
        if (_repository is null) return;

        StartSearch(value ?? string.Empty, debounce: true);
    }

    private void StartSearch(string value, bool debounce)
    {
        CancelPendingSearch();
        if (value.Trim().Length == 0 || !ShowAccountConversations
            || !string.Equals(value, _appliedSearchQuery, StringComparison.Ordinal))
            _cloudMatches = new Dictionary<string, string>();
        var cts = new CancellationTokenSource();
        _searchDebounceCts = cts;
        _isSearching = true;
        _searchError = null;
        RaiseEmptyStateChanged();
        _ = SearchAsync(value, cts, debounce);
    }

    private void CancelPendingSearch()
    {
        var pending = _searchDebounceCts;
        _searchDebounceCts = null;
        _isSearching = false;
        pending?.Cancel();
    }

    private async Task SearchAsync(string value, CancellationTokenSource request, bool debounce)
    {
        var repository = _repository;
        if (repository is null)
            return;

        var token = request.Token;
        var searchingCloud = false;

        try
        {
            if (debounce)
                await Task.Delay(SearchDebounceMilliseconds, token).ConfigureAwait(true);
            if (token.IsCancellationRequested) return;

            var (rows, matches) = await Task.Run(() =>
                (repository.ListActive(), repository.FindByMessageContent(value, token)), token).ConfigureAwait(true);
            token.ThrowIfCancellationRequested();
            // Keep cloud hits visible during a reload of the same query.
            var visibleMatches = new Dictionary<string, string>(matches, StringComparer.Ordinal);
            foreach (var match in _cloudMatches) visibleMatches.TryAdd(match.Key, match.Value);
            ApplyRowsForQuery(rows, value, visibleMatches);

            // Local results appear first. Only short excerpts survive the response;
            // downloading full cloud histories is still deferred until opening one.
            var cloudSearch = SearchCloudAsync;
            if (value.Trim().Length == 0 || !ShowAccountConversations || cloudSearch is null) return;
            // The server scans conversation files; wait for a longer typing pause there.
            if (debounce)
                await Task.Delay(CloudSearchDebounceMilliseconds - SearchDebounceMilliseconds, token).ConfigureAwait(true);
            searchingCloud = true;
            var cloudMatches = await cloudSearch(value.Trim(), token).ConfigureAwait(true);
            token.ThrowIfCancellationRequested();
            _cloudMatches = cloudMatches;
            foreach (var match in cloudMatches) matches.TryAdd(match.Key, match.Value);
            rows = await Task.Run(() => repository.ListActive(), token).ConfigureAwait(true);
            token.ThrowIfCancellationRequested();
            ApplyRowsForQuery(rows, value, matches);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Superseded by a newer query or data refresh.
        }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested) return;
            _searchError = searchingCloud ? "云端搜索失败，请稍后重试" : "搜索失败，请稍后重试";
            SearchFailed?.Invoke(this, ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_searchDebounceCts, request))
            {
                _searchDebounceCts = null;
                _isSearching = false;
                RaiseEmptyStateChanged();
            }
            request.Dispose();
        }
    }

    partial void OnSelectedCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasSelectedConversations));
        OnPropertyChanged(nameof(SelectionSummary));
    }

    private void RefreshSelectionProperties()
    {
        var countChanged = SelectedCount != _selectedIds.Count;
        SelectedCount = _selectedIds.Count;
        if (!countChanged)
        {
            OnPropertyChanged(nameof(HasSelectedConversations));
            OnPropertyChanged(nameof(SelectionSummary));
        }
        DeleteSelectedConversationsCommand.NotifyCanExecuteChanged();
    }

    public void SetAwaitingQuestion(string conversationId, bool isAwaiting)
    {
        if (string.IsNullOrEmpty(conversationId)) return;
        if (isAwaiting) _awaitingQuestionIds.Add(conversationId);
        else _awaitingQuestionIds.Remove(conversationId);
        foreach (var item in Items)
        {
            if (item.Id == conversationId) { item.IsAwaitingQuestion = isAwaiting; return; }
        }
    }

    public void SetGenerating(string conversationId, bool isGenerating)
    {
        if (string.IsNullOrEmpty(conversationId)) return;

        // Track generating ids out-of-band so a Reload() / ApplyRows() that
        // rebuilds every item (e.g. when the workbench closes and triggers a
        // sidebar refresh) can restore the spinner for tasks still running in
        // the background, instead of silently dropping it to the default false.
        if (isGenerating) _generatingIds.Add(conversationId);
        else _generatingIds.Remove(conversationId);

        for (int i = 0; i < Items.Count; i++)
        {
            if (Items[i].Id == conversationId)
            {
                Items[i].IsGenerating = isGenerating;
                RefreshFoldedProjects();
                return;
            }
        }
    }

    private void RefreshFoldedProjects()
    {
        foreach (var project in _sidebarProjects.Values) project.Refresh(SelectedId);
    }

    /// <summary>Three-way sidebar group for a conversation, derived from its
    /// provider id. molagpt-proxy → Chat, molagpt-local-tools → Work, anything
    /// else (incl. BYOK image workbench) → Byok. Mirrors <see cref="AppMode"/>.</summary>
    private static AppMode ClassifyGroup(string? providerId)
    {
        if (string.Equals(providerId, MolaGptProviderIds.Proxy, StringComparison.OrdinalIgnoreCase))
            return AppMode.Chat;
        if (string.Equals(providerId, MolaGptProviderIds.LocalTools, StringComparison.OrdinalIgnoreCase))
            return AppMode.Work;
        return AppMode.Byok;
    }

    public static bool IsImageWorkbenchProvider(string? providerId) =>
        string.Equals(providerId, ImageWorkbenchProviderId, StringComparison.OrdinalIgnoreCase);
}

public sealed class ConversationListItem : CommunityToolkit.Mvvm.ComponentModel.ObservableObject
{
    public string Id { get; }
    public string? ProjectId { get; init; }
    private string _title;
    public string Title => _title;
    private string _searchQuery = string.Empty;
    public string SearchQuery => _searchQuery;
    private string _searchSnippet = string.Empty;
    public string SearchSnippet => _searchSnippet;
    public bool HasSearchSnippet => _searchSnippet.Length > 0;
    private DateTimeOffset _updatedAt;
    public DateTimeOffset UpdatedAt => _updatedAt;
    /// <summary>Three-way sidebar group (Byok / Chat / Work).</summary>
    private AppMode _group;
    public AppMode Group => _group;
    /// <summary>Back-compat: true for any non-MolaGPT-account conversation (Byok group).</summary>
    public bool IsByok => Group == AppMode.Byok;
    public bool IsWork => Group == AppMode.Work;
    public bool IsMolaGptAccountConversation => Group is AppMode.Chat or AppMode.Work;
    private bool _isImageTask;
    public bool IsImageTask => _isImageTask;
    private bool _pinned;
    public bool Pinned => _pinned;
    public string IconGlyph => IsImageTask ? "\uE91B" : IsWork ? "\uE756" : "\uE8BD";

    private string _tag = string.Empty;
    /// <summary>Where the conversation belongs, when the rows around it leave that open.</summary>
    public string Tag => _tag;
    public bool HasTag => _tag.Length > 0;

    private bool _isUnderProject;
    /// <summary>Listed under its project, so indented and without an icon.</summary>
    public bool IsUnderProject => _isUnderProject;

    private bool _isUnderDay;

    internal void RefreshTimeLabel() => OnPropertyChanged(nameof(TimeLabel));

    internal void Place(string tag, bool inProject = false, bool underDay = false)
    {
        if (SetProperty(ref _tag, tag, nameof(Tag))) OnPropertyChanged(nameof(HasTag));
        SetProperty(ref _isUnderProject, inProject, nameof(IsUnderProject));
        if (_isUnderDay == underDay) return;
        _isUnderDay = underDay;
        OnPropertyChanged(nameof(TimeLabel));
    }

    private bool _isAwaitingQuestion;
    public bool IsAwaitingQuestion
    {
        get => _isAwaitingQuestion;
        set => SetProperty(ref _isAwaitingQuestion, value);
    }

    private bool _isGenerating;
    public bool IsGenerating
    {
        get => _isGenerating;
        set => SetProperty(ref _isGenerating, value);
    }

    private string? _personaLabel;
    /// <summary>Name of the persona bound to this conversation, or null.</summary>
    public string? PersonaLabel
    {
        get => _personaLabel;
        set
        {
            if (SetProperty(ref _personaLabel, value)) OnPropertyChanged(nameof(Hint));
        }
    }

    /// <summary>The row's tooltip: the whole title, and the persona the row has no room for.</summary>
    public string Hint => string.IsNullOrWhiteSpace(PersonaLabel) ? Title : $"{Title}\n{PersonaLabel}";

    public ConversationListItem(string id, string title, DateTimeOffset updatedAt, bool isByok)
        : this(id, title, updatedAt, isByok ? AppMode.Byok : AppMode.Chat, null, false) { }

    public ConversationListItem(
        string id, string title, DateTimeOffset updatedAt, bool isByok, string? personaLabel)
        : this(id, title, updatedAt, isByok ? AppMode.Byok : AppMode.Chat, personaLabel, false) { }

    public ConversationListItem(
        string id,
        string title,
        DateTimeOffset updatedAt,
        AppMode group,
        string? personaLabel,
        bool isImageTask,
        bool pinned = false)
    {
        Id = id;
        _title = title;
        _updatedAt = updatedAt;
        _group = group;
        _isImageTask = isImageTask;
        _pinned = pinned;
        _personaLabel = personaLabel;
    }

    internal void UpdateFrom(ConversationListItem source)
    {
        if (SetProperty(ref _title, source.Title, nameof(Title))) OnPropertyChanged(nameof(Hint));
        UpdateSearchMatch(source.SearchQuery, source.SearchSnippet);
        if (SetProperty(ref _updatedAt, source.UpdatedAt, nameof(UpdatedAt)))
            OnPropertyChanged(nameof(TimeLabel));
        if (SetProperty(ref _group, source.Group, nameof(Group)))
        {
            OnPropertyChanged(nameof(IsByok));
            OnPropertyChanged(nameof(IsWork));
            OnPropertyChanged(nameof(IsMolaGptAccountConversation));
            OnPropertyChanged(nameof(IconGlyph));
        }
        if (SetProperty(ref _isImageTask, source.IsImageTask, nameof(IsImageTask)))
            OnPropertyChanged(nameof(IconGlyph));
        SetProperty(ref _pinned, source.Pinned, nameof(Pinned));
        PersonaLabel = source.PersonaLabel;
        IsGenerating = source.IsGenerating;
        IsAwaitingQuestion = source.IsAwaitingQuestion;
    }

    internal void UpdateSearchMatch(string query, string snippet)
    {
        SetProperty(ref _searchQuery, query, nameof(SearchQuery));
        if (SetProperty(ref _searchSnippet, snippet, nameof(SearchSnippet)))
            OnPropertyChanged(nameof(HasSearchSnippet));
    }

    /// <summary>
    /// Sidebar timestamp, coarsening as the row gets older: today shows the
    /// clock, the rest of this year shows month/day, anything older adds a
    /// two-digit year. Without the last tier a row from last September reads
    /// "9/12", exactly like one from this September. Under a 昨天 heading the date
    /// would repeat it, so yesterday shows the clock there too.
    /// <para>
    /// The year tier is the widest label in the list — "25/12/28" measures 52px
    /// at Font.Size.XSmall, against 30px for a clock — and it shares a
    /// fixed-width slot with the delete button, so the slot in SidebarView.axaml
    /// is sized for it. Lengthen this format and that slot has to grow with it.
    /// </para>
    /// <para>
    /// All comparisons run in local time because that is the calendar the user
    /// reads the row against; comparing against the UTC date flipped "today"
    /// eight hours early here, so conversations from this morning showed up as
    /// a date instead of a clock.
    /// </para>
    /// </summary>
    public string TimeLabel
    {
        get
        {
            var local = UpdatedAt.ToLocalTime();
            var now = DateTimeOffset.Now;
            if (local.Date == now.Date || _isUnderDay && local.Date == now.Date.AddDays(-1))
                return local.ToString("HH:mm");
            return local.Year == now.Year
                ? local.ToString("M/d")
                : local.ToString("yy/M/d");
        }
    }
}

internal sealed class BulkObservableCollection<T> : ObservableCollection<T>
{
    public void ReplaceAll(IEnumerable<T> items)
    {
        CheckReentrancy();
        Items.Clear();
        foreach (var item in items)
            Items.Add(item);

        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
