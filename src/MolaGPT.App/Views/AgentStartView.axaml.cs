using Avalonia.Controls;
using Avalonia.Interactivity;
using MolaGPT.Core.Chat.Agents.External;
using MolaGPT.ViewModels;

namespace MolaGPT.App.Views;

public partial class AgentStartView : UserControl
{
    public AgentStartView() => InitializeComponent();

    private MainViewModel _main = null!;

    public void Attach(MainViewModel main)
    {
        _main = main;
        main.Chat.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(ChatViewModel.IsWork) or nameof(ChatViewModel.IsExternalAgent)) Refresh();
        };
        if (main.Chat.Personas is { } roles) roles.PersonasChanged += (_, _) => Refresh();
        main.ConversationList.Items.CollectionChanged += (_, _) => Refresh();
        main.ConversationList.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ConversationListViewModel.ShowAccountConversations)) Refresh();
        };
        main.Composer.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(ComposerViewModel.IsStartPage) or nameof(ComposerViewModel.SubjectProject)
                or nameof(ComposerViewModel.HasAgentSessions) or nameof(ComposerViewModel.AgentSessionsError))
                Refresh();
        };
        Refresh();
    }

    private void Refresh()
    {
        var chat = _main.Chat;
        if (!_main.Composer.IsStartPage) return;
        var list = _main.ConversationList;
        var project = _main.Composer.SubjectProject?.Id;
        var recent = list.Items.Where(c => chat.IsWork
                ? !c.IsImageTask && !c.IsCloudChat && c.ProjectId == project
                    && (list.ShowAccountConversations || !c.IsMolaGptAccountConversation)
                : c.IsCloudChat)
            .OrderByDescending(c => c.UpdatedAt).Take(5).ToArray();
        PART_Recent.ItemsSource = recent;
        PART_RecentTab.IsVisible = recent.Length > 0;
        PART_SessionsTab.IsVisible = chat.IsExternalAgent && (_main.Composer.HasAgentSessions || _main.Composer.AgentSessionsError != null);
        PART_RolesTab.IsVisible = chat.IsBYOKActive && chat.Personas?.Personas.Count > 0;
        PART_Tabs.IsVisible = PART_RecentTab.IsVisible || PART_SessionsTab.IsVisible || PART_RolesTab.IsVisible;
        var current = PART_RolesTab.Classes.Contains("selected") && PART_RolesTab.IsVisible ? PART_RolesTab
            : PART_SessionsTab.Classes.Contains("selected") && PART_SessionsTab.IsVisible ? PART_SessionsTab : null;
        SelectTab(current ?? (PART_RecentTab.IsVisible ? PART_RecentTab : PART_RolesTab.IsVisible ? PART_RolesTab : PART_SessionsTab));
    }

    private void SelectTab(Button tab)
    {
        foreach (var (button, body) in new (Button, Control)[]
                 { (PART_RecentTab, PART_Recent), (PART_SessionsTab, PART_Sessions), (PART_RolesTab, PART_Roles) })
        {
            body.IsVisible = PART_Tabs.IsVisible && button == tab;
            button.Classes.Set("selected", body.IsVisible);
        }
    }

    private void OnTab(object? sender, RoutedEventArgs e) => SelectTab((Button)sender!);

    private async void OnRecent(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: ConversationListItem item })
            await _main.OpenConversationAsync(item.Id);
    }

    private void OnRole(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: PersonaItemViewModel role }) RolePicked?.Invoke(role.Id);
    }

    private void OnCreateSlides(object? sender, RoutedEventArgs e) => SlidesRequested?.Invoke();

    private void OnCreateImage(object? sender, RoutedEventArgs e) => ImageRequested?.Invoke();

    public event Action? ImageRequested;

    public event Action? SlidesRequested;
    public event Action<string>? RolePicked;
    public event Action<ExternalAgentSession>? SessionPicked;

    private void OnPickSession(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is AgentSessionItem item) SessionPicked?.Invoke(item.Session);
    }
}
