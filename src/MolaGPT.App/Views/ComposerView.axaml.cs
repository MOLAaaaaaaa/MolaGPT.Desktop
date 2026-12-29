using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MolaGPT.Core.Chat.Agents.External;
using MolaGPT.Core.Chat.Agents.Pi;
using MolaGPT.Core.Chat.Attachments;
using MolaGPT.Core.Chat.Tools;
using MolaGPT.Core.Models;
using MolaGPT.Desktop.Services;
using MolaGPT.ViewModels;

namespace MolaGPT.App.Views;

public partial class ComposerView : UserControl
{
    public event EventHandler? SlidesRequested;
    public event EventHandler? SlidesLibraryRequested;

    public ComposerView()
    {
        InitializeComponent();

        // Tunnel, not bubble. TextBox handles Enter in a class handler — with
        // AcceptsReturn it inserts the newline and marks the event handled — and
        // class handlers run before instance ones, so a plain `KeyDown +=` never
        // saw the key at all: "Enter 发送" was on, and Enter still broke the line.
        // This is the phase WPF's PreviewKeyDown gave for free.
        PART_Input.AddHandler(KeyDownEvent, OnInputKeyDown, RoutingStrategies.Tunnel);
        PART_Approvals.ModePicked += mode => _ = PickApprovalModeAsync(mode);
        PART_Questions.PropertyChanged += OnCardVisibilityChanged;
        PART_Approvals.PropertyChanged += OnCardVisibilityChanged;
        void OnCardVisibilityChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property != IsVisibleProperty) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (!IsEffectivelyVisible || _voiceShown || TopLevel.GetTopLevel(this) is not Window { IsActive: true } window) return;
                var focused = window.FocusManager?.GetFocusedElement() as Visual;
                if (focused is null || this.IsVisualAncestorOf(focused)) FocusInput();
            }, DispatcherPriority.Loaded);
        }
        PART_Input.AddHandler(TextInputEvent, (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(PART_Input.Text) && !string.IsNullOrWhiteSpace(e.Text)
                && DataContext is ComposerViewModel vm)
                _ = PrewarmProviderAsync(vm);
        }, RoutingStrategies.Tunnel);
        PART_Input.PastingFromClipboard += (_, _) =>
        {
            if (DataContext is ComposerViewModel vm) _ = PrewarmProviderAsync(vm);
        };
        PART_ToolArea.SizeChanged += (_, e) =>
        {
            var width = e.NewSize.Width;
            PART_Tools.Classes.Set("compact", width < 460);
            // Reserve space for attachment, folder, effort and plan before sizing the project label.
            PART_ProjectChevron.IsVisible = width >= 380;
            PART_ProjectName.MaxWidth = Math.Clamp(width - (PART_ProjectChevron.IsVisible ? 240 : 226), 0, 140);
            PART_ProjectName.IsVisible = width >= 276;
            PART_PlanName.IsVisible = width >= 276;
        };
        PART_HintSpace.SizeChanged += (_, e) =>
            PART_Hint.IsVisible = e.NewSize.Width >= 160
                || (!PART_Project.IsVisible && DataContext is not ComposerViewModel { IsInjectAvailable: true });
        PART_WorkOptions.SizeChanged += (_, e) =>
        {
            var compact = e.NewSize.Width < 555;
            PART_Engines.Classes.Set("compact", compact);
            PART_PersonaName.IsVisible = !compact;
            PART_PersonaIcon.Margin = compact ? default : new Thickness(0, 0, 6, 0);
        };
        // The start page has its free space below the composer, a conversation has it above.
        foreach (var chip in new[] { PART_Persona, PART_ApprovalMode, PART_Effort,
                     PART_SearchProvider, PART_MoreTools, PART_Project })
        {
            var menu = (PopupFlyoutBase)chip.Flyout!;
            menu.Opening += (_, _) => menu.Placement = DataContext is ComposerViewModel { IsStartPage: true }
                ? PlacementMode.BottomEdgeAlignedLeft : PlacementMode.TopEdgeAlignedLeft;
        }
        PART_Model.Flyout!.Opened += (_, _) => PART_ModelMenu.Open();
        PART_ModelMenu.Picked += _ => PART_Model.Flyout.Hide();
        PART_Attach.Click += OnAttachClick;
        PART_SlidesExit.Click += (_, _) =>
        {
            (DataContext as ComposerViewModel)?.ExitSlidesMode();
            FocusInput();
        };
        PART_MenuSlidesCreate.Click += (_, _) =>
        {
            PART_MoreTools.Flyout?.Hide();
            if (DataContext is ComposerViewModel { IsSlidesModeActive: true } vm)
            {
                vm.ExitSlidesMode();
                FocusInput();
            }
            else
            {
                SlidesRequested?.Invoke(this, EventArgs.Empty);
            }
        };
        PART_MenuSlidesLibrary.Click += (_, _) =>
        {
            PART_MoreTools.Flyout?.Hide();
            SlidesLibraryRequested?.Invoke(this, EventArgs.Empty);
        };
        PART_SearchProviderList.AddHandler(Button.ClickEvent, OnSearchProviderRowClicked,
            RoutingStrategies.Bubble);
        if (PART_SearchProvider.Flyout is { } searchFlyout)
            searchFlyout.Opened += (_, _) => (DataContext as ComposerViewModel)?.RefreshSearchProviderUi();
        if (PART_Effort.Flyout is { } effortFlyout)
            effortFlyout.Opened += (_, _) =>
            {
                if (PART_EffortSlider.IsVisible)
                    Dispatcher.UIThread.Post(() => PART_EffortSlider.Focus(), DispatcherPriority.Loaded);
            };
        PART_ClearPersona.Click += (_, _) => ClearPersona();
        PART_NewPersona.Click += (_, _) => OpenPersonaSettings(true);
        PART_ManagePersonas.Click += (_, _) => OpenPersonaSettings(false);
        PART_PersonaSearch.TextChanged += (_, _) => RefreshPersonaRows();
        PART_PersonaSearch.AddHandler(KeyDownEvent, OnPersonaSearchKeyDown, RoutingStrategies.Tunnel);
        PART_ClearPersonaSearch.Click += (_, _) =>
        {
            PART_PersonaSearch.Clear();
            PART_PersonaSearch.Focus();
        };
        PART_RoleNewChat.Click += (_, _) =>
        {
            if (DataContext is not ComposerViewModel vm || vm.Chat.ActivePersonaId is not { } id) return;
            PART_Persona.Flyout?.Hide();
            try { vm.Chat.StartRoleConversation(id); }
            catch (Exception ex) { PersonaSelectionFailed?.Invoke(this, ex.Message); }
            FocusInput();
        };
        if (PART_Persona.Flyout is { } personaFlyout)
            personaFlyout.Opened += (_, _) =>
            {
                RefreshPersonaRows();
                Dispatcher.UIThread.Post(() =>
                {
                    PART_PersonaSearch.Focus();
                    PART_PersonaSearch.SelectAll();
                });
            };

        if (PART_ContextGauge.Flyout is { } usageFlyout)
        {
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
            timer.Tick += (_, _) => (DataContext as ComposerViewModel)?.ContextGauge.Usage.RefreshCommand.Execute(null);
            usageFlyout.Opened += (_, _) => timer.Start();
            usageFlyout.Closed += (_, _) => timer.Stop();
        }

        // Drop is handled on the whole card, not just the text box: dropping on
        // the padding around the input is the same gesture to a user.
        PART_Shell.AddHandler(DragDrop.DragOverEvent, OnDragOver);
        PART_Shell.AddHandler(DragDrop.DropEvent, OnDrop);

        // 「基于此修改」 puts a reference in the composer; the caret should be
        // waiting there for the instruction that goes with it.
        ComposerViewModel? observed = null;
        DataContextChanged += (_, _) =>
        {
            if (observed is not null) observed.FocusRequested -= OnFocusRequested;
            observed = DataContext as ComposerViewModel;
            if (observed is not null) observed.FocusRequested += OnFocusRequested;
            ObserveVoice(observed?.Voice);
        };

        PART_Mic.Click += (_, _) => _voice?.Toggle(PART_Input.SelectionStart, PART_Input.SelectionEnd);
        // PART_Input is hidden while a take runs, so its own key handler never sees these.
        AddHandler(KeyDownEvent, OnVoiceKeyDown, RoutingStrategies.Tunnel);
    }

    internal WorkEnginePicker Engines => PART_Engines;
    internal ModelMenuView Models => PART_ModelMenu;
    internal void ShowModels(Button header)
    {
        var button = DataContext is ComposerViewModel { Chat.IsExternalAgent: true } ? PART_AgentModel : PART_Model;
        var flyout = (Flyout)button.Flyout!;
        if (flyout.Content is Control panel) panel.DataContext = DataContext;
        flyout.ShowAt(button.IsVisible ? button : header);
    }
    internal async void ShowProjects(Button anchor)
    {
        if (PART_Project.Flyout is not Flyout flyout) return;
        if (flyout.Content is Control panel) panel.DataContext = DataContext;
        flyout.ShowAt(anchor);
        if (DataContext is not ComposerViewModel vm) return;
        try { await vm.RefreshAgentProjectsAsync(); }
        catch (Exception ex)
        {
            (TopLevel.GetTopLevel(this) as MainWindow)?.NotificationCenter.Error("无法读取项目", ex.Message, "agent-projects");
        }
    }

    public event EventHandler? ApprovalSettingsRequested;

    public event EventHandler? ProjectFolderRequested;

    public event EventHandler<ProjectItemViewModel>? EditProjectRequested;

    private void OnEditProject(object? sender, RoutedEventArgs e)
    {
        PART_Project.Flyout?.Hide();
        if ((DataContext as ComposerViewModel)?.Chat.ActiveProject is { } project)
            EditProjectRequested?.Invoke(this, project);
    }

    private void OnPickProject(object? sender, RoutedEventArgs e)
    {
        // Read before the flyout closes and takes the row's data context with it.
        var choice = (sender as Control)?.DataContext;
        PART_Project.Flyout?.Hide();
        if (DataContext is not ComposerViewModel { CanChooseProject: true } vm) return;
        try
        {
            vm.Chat.ActiveProjectId = choice is ExternalAgentProject project
                ? vm.Chat.Projects!.Add(project.Path, project.Name).Id
                : (choice as ProjectItemViewModel)?.Id;
        }
        catch (InvalidOperationException ex)
        {
            (TopLevel.GetTopLevel(this) as MainWindow)?.NotificationCenter.Error("无法使用这个文件夹", ex.Message, "project");
        }
    }

    private void OnPickAgentModel(object? sender, RoutedEventArgs e)
    {
        var model = ((sender as Control)?.DataContext as AgentModelItem)?.Model;
        PART_AgentModel.Flyout?.Hide();
        if (DataContext is ComposerViewModel vm) vm.AgentModel = model;
    }

    private void OnPickProjectFolder(object? sender, RoutedEventArgs e)
    {
        PART_Project.Flyout?.Hide();
        ProjectFolderRequested?.Invoke(this, EventArgs.Empty);
    }

    public event EventHandler? SearchSettingsRequested;

    public event EventHandler<string?>? ProviderToolsRequested;

    private void OnSearchProviderRowClicked(object? sender, RoutedEventArgs e)
    {
        if (e.Source is not Button { DataContext: SearchProviderChoice choice, IsEnabled: true }
            || DataContext is not ComposerViewModel vm) return;
        vm.SelectSearchProviderCommand.Execute(choice);
        PART_SearchProvider.Flyout?.Hide();
    }

    private void OnOpenSearchSettings(object? sender, RoutedEventArgs e)
    {
        PART_SearchProvider.Flyout?.Hide();
        SearchSettingsRequested?.Invoke(this, EventArgs.Empty);
    }

    private void OnOpenBuiltinSearchSettings(object? sender, RoutedEventArgs e)
    {
        PART_SearchProvider.Flyout?.Hide();
        var providerId = (DataContext as ComposerViewModel)?.ActiveBuiltinSearchProviderId;
        ProviderToolsRequested?.Invoke(this, providerId);
    }

    private void OnOpenApprovalSettings(object? sender, RoutedEventArgs e)
    {
        PART_ApprovalMode.Flyout?.Hide();
        ApprovalSettingsRequested?.Invoke(this, EventArgs.Empty);
    }

    private void OnPickApprovalMode(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { Tag: string tag } || !Enum.TryParse<ToolPermissionMode>(tag, out var mode)) return;
        PART_ApprovalMode.Flyout?.Hide();
        _ = PickApprovalModeAsync(mode);
    }

    private async Task PickApprovalModeAsync(ToolPermissionMode mode)
    {
        if (DataContext is not ComposerViewModel vm || mode == vm.ApprovalMode
            || mode == ToolPermissionMode.FullAccess && !vm.IsFullAccessSelectable
            || mode == ToolPermissionMode.AutoReview && !vm.IsAutoReviewSelectable) return;
        if (mode == ToolPermissionMode.FullAccess)
        {
            if (TopLevel.GetTopLevel(this) is not Window owner) return;
            if (!await FullAccessConfirmWindow.AskAsync(owner)) return;
        }
        vm.SetApprovalMode(mode);
    }

    private void OnFocusRequested() => Dispatcher.UIThread.Post(() =>
    {
        if (PART_Questions.IsVisible) { PART_Questions.FocusAnswer(); return; }
        if (PART_Approvals.IsVisible) { PART_Approvals.Focus(); return; }
        PART_Input.Focus();
        PART_Input.CaretIndex = PART_Input.Text?.Length ?? 0;
    });

    private void OnInspectTask(object? sender, RoutedEventArgs e) => PART_Tasks.Flyout?.Hide();

    public void FocusInput()
    {
        if (PART_Questions.IsVisible) PART_Questions.FocusAnswer();
        else if (PART_Approvals.IsVisible) PART_Approvals.Focus();
        else PART_Input.Focus();
    }

    public void FocusInputAtEnd() => OnFocusRequested();

    /// <summary>
    /// A picture handed over from elsewhere in the window (the canvas's
    /// 「附图提问」). Goes through the same intake as a paste, so a model
    /// without vision refuses it the same way; the caret then waits for the
    /// question.
    /// </summary>
    public void AttachImage(byte[] bytes, string fileName)
    {
        if (DataContext is not ComposerViewModel vm) return;
        var count = vm.Attachments.Count;
        Queue(vm, AttachmentIntake.FromBytes(bytes, fileName, Capabilities(vm)));
        if (vm.Attachments.Count > count) OnFocusRequested();
    }

    public event EventHandler<bool>? PersonaSettingsRequested;
    public event EventHandler<string>? PersonaSelectionFailed;

    private void RefreshPersonaRows()
    {
        if (DataContext is not ComposerViewModel vm) return;

        PART_ClearPersona.IsVisible = !string.IsNullOrWhiteSpace(vm.Chat.ActivePersonaId);
        PART_RoleNewChat.IsEnabled = vm.Chat.CanEditHistory && vm.Chat.ActivePersonaId is not null;
        PART_ClearPersonaSearch.IsVisible = !string.IsNullOrEmpty(PART_PersonaSearch.Text);
        var search = PART_PersonaSearch.Text?.Trim() ?? "";
        var rows = vm.Personas?.Personas
            .Where(persona => search.Length == 0 || persona.Name.Contains(search, StringComparison.OrdinalIgnoreCase)
                || persona.Preview.Contains(search, StringComparison.OrdinalIgnoreCase)
                || persona.TagsText.Contains(search, StringComparison.OrdinalIgnoreCase)
                || persona.Profile.Creator.Contains(search, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(persona => persona.Pinned).ThenBy(persona => persona.SortOrder)
            .Select(persona => new PersonaSelectorRow(
                persona.Id,
                persona.Avatar ?? persona.DisplayAvatar,
                persona.Name,
                persona.Preview,
                persona.ModeLabel,
                string.Equals(persona.Id, vm.Chat.ActivePersonaId, StringComparison.Ordinal)))
            .ToArray() ?? [];
        PART_PersonaList.ItemsSource = rows;
        // Two different empties, two different sentences: "you have no roles" is
        // an invitation, "your search matched nothing" is a dead end.
        PART_PersonaEmpty.IsVisible = rows.Length == 0;
        PART_PersonaEmpty.Text = search.Length > 0 ? "未找到匹配的角色" : "暂无角色";
    }

    private void ClearPersona()
    {
        if (DataContext is not ComposerViewModel vm) return;
        vm.Chat.SaveActivePersona(null);
        PART_Persona.Flyout?.Hide();
        FocusInput();
    }

    private void OnPickPersona(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { Tag: string id } || string.IsNullOrWhiteSpace(id)) return;
        PickPersona(id);
    }

    private void OnPersonaSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None || e.Key is not (Key.Down or Key.Up or Key.Enter)) return;
        var rows = PART_PersonaList.GetVisualDescendants().OfType<Button>();
        var row = e.Key == Key.Up ? rows.LastOrDefault() : rows.FirstOrDefault();
        if (row is null) return;

        e.Handled = true;
        if (e.Key == Key.Enter && row.Tag is string id) PickPersona(id);
        else
        {
            row.Focus(NavigationMethod.Directional);
            row.BringIntoView();
        }
    }

    internal void PickPersona(string id)
    {
        if (DataContext is not ComposerViewModel vm) return;

        try { vm.Chat.SaveActivePersona(id); }
        catch (Exception ex) { PersonaSelectionFailed?.Invoke(this, ex.Message); }
        PART_Persona.Flyout?.Hide();
        FocusInput();
    }

    private void OpenPersonaSettings(bool startNew)
    {
        PART_Persona.Flyout?.Hide();
        PersonaSettingsRequested?.Invoke(this, startNew);
    }

    /// <summary>
    /// Enter sends, Shift+Enter inserts a newline — unless the user turned that
    /// off in settings, in which case the roles swap. The preference is read
    /// through the view model rather than cached, because a local copy of it
    /// silently drifted from the settings page once already.
    /// </summary>
    private void OnInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not ComposerViewModel vm) return;

        if (e.Key == Key.V && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            _ = TryPasteAttachmentsAsync(vm);
            return;
        }

        if (e.Key != Key.Enter) return;

        // Alt+Enter uses the other running-turn delivery mode.
        if (e.KeyModifiers.HasFlag(KeyModifiers.Alt))
        {
            e.Handled = true;
            var alternate = vm.QueueDuringTaskByDefault ? vm.SteerCommand : vm.QueueCommand;
            if (alternate.CanExecute(null)) alternate.Execute(null);
            return;
        }

        // Ctrl+Enter always sends, in both preference modes.
        var wantsSend = e.KeyModifiers.HasFlag(KeyModifiers.Control)
            || (vm.EnterToSend && !e.KeyModifiers.HasFlag(KeyModifiers.Shift));

        if (!wantsSend) return;

        e.Handled = true;
        // Mid-turn the normal send shortcut uses the configured delivery mode.
        if (vm.IsSending)
        {
            if (vm.SendDuringTaskCommand.CanExecute(null)) vm.SendDuringTaskCommand.Execute(null);
            return;
        }
        if (vm.SendCommand.CanExecute(null)) vm.SendCommand.Execute(null);
    }

    private static async Task PrewarmProviderAsync(ComposerViewModel vm)
    {
        if (vm.Chat.ActiveProvider is not PiWorkProvider provider) return;
        try { await provider.PrewarmAsync().ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { DiagnosticLog.Write("pi-work", "预热 Agent 运行时失败：" + ex.Message); }
    }

    // ---- attachments -------------------------------------------------------

    private async void OnAttachClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ComposerViewModel vm) return;
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage) return;

        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择图片或文件",
            AllowMultiple = true
        });

        foreach (var file in files)
        {
            if (file.TryGetLocalPath() is { Length: > 0 } path) AddFromPath(vm, path);
        }
    }

    /// <summary>
    /// Read one file from disk and queue it. Shared by the attach button,
    /// clipboard paste and drag-and-drop so all three enforce the same limits.
    /// </summary>
    private void AddFromPath(ComposerViewModel vm, string path) =>
        Queue(vm, AttachmentIntake.FromFile(path, Capabilities(vm)));

    /// <summary>
    /// A refused attachment reports why and is skipped; the caller keeps going
    /// with the rest of the batch. Silently dropping one file out of five is the
    /// failure mode this avoids.
    /// </summary>
    private void Queue(ComposerViewModel vm, AttachmentIntakeResult result)
    {
        if (result.Attachment is { } attachment)
        {
            vm.Attachments.Add(attachment);
            _ = PrewarmProviderAsync(vm);
            return;
        }

        Notify(result.Error ?? "无法添加该附件。");
    }

    private static AttachmentIntakeCapabilities Capabilities(ComposerViewModel vm) =>
        new(vm.CanAcceptImageAttachments, vm.CanProcessOpaqueFiles);

    private void Notify(string message)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner) return;

        var dialog = new MolaDialogWindow("附件");
        var body = new StackPanel
        {
            Margin = new Avalonia.Thickness(24),
            Spacing = 18,
            Children =
            {
                new TextBlock { Text = message, TextWrapping = Avalonia.Media.TextWrapping.Wrap }
            }
        };

        var ok = new Button
        {
            Content = "好",
            Classes = { "primary" },
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right
        };
        ok.Click += (_, _) => dialog.Close();
        body.Children.Add(ok);
        dialog.SetBody(body);

        _ = dialog.ShowDialog(owner);
    }

    /// <summary>
    /// Ctrl+V: queue clipboard files or a pasted bitmap. Plain text is left
    /// alone so the TextBox pastes it normally — the handler does not mark the
    /// event handled, because deciding requires an await and by then the key
    /// event has already been delivered.
    /// </summary>
    private async Task TryPasteAttachmentsAsync(ComposerViewModel vm)
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null) return;

        try
        {
            // Avalonia 12 hands back an IAsyncDataTransfer that the caller owns.
            using var data = await clipboard.TryGetDataAsync();
            if (data is null) return;

            if (data.Contains(DataFormat.File)
                && await data.TryGetFilesAsync() is { Length: > 0 } files)
            {
                foreach (var item in files)
                {
                    if (item.TryGetLocalPath() is { Length: > 0 } path) AddFromPath(vm, path);
                }
                return;
            }

            // A screenshot arrives as a bitmap, not a file. Re-encode it to PNG
            // because that is what the attachment pipeline stores and sends.
            if (data.Contains(DataFormat.Bitmap)
                && await data.TryGetBitmapAsync() is { } bitmap)
            {
                using (bitmap)
                {
                    using var buffer = new MemoryStream();
                    bitmap.Save(buffer, PngBitmapEncoderOptions.Default);
                    Queue(vm, AttachmentIntake.FromBytes(
                        buffer.ToArray(), $"粘贴图片_{DateTime.Now:HHmmss}.png", Capabilities(vm)));
                }
            }

            // Anything else (plain text) is left for the TextBox's own paste.
        }
        catch
        {
            // The clipboard is shared state and can be locked by another process
            // mid-read; a failed paste is not worth surfacing.
        }
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        var isFileDrop = e.DataTransfer.Contains(DataFormat.File);
        e.DragEffects = isFileDrop && !PART_Questions.IsVisible ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = isFileDrop;
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        if (DataContext is not ComposerViewModel vm) return;
        if (e.DataTransfer.TryGetFiles() is not { Length: > 0 } files) return;

        e.Handled = true;
        if (PART_Questions.IsVisible) return;
        foreach (var item in files)
        {
            if (item.TryGetLocalPath() is not { Length: > 0 } path) continue;

            // Dropping a folder is a common mis-drop; say so instead of failing
            // with a bare read error.
            if (Directory.Exists(path))
            {
                Notify($"{Path.GetFileName(path)} 是文件夹，请拖入具体的文件。");
                continue;
            }
            AddFromPath(vm, path);
        }
    }

    private void OnRemoveAttachment(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ComposerViewModel vm) return;
        if (sender is Control { DataContext: Attachment attachment })
            vm.Attachments.Remove(attachment);

        // Stop the click reaching the card, which would open the preview.
        e.Handled = true;
    }

    private async void OnEditAttachment(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (DataContext is not ComposerViewModel vm
            || sender is not Control { DataContext: Attachment attachment }
            || !attachment.IsImage || attachment.Bytes.Length == 0
            || TopLevel.GetTopLevel(this) is not Window owner) return;

        var conversationId = vm.Chat.ConversationId;
        try
        {
            var editor = new ImageAttachmentEditorWindow(attachment.Bytes)
            {
                Width = Math.Min(900, owner.Bounds.Width),
                Height = Math.Min(680, owner.Bounds.Height),
            };
            var bytes = await editor.ShowDialog<byte[]?>(owner);
            if (bytes is null || !ReferenceEquals(DataContext, vm) || vm.Chat.ConversationId != conversationId) return;

            var index = -1;
            for (var i = 0; i < vm.Attachments.Count; i++)
            {
                if (!ReferenceEquals(vm.Attachments[i], attachment)) continue;
                index = i;
                break;
            }
            if (index < 0) return;

            var name = Path.ChangeExtension(attachment.FileName ?? "图片", ".png");
            var result = AttachmentIntake.FromBytes(bytes, name, Capabilities(vm));
            if (result.Attachment is not { } edited)
            {
                (owner as MainWindow)?.NotificationCenter.Error("无法保存图片", result.Error, "attachment-edit");
                return;
            }

            vm.Attachments[index] = edited;
            OnFocusRequested();
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            (owner as MainWindow)?.NotificationCenter.Error("无法编辑图片", ex.Message, "attachment-edit");
        }
    }

    /// <summary>Clicking an image chip opens it full size; other kinds do
    /// nothing, matching the original.</summary>
    private void OnAttachmentCardClick(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton != MouseButton.Left) return;
        if (sender is not Control { DataContext: Attachment attachment }) return;
        if (!attachment.IsImage || attachment.Bytes is not { Length: > 0 } bytes) return;
        if (TopLevel.GetTopLevel(this) is not Window owner) return;

        _ = ImagePreviewWindow.ShowAsync(owner, bytes, attachment.FileName);
        e.Handled = true;
    }

    private VoiceInputViewModel? _voice;
    private bool _voiceShown;

    private void ObserveVoice(VoiceInputViewModel? voice)
    {
        if (_voice is not null)
        {
            _voice.PropertyChanged -= OnVoiceChanged;
            _voice.CaretRequested -= OnVoiceCaret;
        }
        _voice = voice;
        if (voice is null) return;
        voice.PropertyChanged += OnVoiceChanged;
        voice.CaretRequested += OnVoiceCaret;
    }

    private void OnVoiceChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (_voice is not { } voice) return;
        if (e.PropertyName is nameof(VoiceInputViewModel.Transcript) or nameof(VoiceInputViewModel.PanelStatus))
        {
            Dispatcher.UIThread.Post(() => PART_VoiceScroll.ScrollToEnd(), DispatcherPriority.Background);
            return;
        }
        if (e.PropertyName != nameof(VoiceInputViewModel.IsActive) || voice.IsActive == _voiceShown) return;
        _voiceShown = voice.IsActive;
        if (_voiceShown)
        {
            // Same height as the box it covers: the composer must not jump while words arrive.
            PART_VoicePanel.Height = Math.Max(PART_Input.MinHeight, PART_Input.Bounds.Height);
            PART_Input.Opacity = 0;
            PART_Input.IsHitTestVisible = false;
            PART_Input.Focusable = false;
            Dispatcher.UIThread.Post(() => PART_VoicePanel.Focus(), DispatcherPriority.Input);
            return;
        }
        PART_VoicePanel.Height = double.NaN;
        PART_Input.Opacity = 1;
        PART_Input.IsHitTestVisible = true;
        PART_Input.Focusable = true;
        // Back to the box when the take ended from inside the composer (panel, 取消, 舍弃),
        // whose controls are hiding; focus elsewhere in the window stays where it is.
        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Visual;
        if (focused is null || this.IsVisualAncestorOf(focused)) FocusInput();
    }

    /// <summary>Puts the caret right after the inserted words, not at the end the way FocusRequested does.</summary>
    private void OnVoiceCaret(int caret) => Dispatcher.UIThread.Post(() =>
    {
        FocusInput();
        var index = Math.Min(caret, PART_Input.Text?.Length ?? 0);
        PART_Input.SelectionStart = index;
        PART_Input.SelectionEnd = index;
        PART_Input.CaretIndex = index;
    }, DispatcherPriority.Input);

    private void OnVoicePrivacy(object? sender, RoutedEventArgs e) => MolaGPT.App.Rendering.LinkLauncher.Open(MolaGPT.Core.Voice.VoiceLinks.VolcPrivacy);
    private void OnVoiceTerms(object? sender, RoutedEventArgs e) => MolaGPT.App.Rendering.LinkLauncher.Open(MolaGPT.Core.Voice.VoiceLinks.VolcTerms);

    private void OnVoiceKeyDown(object? sender, KeyEventArgs e)
    {
        // Only from the transcript panel: Enter on a focused button or in another box keeps its own meaning.
        if (_voice is not { IsActive: true } voice || e.Source is not Visual source) return;
        if (source != PART_VoicePanel && (!PART_VoicePanel.IsVisualAncestorOf(source)
            || source.GetSelfAndVisualAncestors().Any(v => v is Button or TextBox))) return;
        if (e.Key == Key.Escape)
        {
            voice.Cancel();
            e.Handled = true;
            return;
        }
        if (e.Key != Key.Enter || !voice.IsRecording || DataContext is not ComposerViewModel vm) return;
        var send = e.KeyModifiers == KeyModifiers.Control || (vm.EnterToSend && e.KeyModifiers == KeyModifiers.None);
        if (!send) return;
        if (voice.CanSendNow) voice.SendNowCommand.Execute(null);
        else voice.FinishCommand.Execute(null);
        e.Handled = true;
    }
}

public sealed record PersonaSelectorRow(
    string Id,
    string Avatar,
    string Name,
    string Preview,
    string ModeLabel,
    bool IsActive)
{
    /// <summary>Collapses the second line instead of leaving an empty one: a
    /// blank sub-label still occupies its line box, so rows for personas with no
    /// summary came out taller than their content.</summary>
    public bool HasPreview => Preview.Length > 0;
}
