using System.ComponentModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MolaGPT.Core.Chat;
using MolaGPT.Core.Chat.Tools.PythonExecution;
using MolaGPT.ViewModels;

namespace MolaGPT.App.Views;

public partial class SidebarView : UserControl
{
    private const double SectionHeight = 32;
    private const double DayHeight = 26;

    private ConversationListViewModel? _vm;
    private bool _syncing;
    private readonly List<int> _headingIndices = [];
    private bool _headingsDirty = true;
    private bool _pinQueued;

    public event EventHandler? SlidesLibraryRequested;

    public SidebarView()
    {
        InitializeComponent();

        PART_List.SelectionChanged += OnSelectionChanged;
        PART_List.ContainerPrepared += (_, e) => MarkRow(e.Container, e.Index);
        PART_List.ContainerIndexChanged += (_, e) => MarkRow(e.Container, e.NewIndex);
        PART_List.AddHandler(KeyDownEvent, OnListKeyDown, RoutingStrategies.Tunnel);
        PART_List.AddHandler(ScrollViewer.ScrollChangedEvent, (_, _) => PinHeadings());
        // The pinned headings lie over the list rather than in it.
        PART_Sticky.PointerWheelChanged += (_, e) => ScrollTo(ScrollTop - e.Delta.Y * 50);
        PART_NewChat.Click += (_, _) => NewConversationRequested?.Invoke(this, EventArgs.Empty);
        PART_SlidesLibrary.Click += (_, _) => SlidesLibraryRequested?.Invoke(this, EventArgs.Empty);
        PART_NewImageTask.Click += (_, _) => NewImageTaskRequested?.Invoke(this, EventArgs.Empty);
        PART_Collapse.Click += (_, _) => CollapseRequested?.Invoke(this, EventArgs.Empty);
        DataContextChanged += (_, _) => Attach(DataContext as ConversationListViewModel);
    }


    public event EventHandler? NewConversationRequested;
    public event EventHandler? NewImageTaskRequested;
    public event EventHandler? CollapseRequested;
    public event EventHandler? AddProjectRequested;
    public event EventHandler<ProjectItemViewModel>? NewProjectConversationRequested;
    public event EventHandler<ProjectItemViewModel>? EditProjectRequested;
    public event EventHandler<ProjectItemViewModel>? RemoveProjectRequested;

    private void OnToggleChildren(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: ConversationListItem item }) _vm?.ToggleChildren(item);
        e.Handled = true;
    }

    private void OnToggleProjects(object? sender, RoutedEventArgs e)
    {
        _vm?.ToggleProjectsCommand.Execute(null);
        // The heading may be pinned over rows that are now gone.
        ScrollTo(0);
    }

    private void OnAddProject(object? sender, RoutedEventArgs e) =>
        AddProjectRequested?.Invoke(this, EventArgs.Empty);

    private void OnToggleProject(object? sender, RoutedEventArgs e) =>
        _vm?.ToggleProjectCommand.Execute((sender as Control)?.DataContext as SidebarProject);

    private void OnShowRest(object? sender, RoutedEventArgs e) =>
        _vm?.ShowRestCommand.Execute((sender as Control)?.DataContext as SidebarRest);

    private void OnProjectMore(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Control trigger) return;
        var row = trigger.GetVisualAncestors().OfType<Button>().FirstOrDefault();
        row?.ContextFlyout?.ShowAt(trigger);
    }

    private void OnProjectMenuOpening(object? sender, EventArgs e)
    {
        if (sender is not MenuFlyout menu) return;
        var project = (menu.Target?.DataContext as SidebarProject)?.Project;
        foreach (var item in menu.Items.OfType<MenuItem>())
            item.Tag = project;
    }

    private void OnPickSource(object? sender, RoutedEventArgs e)
    {
        if (_vm is not { } vm || sender is not Button { DataContext: SidebarSection section } button) return;
        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        foreach (var source in Enum.GetValues<ConversationSource>())
        {
            var count = vm.CountOf(source);
            if (source != ConversationSource.All && count == 0 && source != vm.Source) continue;
            var item = new MenuItem
            {
                Header = $"{SidebarSection.LabelOf(source)}（{count}）",
                ToggleType = MenuItemToggleType.Radio,
                IsChecked = source == vm.Source,
            };
            item.Click += (_, _) =>
            {
                vm.ShowSource(source);
                if (PART_StickySection.Child is ContentControl { Content: { } pinned } && pinned == section)
                    ScrollToTop(section);
            };
            menu.Items.Add(item);
        }
        menu.ShowAt(button);
    }

    private void OnNewProjectConversation(object? sender, RoutedEventArgs e)
    {
        // The button sits inside the project's row, which folds on click.
        e.Handled = true;
        if (ProjectOf(sender) is { } project) NewProjectConversationRequested?.Invoke(this, project);
    }

    private void OnEditProject(object? sender, RoutedEventArgs e)
    {
        if (ProjectOf(sender) is { } project) EditProjectRequested?.Invoke(this, project);
    }

    private void OnRemoveProject(object? sender, RoutedEventArgs e)
    {
        if (ProjectOf(sender) is { } project) RemoveProjectRequested?.Invoke(this, project);
    }

    private static ProjectItemViewModel? ProjectOf(object? sender) =>
        (sender as Control)?.Tag as ProjectItemViewModel
        ?? ((sender as Control)?.DataContext as SidebarProject)?.Project;

    // ---- rows --------------------------------------------------------------

    private void MarkRow(Control container, int index)
    {
        var rows = PART_List.Items;
        var heading = rows[index] is SidebarSection or SidebarDay;
        container.Classes.Set("bare", rows[index] is not ConversationListItem);
        container.Classes.Set("heading", heading);
        container.Classes.Set("spaced", heading && index > 0 && rows[index - 1] is not SidebarSection);
    }

    private double ScrollTop => PART_List.Scroll?.Offset.Y ?? 0;

    private void ScrollTo(double y)
    {
        if (PART_List.Scroll is not { } scroll) return;
        PART_List.UpdateLayout();
        scroll.Offset = new Vector(0, Math.Clamp(y, 0, Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height)));
    }

    private double? TopOf(int index) =>
        PART_List.ContainerFromIndex(index)?.TranslatePoint(default, PART_List)?.Y;

    private void ScrollToTop(object row)
    {
        var index = PART_List.Items.IndexOf(row);
        if (index < 0) return;
        PART_List.UpdateLayout();
        PART_List.ScrollIntoView(index);
        if (TopOf(index) is { } top) ScrollTo(ScrollTop + top);
    }

    /// <summary>Scrolls as little as shows the row clear of the pinned headings.</summary>
    private void Reveal(object row)
    {
        var index = PART_List.Items.IndexOf(row);
        if (index < 0) return;
        PART_List.UpdateLayout();
        PART_List.ScrollIntoView(index);
        if (TopOf(index) is { } top && top < SectionHeight + DayHeight)
            ScrollTo(ScrollTop + top - SectionHeight - DayHeight);
    }

    /// <summary>
    /// Draws the section and day the top rows belong to over the list. The next
    /// heading of the same kind pushes its predecessor out as it comes up.
    /// </summary>
    private void PinHeadings()
    {
        var rows = PART_List.Items;
        if (_headingsDirty)
        {
            _headingsDirty = false;
            _headingIndices.Clear();
            for (var i = 0; i < rows.Count; i++)
                if (rows[i] is SidebarSection or SidebarDay) _headingIndices.Add(i);
        }

        // The realized containers need not be ordered. Find the first row
        // below each sticky line without sorting or walking the entire history.
        var belowSection = int.MaxValue;
        var belowDay = int.MaxValue;
        var end = 0;
        foreach (var container in PART_List.GetRealizedContainers())
        {
            var index = PART_List.IndexFromContainer(container);
            if (index < 0 || index >= rows.Count) continue;
            var top = container.TranslatePoint(default, PART_List)?.Y ?? 0;
            if (top > 0.5) belowSection = Math.Min(belowSection, index);
            if (top > SectionHeight + 0.5) belowDay = Math.Min(belowDay, index);
            end = Math.Max(end, index + 1);
        }

        var section = Pin<SidebarSection>(PART_StickySection, belowSection, 0, SectionHeight);
        Pin<SidebarDay>(PART_StickyDay, section ? belowDay : belowSection, section ? SectionHeight : 0, DayHeight);

        bool Pin<T>(Border host, int below, double line, double height) where T : class
        {
            T? current = null;
            var shift = 0d;
            foreach (var index in _headingIndices)
            {
                if (index >= end) break;
                if (index < below)
                {
                    if (rows[index] is SidebarSection or T) current = rows[index] as T;
                }
                else if (rows[index] is T && TopOf(index) is { } next)
                {
                    shift = Math.Min(0, next - line - height);
                    break;
                }
            }
            host.IsVisible = current is not null;
            ((ContentControl)host.Child!).Content = current;
            if (shift == 0) host.RenderTransform = null;
            else if (host.RenderTransform is TranslateTransform move) move.Y = shift;
            else host.RenderTransform = new TranslateTransform(0, shift);
            return current is not null;
        }
    }

    /// <summary>Up and down go from conversation to conversation, stopping at the rows
    /// between them that do something and passing over the headings.</summary>
    private void OnListKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Up or Key.Down) || e.KeyModifiers != KeyModifiers.None || _vm is null) return;
        var focused = (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true);
        if (focused is null) return;

        e.Handled = true;
        var step = e.Key == Key.Down ? 1 : -1;
        for (var i = PART_List.IndexFromContainer(focused) + step; i >= 0 && i < _vm.Rows.Count; i += step)
        {
            var row = _vm.Rows[i];
            if (row is SidebarSection or SidebarDay) continue;
            Reveal(row);
            var container = PART_List.ContainerFromIndex(i);
            if (row is ConversationListItem)
            {
                PART_List.SelectedItem = row;
                container?.Focus(NavigationMethod.Directional);
            }
            else container?.FindDescendantOfType<Button>()?.Focus(NavigationMethod.Directional);
            return;
        }
    }

    // ---- selection ---------------------------------------------------------

    /// <summary>
    /// The view model exposes SelectedId and SelectById rather than a
    /// SelectedItem, so selection is mirrored in both directions here. The
    /// <see cref="_syncing"/> guard matters: without it, pushing the view
    /// model's id into the ListBox raises SelectionChanged, which pushes it
    /// straight back and re-enters LoadConversationAsync.
    /// </summary>
    private void Attach(ConversationListViewModel? vm)
    {
        if (_vm is not null)
        {
            _vm.PropertyChanged -= OnVmPropertyChanged;
            _vm.SelectionRestoreRequested -= OnSelectionRestoreRequested;
            _vm.QueryApplied -= OnQueryApplied;
            _vm.Rows.CollectionChanged -= OnRowsChanged;
        }
        _vm = vm;
        _headingsDirty = true;
        if (_vm is null) return;

        _vm.PropertyChanged += OnVmPropertyChanged;
        _vm.SelectionRestoreRequested += OnSelectionRestoreRequested;
        _vm.QueryApplied += OnQueryApplied;
        _vm.Rows.CollectionChanged += OnRowsChanged;
        SyncSelectionFromViewModel();
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ConversationListViewModel.SelectedId)) SyncSelectionFromViewModel();
    }

    // Rows can change places without the list growing or scrolling.
    private void OnRowsChanged(object? sender, EventArgs e)
    {
        _headingsDirty = true;
        if (_pinQueued) return;
        _pinQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _pinQueued = false;
            PinHeadings();
        }, DispatcherPriority.Loaded);
    }

    private void OnQueryApplied(object? sender, EventArgs e)
    {
        ScrollTo(0);
        if (!_vm!.HasSearchQuery && _vm.SelectedId is { } id && _vm.FindItem(id) is { } selected) Reveal(selected);
    }

    private void SyncSelectionFromViewModel()
    {
        if (_vm is null || _syncing) return;

        var target = _vm.SelectedId is { Length: > 0 } id ? _vm.FindItem(id) : null;

        _syncing = true;
        try
        {
            PART_List.SelectedItems!.Clear();
            if (target is null || !PART_List.Items.Contains(target)) return;
            PART_List.SelectedItems.Add(target);
            Reveal(target);
        }
        finally { _syncing = false; }
    }

    // ---- row actions -------------------------------------------------------

    /// <summary>Hover trash button. The id travels on Tag rather than through the
    /// DataContext so a recycled row cannot delete the wrong conversation.</summary>
    private void OnDeleteConversation(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        if (sender is Control { Tag: string id } && id.Length > 0)
            _vm.DeleteConversationCommand.Execute(id);

        // Without this the click also selects the row it just deleted.
        e.Handled = true;
    }

    private void OnDeleteConversationFromMenu(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        if (sender is MenuItem { Tag: string id } && id.Length > 0)
            _vm.DeleteConversationCommand.Execute(id);
    }

    private void OnConversationMenuOpening(object? sender, EventArgs e)
    {
        if (sender is not MenuFlyout menu) return;

        var actions = menu.Items.OfType<MenuItem>().ToArray();
        if (actions.Length != 2) return;

        var item = menu.Target?.DataContext as ConversationListItem;
        actions[0].Tag = item?.Id;
        actions[0].IsEnabled = item is not null && FolderOf(item) is not null;
        actions[1].Tag = item?.Id;
    }

    /// <summary>
    /// Opens the conversation's Python workspace — where attachments are copied
    /// and where tool runs write their artifacts.
    /// </summary>
    private void OnOpenConversationFolder(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string id } || id.Length == 0) return;
        if (_vm?.FindItem(id) is not { } item) return;
        if (FolderOf(item) is not { } folder) return;

        try
        {
            Process.Start(new ProcessStartInfo { FileName = folder, UseShellExecute = true });
        }
        catch
        {
            // Explorer refusing to open is not worth a dialog; the menu item is
            // already disabled for the cases we can predict.
        }
    }

    /// <summary>
    /// Null when the conversation cannot have a workspace — MolaGPT account
    /// chats run everything server-side — or when nothing has been written yet.
    /// The path is derivable for any id, so existence is what decides.
    /// </summary>
    internal static string? FolderOf(ConversationListItem item)
    {
        if (item.Group == AppMode.Chat) return null;
        var directory = item.WorkDir ?? PythonExecutionTool.GetSessionDirectory(item.Id);
        return Directory.Exists(directory) ? directory : null;
    }

    private void OnSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncing || _vm is null) return;

        // Shift-ranges and stray clicks reach the other rows too; those are no selection.
        if (e.AddedItems.OfType<object>().Any(row => row is not ConversationListItem))
            Dispatcher.UIThread.Post(DeselectOtherRows);

        _syncing = true;
        try
        {
            _vm.SetSelectedIds(PART_List.SelectedItems!.OfType<ConversationListItem>().Select(item => item.Id));
            if (e.AddedItems.Count > 0 && e.AddedItems[^1] is ConversationListItem clicked)
                _vm.SelectById(clicked.Id);
        }
        finally { _syncing = false; }
    }

    private void DeselectOtherRows()
    {
        var selected = PART_List.SelectedItems!;
        foreach (var row in selected.OfType<object>().Where(row => row is not ConversationListItem).ToArray())
            selected.Remove(row);
        if (selected.Count == 0) SyncSelectionFromViewModel();
    }

    private void OnSelectionRestoreRequested(object? sender, IReadOnlyList<string> selectedIds)
    {
        var selected = selectedIds.ToHashSet(StringComparer.Ordinal);
        _syncing = true;
        try
        {
            PART_List.SelectedItems!.Clear();
            foreach (var item in PART_List.Items.OfType<ConversationListItem>())
                if (selected.Contains(item.Id)) PART_List.SelectedItems.Add(item);
        }
        finally { _syncing = false; }
    }
}
