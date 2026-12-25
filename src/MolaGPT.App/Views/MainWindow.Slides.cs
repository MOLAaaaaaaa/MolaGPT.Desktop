using Avalonia.Controls;
using Avalonia.Threading;
using MolaGPT.Core.Chat;
using MolaGPT.Desktop.Services;

namespace MolaGPT.App.Views;

public partial class MainWindow
{
    private const string SlidesWorkspaceKey = "slides-workspace";
    private bool _openingSlidesWorkspace;
    private string? _slidesModeAccount;
    private string? _slidesWorkspaceAccount;
    private Window? _slidesWorkspaceWindow;
    private SlidesAccess? _slidesHomeAccess;

    private void WireSlidesHome()
    {
        PART_SlidesHome.StyleSelectionChanged += (_, selection) =>
        {
            _composer.UpdateSlidesStyle(selection.StyleId, selection.StyleName, selection.Brand);
            PART_Composer.FocusInput();
        };
        PART_SlidesHome.LibraryRequested += async (_, _) => await ShowSlidesLibraryAsync();
        PART_SlidesHome.NotificationRequested += (_, n) =>
        {
            if (n.IsError) _notifications.Error(n.Title, n.Detail, SlidesWorkspaceKey);
            else _notifications.Success(n.Title, n.Detail, SlidesWorkspaceKey);
        };
        _composer.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(ViewModels.ComposerViewModel.IsSlidesModeActive)
                or nameof(ViewModels.ComposerViewModel.SlidesMode))
                UpdateSlidesHomeVisibility();
        };
        _chat.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(ViewModels.ChatViewModel.IsEmpty)
                or nameof(ViewModels.ChatViewModel.IsConversationLoading))
                UpdateSlidesHomeVisibility();
        };
    }

    private void UpdateSlidesHomeVisibility()
    {
        var show = _composer.IsSlidesModeActive && _chat.IsEmpty && !_chat.IsConversationLoading;
        var changed = PART_SlidesHome.IsVisible != show;
        PART_SlidesHome.IsVisible = show;
        PART_Transcript.IsVisible = !show;
        if (show)
        {
            PART_SlidesHome.Activate(
                _slides,
                _slidesHomeAccess,
                _composer.SlidesMode?.StyleId,
                _composer.SlidesMode?.Brand ?? true);
            if (changed) Rendering.PageEntranceMotion.Play(PART_SlidesHome);
        }
        else
        {
            PART_SlidesHome.Deactivate();
            if (changed) Rendering.PageEntranceMotion.Play(PART_Transcript);
        }
    }

    private async Task EnterSlidesModeAsync()
    {
        if (_openingSlidesWorkspace || !_composer.IsSlidesMenuVisible || _composer.IsSlidesModeActive) return;
        _openingSlidesWorkspace = true;
        try
        {
            if (!await OpenLoginAsync(this)) return;
            if (!_composer.IsSlidesMenuVisible || _composer.IsSlidesModeActive) return;
            var account = _slides.Account;
            var conversation = _chat.ConversationId;

            var access = await _slides.GetAccessAsync(CancellationToken.None);
            if (account != _slides.Account || conversation != _chat.ConversationId
                || !_composer.IsSlidesMenuVisible || _composer.IsSlidesModeActive) return;
            if (!access.CanCreate || !_chat.AccountProvidersAllowed)
            {
                _notifications.Warning("当前账户暂未开放 PPT 制作", key: SlidesWorkspaceKey);
                return;
            }
            if (_chat.ActiveProvider is not { Kind: ProviderKind.MolaGptProxy } provider) return;
            var available = provider.Models.Where(model => access.Models.Contains(model.MolaGptModelKey)).ToArray();
            if (available.Length == 0)
            {
                _notifications.Warning("PPT 制作模型暂不可用", key: SlidesWorkspaceKey);
                return;
            }
            var preferred = available.FirstOrDefault(model => model.Id == _chat.ActiveModel?.Id)
                ?? available.FirstOrDefault(model => model.MolaGptModelKey == access.PreferredModel)
                ?? available[0];
            ApplySlidesModel(provider, preferred);
            _slidesModeAccount = account;
            _slidesHomeAccess = access;
            _composer.EnterSlidesMode(access.Models, null, null, true);
            PART_Composer.FocusInput();
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or OperationCanceledException or InvalidOperationException)
        {
            _notifications.Error("无法进入 PPT 制作", ex.Message, SlidesWorkspaceKey);
        }
        finally
        {
            _openingSlidesWorkspace = false;
        }
    }

    private void ApplySlidesModel(IChatProvider provider, MolaGPT.Core.Models.ProviderModel model)
    {
        _chat.SetActive(provider, model);
        _composer.EnableThinking = true;
        var preferredEffort = model.MolaGptModelKey == "qwen36p" ? "xhigh" : "high";
        var levels = _composer.AvailableEffortLevels;
        if (levels.Contains(preferredEffort)) _composer.ReasoningEffort = preferredEffort;
        else if (levels.Contains("high")) _composer.ReasoningEffort = "high";
    }

    private async Task ShowSlidesLibraryAsync()
    {
        if (_openingSlidesWorkspace) return;
        _openingSlidesWorkspace = true;
        CancellationToken ct = default;
        try
        {
            if (!await OpenLoginAsync(this)) return;
            var account = _slides.Account;
            var dialog = new SlidesLibraryWindow(
                _slides,
                account,
                (title, detail, isError) =>
                {
                    if (isError) _notifications.Error(title, detail, SlidesWorkspaceKey);
                    else _notifications.Success(title, detail, SlidesWorkspaceKey);
                },
                onStyleRenamed: (id, newName) =>
                {
                    _composer.SyncSlidesStyleRenamed(id, newName);
                    PART_SlidesHome.MarkStylesDirty();
                },
                onStyleDeleted: id =>
                {
                    _composer.SyncSlidesStyleDeleted(id);
                    PART_SlidesHome.MarkStylesDirty();
                },
                onStylesMutated: () => PART_SlidesHome.MarkStylesDirty());
            _slidesWorkspaceAccount = account;
            _slidesWorkspaceWindow = dialog;
            ct = dialog.LifetimeToken;
            var completion = dialog.ShowDialog<SlidesLibraryItem?>(this);
            await Dispatcher.Yield(DispatcherPriority.Background);
            if (ct.IsCancellationRequested || account != _slides.Account) return;

            var accessTask = _slides.GetAccessAsync(ct);
            var itemsTask = _slides.ListAsync(ct);
            await Task.WhenAll(accessTask, itemsTask);
            if (ct.IsCancellationRequested || account != _slides.Account) return;

            dialog.SetContents(await accessTask, await itemsTask);
            var selected = await completion;
            if (selected is null || account != _slides.Account) return;

            var conversationId = selected.ConversationDeleted ? null : selected.ConversationId;
            if (!string.IsNullOrWhiteSpace(conversationId))
                await _main.OpenConversationAsync(conversationId);

            if (account == _slides.Account)
                OpenSlidesEditor(selected.Id, selected.Title, selected.Revision, conversationId);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or OperationCanceledException or InvalidOperationException)
        {
            if (!ct.IsCancellationRequested)
                _notifications.Error("无法打开演示文稿列表", ex.Message, SlidesWorkspaceKey);
        }
        finally
        {
            if (_slidesWorkspaceWindow is { IsVisible: true } window) window.Close();
            _openingSlidesWorkspace = false;
            _slidesWorkspaceWindow = null;
        }
    }
}
