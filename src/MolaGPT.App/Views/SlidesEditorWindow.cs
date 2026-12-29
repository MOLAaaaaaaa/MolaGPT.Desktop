using System.Diagnostics;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using MolaGPT.App.Rendering;
using MolaGPT.Desktop.Services;

namespace MolaGPT.App.Views;

/// <summary>
/// Native presentation editor. The layout follows the web editor (/v2/slides/); rendering,
/// saving and merging go through the slides core so all clients produce the same pages.
/// </summary>
internal sealed partial class SlidesEditorWindow : MolaContentWindow
{
    private const string GlyphUndo = "", GlyphRedo = "", GlyphAdd = "", GlyphCopy = "",
        GlyphDelete = "", GlyphSaved = "", GlyphSync = "", GlyphAlert = "";
    private const string DownloadLabel = "下载 PPTX";
    private const string MissingImageMessage = "部分图片暂时无法读取";

    private readonly string _id, _account;
    private readonly SlidesEditorService _service;
    private readonly SlidesDocument _doc;
    private readonly SlidesPageRenderer _renderer;
    private readonly SlidesTextEditor _textEditor;
    private readonly NotificationCenter _notifications;
    private readonly Func<string, string, Task<(string RunId, Task<string?> Failure)>> _startAiEdit;
    private readonly Action<string, string> _observeCompletedRun;
    private readonly Func<string?, Task> _focusConversation;
    private readonly CancellationTokenSource _life = new();

    private readonly TextBox _title = new() { Classes = { "se-title" }, MaxLength = 200, MinWidth = 96, MaxWidth = 360 };
    private readonly TextBlock _saveGlyph = new() { Classes = { "se-glyph", "se-save" } };
    private readonly TextBlock _saveText = new() { Classes = { "se-save" }, MaxWidth = 320, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Button _undoButton, _redoButton, _insertButton, _aiButton, _historyButton, _downloadButton;
    private readonly StackPanel _thumbs = new() { Spacing = 10, Margin = new Thickness(12, 0, 12, 12) };
    private readonly Button _addPage;
    private readonly Border _working = new() { Classes = { "se-working" }, IsVisible = false };
    private readonly TextBlock _workingText = new() { FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Panel _stageHost = new() { ClipToBounds = true };
    private readonly Canvas _paper = new() { Background = Brushes.Transparent, ClipToBounds = true, Focusable = true };
    private readonly Image _image = new() { Stretch = Stretch.Fill, IsHitTestVisible = false };
    private readonly Image _layer = new() { Stretch = Stretch.Fill, IsHitTestVisible = false, IsVisible = false, RenderTransformOrigin = RelativePoint.TopLeft };
    private readonly Canvas _overlay = new() { IsHitTestVisible = false };
    private readonly StackPanel _panel = new() { Margin = new Thickness(18, 4, 18, 24) };
    private Control _skeleton = null!;
    private readonly Border _loading = new() { Classes = { "se-loading" }, IsVisible = false };
    private readonly TextBlock _loadingTitle = new() { Classes = { "se-sectitle" }, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly TextBlock _loadingDetail = new() { Classes = { "se-note" }, HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, MaxWidth = 280 };
    private readonly ProgressBar _loadingProgress = new() { Classes = { "se-progress" }, Minimum = 0, Maximum = 1, Width = 240 };
    private readonly Button _loadingRetry;
    private (long Done, long Total)? _fontProgress;
    private string? _paintError;

    private readonly Dictionary<string, Task> _assetLoads = new();
    private readonly Dictionary<string, (Image Preview, string Key, Bitmap? Bitmap, Grid Row)> _thumbnails = new();
    private readonly HashSet<string> _updated = new(StringComparer.Ordinal);
    private readonly List<JsonObject> _undo = [], _redo = [];
    private readonly DispatcherTimer _paint = new() { Interval = TimeSpan.FromMilliseconds(35) };
    private string? _mergeKey, _aiRun;
    private int _index, _paintVersion, _paintedVersion;
    private readonly List<Action> _whenPainted = [];
    private bool _building, _closed, _busy, _painting;
    private bool _finishingClose, _forceClose;
    private Task? _opening;
    private Bitmap? _bitmap;

    private JsonArray Pages => _doc.Deck["slides"]!.AsArray();
    private JsonObject Page => Pages[_index]!.AsObject();
    private JsonArray Elements => Page["elements"]!.AsArray();
    private bool Editable => !_closed && _doc.Loaded && _doc.CanEdit && !_doc.Locked && _service.Account == _account;

    public SlidesEditorWindow(string id, string? conversation, string? title,
        SlidesEditorService service, SlidesPageRenderer renderer, NotificationCenter notifications,
        Func<string, string, Task<(string RunId, Task<string?> Failure)>> startAiEdit, Action<string, string> observeCompletedRun,
        Func<string?, Task> focusConversation)
    {
        _id = id; _service = service; _renderer = renderer; _notifications = notifications;
        _startAiEdit = startAiEdit; _focusConversation = focusConversation;
        _observeCompletedRun = observeCompletedRun;
        _doc = new SlidesDocument(service, id, conversation);
        _account = _doc.Account;
        Styles.Add(EditorStyles());
        Title = title ?? "演示文稿"; Width = 1280; Height = 800; MinWidth = 900; MinHeight = 560;
        ActualThemeVariantChanged += (_, _) =>
        {
            PaintOverlay();
            if (_activity != null) BuildProperties();
        };

        _undoButton = IconButton(GlyphUndo, "撤销（Ctrl+Z）", () => _ = Guard(() => UndoAsync(false)));
        _redoButton = IconButton(GlyphRedo, "重做（Ctrl+Y）", () => _ = Guard(() => UndoAsync(true)));
        _insertButton = TextButton("插入", () => { OpenInsertMenu(); return Task.CompletedTask; }, GlyphAdd);
        _historyButton = TextButton("版本记录", HistoryAsync);
        _aiButton = TextButton("让 MolaGPT 修改", OpenAiDialogAsync);
        _downloadButton = TextButton(DownloadLabel, ExportAsync);
        _downloadButton.Classes.AddRange(["primary", "se-download"]);

        var saveState = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center, Children = { _saveGlyph, _saveText } };
        var left = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { _title, saveState } };
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right,
            Children = { _undoButton, _redoButton, _insertButton, _historyButton, _aiButton, _downloadButton }
        };
        Button WindowButton(string glyph, string tip, Action action)
        {
            var button = new Button { Classes = { "headericon" }, Content = new TextBlock { Classes = { "icon" }, Text = glyph, FontSize = 14 } };
            ToolTip.SetTip(button, tip);
            Avalonia.Automation.AutomationProperties.SetName(button, tip);
            WindowDecorationProperties.SetElementRole(button, WindowDecorationsElementRole.User);
            button.Click += (_, _) => action();
            return button;
        }
        var minimize = WindowButton("\uE921", "最小化", () => WindowState = WindowState.Minimized);
        var maximize = WindowButton("\uE922", "最大化", () => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized);
        var close = WindowButton("\uE711", "关闭", Close);
        PropertyChanged += (_, change) =>
        {
            if (change.Property != WindowStateProperty) return;
            var maximized = WindowState == WindowState.Maximized;
            ((TextBlock)maximize.Content!).Text = maximized ? "\uE923" : "\uE922";
            var label = maximized ? "还原" : "最大化";
            ToolTip.SetTip(maximize, label);
            Avalonia.Automation.AutomationProperties.SetName(maximize, label);
        };
        var caption = new StackPanel { Orientation = Orientation.Horizontal, Children = { minimize, maximize, close } };
        var headerGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 12 };
        headerGrid.Children.Add(left);
        Grid.SetColumn(actions, 1); headerGrid.Children.Add(actions);
        Grid.SetColumn(caption, 2); headerGrid.Children.Add(caption);
        // The editor's header is the window's title bar: empty space drags the window, controls stay clickable.
        var header = new Border { Classes = { "se-header" }, Child = headerGrid };
        WindowDecorationProperties.SetElementRole(header, WindowDecorationsElementRole.TitleBar);
        foreach (var control in actions.Children.Append(_title))
            WindowDecorationProperties.SetElementRole(control, WindowDecorationsElementRole.User);
        Header = header;

        _addPage = TextButton("新建页面", () => PageActionAsync("new"), GlyphAdd);
        _addPage.Margin = new Thickness(12, 10, 12, 14);
        _addPage.HorizontalAlignment = HorizontalAlignment.Center;
        var railCaption = new TextBlock { Text = "页面", Classes = { "se-caption" }, Margin = new Thickness(16, 14, 16, 10) };
        var railScroll = new ScrollViewer { Content = _thumbs, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        var railDock = new DockPanel();
        DockPanel.SetDock(railCaption, Dock.Top); railDock.Children.Add(railCaption);
        DockPanel.SetDock(_addPage, Dock.Bottom); railDock.Children.Add(_addPage);
        railDock.Children.Add(railScroll);
        var rail = new Border { Classes = { "se-rail" }, Child = railDock };

        // Until the page is drawn, its placeholder shows through: the page bitmap is opaque and covers it.
        _paper.Width = 960; _paper.Height = 540;
        _skeleton = Skeleton(960, 540, 2);
        _paper.Children.Add(_skeleton);
        _paper.Children.Add(_image);
        _paper.Children.Add(_layer);
        _loadingRetry = TextButton("重试", () => { RetryLoading(); return Task.CompletedTask; });
        _loadingRetry.HorizontalAlignment = HorizontalAlignment.Center;
        _loading.Child = new StackPanel { Spacing = 8, Children = { _loadingTitle, _loadingDetail, _loadingProgress, _loadingRetry } };
        _paper.Children.Add(_overlay);
        var stage = new Border { Padding = new Thickness(32) };
        stage.Child = new Viewbox { Stretch = Stretch.Uniform, Child = new Border { Classes = { "se-paper" }, Child = _paper } };
        _textEditor = new SlidesTextEditor(_stageHost, _id, renderer.Fonts, sha => File.Exists(_doc.Draft.AssetPath(sha)) ? _doc.Draft.AssetPath(sha) : null);
        _textEditor.Ended += () => Dispatcher.UIThread.Post(CommitTextEdit);
        _stageHost.Children.Add(stage);
        _stageHost.Children.Add(_loading);
        _stageHost.SizeChanged += (_, _) => { CommitTextEdit(); PaintOverlay(); FitPageTools(); };
        var resume = TextButton("恢复编辑", () => { StopAiTracking(); return Task.CompletedTask; });
        var viewChat = TextButton("查看对话", () => _focusConversation(_doc.Conversation));
        var workingGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 8 };
        workingGrid.Children.Add(_workingText);
        Grid.SetColumn(viewChat, 1); workingGrid.Children.Add(viewChat);
        Grid.SetColumn(resume, 2); workingGrid.Children.Add(resume);
        _working.Child = workingGrid;
        var pageTools = BuildPageTools();
        var workspace = new DockPanel { Classes = { "se-workspace" } };
        DockPanel.SetDock(pageTools, Dock.Bottom); workspace.Children.Add(pageTools);
        workspace.Children.Add(_stageHost);
        var center = new DockPanel();
        DockPanel.SetDock(_working, Dock.Top); center.Children.Add(_working);
        center.Children.Add(workspace);

        var panel = new Border
        {
            Classes = { "se-panel" },
            Child = new ScrollViewer { Content = _panel, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled }
        };
        var body = new Grid { ColumnDefinitions = new ColumnDefinitions("212,*,288") };
        body.Children.Add(rail);
        Grid.SetColumn(center, 1); body.Children.Add(center);
        Grid.SetColumn(panel, 2); body.Children.Add(panel);
        Content = body;

        _title.PropertyChanged += (_, change) =>
        {
            if (change.Property == TextBox.TextProperty && !_building && Editable && !string.IsNullOrWhiteSpace(_title.Text)
                && _title.Text != (string?)_doc.Deck["title"])
                Change(() => _doc.Deck["title"] = _title.Text, "title", false);
        };
        _title.KeyDown += (_, e) => { if (e.Key is Key.Enter or Key.Escape) { _paper.Focus(); e.Handled = true; } };
        AttachCanvas();
        AttachMenus();
        _paint.Tick += async (_, _) => { _paint.Stop(); await Guard(PaintAsync); };
        _renderer.Fonts.DownloadProgress += OnFontProgress;
        _doc.StateChanged += ShowState;
        _doc.Replaced += OnReplaced;
        _service.AiUpdated += OnAiUpdated;
        Opened += (_, _) => _opening = Guard(_doc.OpenAsync);
        Closing += OnEditorClosing;
        Closed += (_, _) =>
        {
            _closed = true; _life.Cancel(); _service.AiUpdated -= OnAiUpdated;
            _textEditor.Reset();
            _renderer.Fonts.DownloadProgress -= OnFontProgress;
            _paint.Stop(); _elapsed.Stop(); HideLayer(); _bitmap?.Dispose();
            foreach (var item in _thumbnails.Values) item.Bitmap?.Dispose();
            if (_aiRun != null) _service.Core.RunLogDrop(_aiRun);
        };
        KeyDown += OnEditorKey;
        ShowState();
    }

    private static StyleInclude EditorStyles() =>
        new(new Uri("avares://MolaGPT.Desktop/")) { Source = new Uri("avares://MolaGPT.Desktop/Views/SlidesEditorStyles.axaml") };

    public bool BelongsTo(string? account) => _account == account;
    public bool EditorClosed => _closed;
    public Task CloseSync { get; private set; } = Task.CompletedTask;

    public void ForceClose()
    {
        _forceClose = true;
        _doc.CancelSync();
        if (!_closed) Close();
    }

    public void BringToFront() { if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal; Activate(); }

    /// <summary>Opens centred on the screen <paramref name="near"/> is on, large enough to read the page comfortably.</summary>
    public void ShowNear(Window near)
    {
        if (near.Screens.ScreenFromWindow(near) is { } screen)
        {
            var area = screen.WorkingArea;
            var scaling = screen.Scaling;
            Width = Math.Clamp(area.Width / scaling * 0.9, MinWidth, 1760);
            Height = Math.Clamp(area.Height / scaling * 0.9, MinHeight, 1100);
            Position = new PixelPoint(area.X + (int)((area.Width - Width * scaling) / 2), area.Y + (int)((area.Height - Height * scaling) / 2));
        }
        Show();
    }
    public static bool CanOpenSavedPresentation(string? path) => string.Equals(Path.GetExtension(path), ".pptx", StringComparison.OrdinalIgnoreCase);
    public static void OpenSavedPresentation(string path, NotificationCenter notifications)
    {
        try
        {
            if (!CanOpenSavedPresentation(path) || !File.Exists(path)) throw new IOException("找不到已保存的 PPTX");
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex) { notifications.Error("无法打开演示文稿", ex.Message, "slides-open-file"); }
    }

    private void OnEditorClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_closed || e.Cancel) return;
        _forceClose |= e.CloseReason is WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown or WindowCloseReason.OwnerWindowClosing;
        if (!_forceClose && _textEdit != null)
        {
            e.Cancel = true;
            if (!_finishingClose) _ = Guard(FinishTextAndCloseAsync);
            return;
        }

        if (_doc.Dirty && !_doc.Persist())
        {
            if (!_forceClose) { e.Cancel = true; return; }
            _notifications.Error("无法保存演示文稿草稿", _doc.Problem, "slides-sync-" + _id);
        }
        if (_forceClose) _doc.CancelSync();
        _closed = true;
        _doc.StateChanged -= ShowState;
        _doc.Replaced -= OnReplaced;
        CloseSync = CloseDocumentAsync();
    }

    private async Task FinishTextAndCloseAsync()
    {
        _finishingClose = true;
        try
        {
            await Task.Yield();
            if (!_closed) await CommitTextEditAsync();
        }
        finally { _finishingClose = false; }
        if (!_closed) Close();
    }

    private async Task CloseDocumentAsync()
    {
        await Task.Yield();
        try
        {
            if (await _doc.CloseAsync() || _forceClose) return;
            _notifications.Warning("演示文稿修改尚未同步", "修改已保存在本机，下次打开时会继续同步。", "slides-sync-" + _id);
        }
        catch (Exception ex)
        {
            if (_forceClose) return;
            LogFailure("close_sync", ex);
            _notifications.Warning("演示文稿修改尚未同步", ex.Message, "slides-sync-" + _id);
        }
    }

    private void LogFailure(string operation, Exception error) =>
        DiagnosticLog.WriteFailure("slides", $"{operation} presentation={_id} revision={_doc.Revision}", error);

    private async Task Guard(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) when (_closed || _life.IsCancellationRequested) { }
        catch (Exception ex)
        {
            LogFailure("editor", ex);
            if (!_closed) ShowProblem(ex.Message);
        }
    }

    private Button TextButton(string label, Func<Task>? action, string? glyph = null)
    {
        var button = new Button { Classes = { "se-btn" } };
        button.Content = glyph == null ? label : new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 6,
            Children = { new TextBlock { Text = glyph, Classes = { "se-glyph" }, FontSize = 12 }, new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center } }
        };
        if (action != null) button.Click += async (_, _) => await Guard(action);
        return button;
    }

    private Button IconButton(string glyph, string tip, Action action)
    {
        var button = new Button { Classes = { "se-icon" }, Content = glyph };
        ToolTip.SetTip(button, tip);
        Avalonia.Automation.AutomationProperties.SetName(button, tip);
        button.Click += (_, _) => action();
        return button;
    }

    private void CheckAccount()
    {
        _life.Token.ThrowIfCancellationRequested();
        if (_service.Account != _account) throw new InvalidOperationException("登录账户已更改");
    }

    private string? _problem;
    private int _previewRevision;
    private readonly Dictionary<(int Revision, string Slide), byte[]> _savedPreviews = new();
    private void ShowProblem(string message)
    {
        _problem = message;
        ShowState();
    }

    private void ShowState()
    {
        if (_doc.Loaded && _previewRevision != _doc.Revision)
        {
            _previewRevision = _doc.Revision;
            _savedPreviews.Clear();
            QueueThumbnailRefresh();
        }
        var state = _doc.State;
        var problem = _problem ?? (state is SlidesSyncState.Offline or SlidesSyncState.Failed ? _doc.Problem ?? "同步失败" : null);
        _saveGlyph.Classes.Set("error", problem != null);
        _saveText.Classes.Set("error", problem != null);
        (_saveGlyph.Text, _saveText.Text) = problem != null ? (GlyphAlert, problem) : state switch
        {
            SlidesSyncState.Loading => (GlyphSync, "正在读取"),
            SlidesSyncState.Pending or SlidesSyncState.Saving => (GlyphSync, ""),
            SlidesSyncState.ReadOnly => ("", "只读"),
            _ => (GlyphSaved, ""),
        };
        ToolTip.SetTip(_saveGlyph, problem ?? state switch
        {
            SlidesSyncState.Saved => $"已同步 · 第 {_doc.Revision} 版",
            SlidesSyncState.Pending => "有修改待同步",
            SlidesSyncState.Saving => "正在同步",
            _ => null,
        });
        _title.IsReadOnly = !Editable;
        _undoButton.IsEnabled = Editable && _undo.Count > 0;
        _redoButton.IsEnabled = Editable && _redo.Count > 0;
        _insertButton.IsEnabled = _addPage.IsEnabled = Editable;
        _aiButton.IsEnabled = Editable && !_doc.ConversationDeleted && !string.IsNullOrWhiteSpace(_doc.Conversation);
        _addPage.IsVisible = _doc.CanEdit;
        _historyButton.IsVisible = _doc.CanEdit;
        _aiButton.IsVisible = _doc.CanEdit && !string.IsNullOrWhiteSpace(_doc.Conversation);
        SyncPageTools();
        UpdateLoading();
    }

    private void OnFontProgress(long done, long total) => Dispatcher.UIThread.Post(() =>
    {
        _fontProgress = done < total ? (done, total) : null;
        UpdateLoading();
    });

    /// <summary>Shown over the placeholder until the first page is drawn: reading, preparing fonts, or why it failed.</summary>
    private void UpdateLoading()
    {
        string? title = null, detail = null;
        double? progress = null;
        var retry = false;
        if (_bitmap != null) { }
        else if (_paintError != null) { title = "无法显示文稿"; detail = "演示文稿资源下载失败：" + _paintError; retry = true; }
        else if (_fontProgress is { } p)
        {
            title = "正在准备演示文稿资源";
            detail = $"{p.Done / 1048576d:0.0} / {p.Total / 1048576d:0.0} MB";
            progress = (double)p.Done / p.Total;
        }
        else if (!_doc.Loaded && _doc.Problem != null) { title = "无法读取文稿"; detail = _doc.Problem; retry = true; }
        else if (!_doc.Loaded) title = "正在读取文稿";
        _loading.IsVisible = title != null;
        _loadingTitle.Text = title;
        _loadingDetail.Text = detail;
        _loadingDetail.IsVisible = detail != null;
        _loadingProgress.IsVisible = progress != null;
        _loadingProgress.Value = progress ?? 0;
        _loadingRetry.IsVisible = retry;
    }

    private void RetryLoading()
    {
        _paintError = null;
        _problem = null;
        if (!_doc.Loaded) _ = Guard(() => _doc.PullAsync());
        else { QueuePaint(); QueueThumbnailRefresh(); }
        UpdateLoading();
    }

    /// <summary>A page outline in the placeholder colours; drawn in page units so it scales with the page or thumbnail.</summary>
    private Control Skeleton(double width, double height, double scale)
    {
        var canvas = new Canvas { Width = width, Height = height, IsHitTestVisible = false };
        canvas.Bind(Panel.BackgroundProperty, this.GetResourceObservable("Brush.Bg.Secondary"));
        foreach (var (x, y, w, h) in new[] { (64.0, 150.0, 420.0, 44.0), (64, 226, 560, 18), (64, 258, 480, 18), (64, 290, 360, 18) })
        {
            var bar = new Border { Width = w, Height = h, CornerRadius = new CornerRadius(4 * scale) };
            bar.Bind(Border.BackgroundProperty, this.GetResourceObservable("Brush.Bg.Tertiary"));
            Canvas.SetLeft(bar, x); Canvas.SetTop(bar, y);
            canvas.Children.Add(bar);
        }
        return canvas;
    }

    private void OnReplaced(SlidesReplacement change)
    {
        if (!change.SaveReconciled) { _undo.Clear(); _redo.Clear(); _mergeKey = null; }
        _index = Math.Clamp(_index, 0, Pages.Count - 1);
        if (!change.SaveReconciled && (_aiRun != null || change.Merged))
        {
            foreach (var slide in change.ChangedSlides) _updated.Add(slide);
            var first = Pages.Select(LocalSlideDraft.Id).ToList().FindIndex(change.ChangedSlides.Contains);
            if (_aiRun != null && first >= 0) _index = first;
        }
        _selection.RemoveAll(id => !Elements.OfType<JsonObject>().Any(e => LocalSlideDraft.Id(e) == id));
        RefreshAll();
    }

    private void OnAiUpdated(object? sender, (string Id, int Revision) change)
    {
        if (change.Id != _id) return;
        Dispatcher.UIThread.Post(() => { if (!_closed) _ = _doc.PullAsync(change.Revision); });
    }

    internal async Task EnsureSynced()
    {
        await CommitTextEditAsync();
        if (!_doc.Loaded && _opening != null) await _opening;
        await _doc.FlushAsync();
    }

    private void Change(Action edit, string? mergeKey = null, bool refresh = true)
    {
        if (!Editable) return;
        if (mergeKey == null || _mergeKey != mergeKey)
        {
            _undo.Add((JsonObject)_doc.Deck.DeepClone());
            if (_undo.Count > 100) _undo.RemoveAt(0);
        }
        _mergeKey = mergeKey;
        _redo.Clear(); edit(); _doc.Changed();
        _problem = null;
        if (refresh) RefreshAll();
        else { QueuePaint(); PaintOverlay(); ShowState(); }
    }

    private async Task UndoAsync(bool redo)
    {
        if (_textEdit != null) await CommitTextEditAsync();
        var from = redo ? _redo : _undo; var to = redo ? _undo : _redo;
        if (!Editable || from.Count == 0) return;
        to.Add((JsonObject)_doc.Deck.DeepClone());
        _doc.Replace(from[^1]); from.RemoveAt(from.Count - 1); _mergeKey = null;
        _index = Math.Clamp(_index, 0, Pages.Count - 1);
        _selection.RemoveAll(id => !Elements.OfType<JsonObject>().Any(e => LocalSlideDraft.Id(e) == id));
        RefreshAll();
    }

    private void SelectPage(int index)
    {
        if (!_doc.Loaded || index < 0 || index >= Pages.Count) return;
        CommitTextEdit();
        _index = index; _selection.Clear(); _mergeKey = null;
        if (_aiRun == null) _updated.Remove(LocalSlideDraft.Id(Page));
        RefreshAll();
    }

    private void RefreshAll()
    {
        if (!_doc.Loaded || _closed) return;
        _building = true;
        try
        {
            _index = Math.Clamp(_index, 0, Pages.Count - 1);
            Title = (string?)_doc.Deck["title"] ?? "演示文稿";
            if (_title.Text != Title) _title.Text = Title;
            _paper.Width = Num(_doc.Deck["size"]?["width"], 960);
            _paper.Height = Num(_doc.Deck["size"]?["height"], 540);
            _image.Width = _layer.Width = _overlay.Width = _skeleton.Width = _paper.Width;
            _image.Height = _layer.Height = _overlay.Height = _skeleton.Height = _paper.Height;
            FitPageTools();
            BuildPageList();
            BuildProperties();
            PaintOverlay();
            ShowState();
            QueuePaint();
        }
        finally { _building = false; }
    }

    private void BuildPageList()
    {
        var ids = Pages.Select(LocalSlideDraft.Id).ToHashSet();
        foreach (var removed in _thumbnails.Keys.Where(key => !ids.Contains(key)).ToArray())
        {
            _thumbnails[removed].Bitmap?.Dispose(); _thumbnails.Remove(removed);
        }
        var width = 156.0;
        var height = width * _paper.Height / Math.Max(1, _paper.Width);
        var rows = new List<Control>();
        for (var i = 0; i < Pages.Count; i++)
        {
            var id = LocalSlideDraft.Id(Pages[i]);
            if (i == _index && _aiRun == null) _updated.Remove(id);
            if (!_thumbnails.TryGetValue(id, out var item))
            {
                var preview = new Image { Stretch = Stretch.Uniform };
                var row = new Grid { Classes = { "se-thumbrow" }, ColumnDefinitions = new ColumnDefinitions("18,*"), ColumnSpacing = 4, Background = Brushes.Transparent, Cursor = new Cursor(StandardCursorType.Hand) };
                item = (preview, "", null, row);
                _thumbnails.Add(id, item);
                AttachThumbnail(row, id);
            }
            var number = new TextBlock { Text = (i + 1).ToString(), Classes = { "se-thumbno" } };
            var frame = new Grid { Height = height };
            (item.Preview.Parent as Panel)?.Children.Remove(item.Preview);
            frame.Children.Add(new Viewbox { Stretch = Stretch.Fill, Child = Skeleton(960, 540, 3) });
            frame.Children.Add(item.Preview);
            if (_updated.Contains(id))
                frame.Children.Add(new Border { Classes = { "se-badge" }, Child = new TextBlock { Text = "已更新" } });
            if (Editable)
                frame.Children.Add(new StackPanel
                {
                    Classes = { "se-thumbtools" }, Orientation = Orientation.Horizontal, Spacing = 4,
                    HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 5, 5, 0),
                    Children = { ThumbTool(GlyphCopy, "复制页面", id, "copy"), ThumbTool(GlyphDelete, "删除页面", id, "delete") }
                });
            var thumb = new Border
            {
                Classes = { "se-thumb" },
                Child = new Border { Classes = { "se-thumbcontent" }, Child = frame }
            };
            Grid.SetColumn(thumb, 1);
            item.Row.Children.Clear();
            item.Row.Children.Add(number);
            item.Row.Children.Add(thumb);
            item.Row.Classes.Set("selected", i == _index);
            rows.Add(item.Row);
        }
        if (!_thumbs.Children.SequenceEqual(rows))
        {
            _thumbs.Children.Clear();
            _thumbs.Children.AddRange(rows);
        }
        QueueThumbnailRefresh();
    }

    private Button ThumbTool(string glyph, string tip, string pageId, string action)
    {
        var button = new Button { Classes = { "se-icon" }, Content = glyph, IsEnabled = action != "delete" || Pages.Count > 1 };
        ToolTip.SetTip(button, tip);
        button.Click += async (_, e) => { e.Handled = true; await Guard(() => PageActionAsync(action, pageId)); };
        return button;
    }

    /// <summary>Click selects the page; dragging it onto another row moves it there.</summary>
    private void AttachThumbnail(Grid row, string id)
    {
        Point? start = null;
        var dragging = false;
        row.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(row).Properties.IsLeftButtonPressed) return;
            start = e.GetPosition(_thumbs); dragging = false;
            var index = Pages.Select(LocalSlideDraft.Id).ToList().IndexOf(id);
            if (index >= 0 && index != _index) SelectPage(index);
            e.Pointer.Capture(row);
        };
        row.PointerMoved += (_, e) =>
        {
            if (start is not { } origin || !Editable) return;
            if (Math.Abs(e.GetPosition(_thumbs).Y - origin.Y) > 6) dragging = true;
        };
        row.ContextRequested += (_, e) => { e.Handled = true; OpenPageMenu(row, id); };
        row.PointerReleased += (_, e) =>
        {
            e.Pointer.Capture(null);
            if (start == null) return;
            start = null;
            if (!dragging) return;
            var y = e.GetPosition(_thumbs).Y;
            var target = _thumbs.Children.Count - 1;
            for (var i = 0; i < _thumbs.Children.Count; i++)
                if (y < _thumbs.Children[i].Bounds.Bottom) { target = i; break; }
            MovePage(Pages.Select(LocalSlideDraft.Id).ToList().IndexOf(id), target);
        };
    }

    private bool _thumbsRunning, _thumbsPending;
    private void QueueThumbnailRefresh()
    {
        if (_closed) return;
        _thumbsPending = true;
        if (!_thumbsRunning) _ = Guard(RefreshThumbnailsAsync);
    }
    private async Task RefreshThumbnailsAsync()
    {
        _thumbsRunning = true;
        try
        {
            do
            {
                _thumbsPending = false;
                var missingImages = false;
                for (int index = 0; !_closed && index < Pages.Count; index++)
                {
                    var page = Pages[index]!.AsObject();
                    var id = LocalSlideDraft.Id(page);
                    if (!_thumbnails.TryGetValue(id, out var item)) continue;
                    var key = page.ToJsonString() + _doc.Deck["theme"] + _doc.Deck["size"]
                        + _doc.Deck["fonts"] + _doc.Deck["assets"]
                        + CommittedPreviewRevision(_doc.Deck, page, null);
                    if (item.Key == key) continue;
                    Bitmap preview;
                    var incomplete = false;
                    try
                    {
                        preview = await RenderSlideAsync(page, 320, false, _life.Token,
                            onMissingImage: () => incomplete = true, useServerThumbnail: true);
                    }
                    catch (Exception ex) when (_bitmap == null)
                    {
                        if (ex is not OperationCanceledException) LogFailure($"thumbnail_render page={index + 1}", ex);
                        // The page itself failed too and the placeholder says why; retrying redraws both.
                        return;
                    }
                    if (_closed || !_thumbnails.TryGetValue(id, out item)) { preview.Dispose(); continue; }
                    var old = item.Bitmap; item.Preview.Source = preview;
                    _thumbnails[id] = (item.Preview, incomplete ? "" : key, preview, item.Row);
                    missingImages |= incomplete;
                    old?.Dispose();
                }
                if (!missingImages && _problem == MissingImageMessage) { _problem = null; ShowState(); }
            } while (_thumbsPending && !_closed);
        }
        finally { _thumbsRunning = false; }
    }

    private static double Num(JsonNode? value, double fallback = 0) => double.TryParse(value?.ToString(),
        System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var number) && double.IsFinite(number) ? number : fallback;
    private static void Restart(DispatcherTimer timer) { timer.Stop(); timer.Start(); }
    private void QueuePaint() { _paintVersion++; Restart(_paint); }

    /// <summary>Runs once the page on screen shows the current deck (or failed to), after that frame is presented.</summary>
    private void WhenPainted(Action action)
    {
        _whenPainted.Add(action);
        if (_paintedVersion == _paintVersion) FlushWhenPainted();
    }

    private void FlushWhenPainted()
    {
        if (_whenPainted.Count == 0) return;
        var actions = _whenPainted.ToArray();
        _whenPainted.Clear();
        // The first callback comes before the frame with the new image is drawn, the second after it.
        RequestAnimationFrame(_ => RequestAnimationFrame(_ => { foreach (var action in actions) action(); }));
    }

    private async Task PaintAsync()
    {
        if (_painting || _closed || !_doc.Loaded) return;
        _painting = true;
        var version = _paintVersion;
        try
        {
            var pageNumber = _index + 1;
            var slide = Page;
            Bitmap bitmap;
            try { bitmap = await RenderSlideAsync(slide, 1600, false, _life.Token); }
            catch (Exception ex) when (_bitmap == null && ex is not OperationCanceledException)
            {
                LogFailure($"page_render page={pageNumber}", ex);
                _paintError = ex.Message;
                UpdateLoading();
                return;
            }
            if (_closed || version != _paintVersion) { bitmap.Dispose(); return; }
            var prior = _bitmap; _bitmap = bitmap; _image.Source = bitmap; prior?.Dispose();
            UpdateLoading();
            if (_drag == null) HideLayer();
            QueueThumbnailRefresh();
        }
        finally
        {
            _painting = false;
            if (version != _paintVersion) { if (!_closed) Restart(_paint); }
            else { _paintedVersion = version; FlushWhenPainted(); }
        }
    }

    /// <param name="deck">Another version's deck, for version history; the working copy by default.</param>
    private async Task<Bitmap> RenderSlideAsync(JsonObject slide, int pixels, bool transparent, CancellationToken ct,
        JsonObject? deck = null, int? revision = null, Action? onMissingImage = null, bool useServerThumbnail = false)
    {
        deck ??= _doc.Deck;
        var slideId = LocalSlideDraft.Id(slide);
        if (useServerThumbnail && CommittedPreviewRevision(deck, slide, revision) is { } previewRevision)
        {
            try
            {
                CheckAccount();
                var key = (previewRevision, slideId);
                if (!_savedPreviews.TryGetValue(key, out var preview))
                {
                    preview = await _service.ReadPreviewAsync(_id, slideId, previewRevision, ct);
                    CheckAccount();
                    if (_savedPreviews.Count < 60) _savedPreviews[key] = preview;
                }
                using var stream = new MemoryStream(preview, writable: false);
                return new Bitmap(stream);
            }
            catch (HttpRequestException ex) when (ex.StatusCode is null or System.Net.HttpStatusCode.TooManyRequests
                || (int)ex.StatusCode >= 500)
            {
                CheckAccount();
                onMissingImage?.Invoke();
            }
        }
        var layout = SlidesCore.Layout(deck);
        var json = slide.ToJsonString();
        var images = await LoadSlideImagesAsync(deck, slide, revision ?? _doc.Revision, ct, onMissingImage);
        var svg = await Task.Run(() => _service.Core.Svg(layout, json), ct);
        return await _renderer.RenderAsync(svg, images, pixels, transparent, ct);
    }

    private async Task<Dictionary<string, (string Path, string Mime)>> LoadSlideImagesAsync(
        JsonObject deck, JsonObject slide, int revision, CancellationToken ct, Action? onMissingImage = null)
    {
        var images = new Dictionary<string, (string, string)>();
        var used = LocalSlideDraft.UsedAssets(slide);
        foreach (var asset in deck["assets"]!.AsArray().OfType<JsonObject>().Where(a => used.Contains(LocalSlideDraft.Id(a))).ToArray())
        {
            var sha = (string)asset["sha256"]!;
            var path = _doc.Draft.AssetPath(sha);
            if (!File.Exists(path))
            {
                if (!_assetLoads.TryGetValue(sha, out var task))
                {
                    CheckAccount(); task = FetchImageAsync(sha, revision); _assetLoads[sha] = task;
                }
                try { await task; }
                catch (HttpRequestException) { onMissingImage?.Invoke(); ShowProblem(MissingImageMessage); }
                finally
                {
                    if (_assetLoads.TryGetValue(sha, out var current) && ReferenceEquals(current, task)) _assetLoads.Remove(sha);
                }
            }
            ct.ThrowIfCancellationRequested();
            images[LocalSlideDraft.Id(asset)] = (path, (string?)asset["mime"] ?? "image/png");
        }
        return images;
    }

    private int? CommittedPreviewRevision(JsonObject deck, JsonObject slide, int? historicalRevision)
    {
        if (!RequiresServerPreview(deck, slide)) return null;
        if (historicalRevision is not null) return historicalRevision;
        var saved = _doc.Draft.Base;
        var page = (saved["slides"] as JsonArray)?.FirstOrDefault(p => LocalSlideDraft.Id(p) == LocalSlideDraft.Id(slide));
        return JsonNode.DeepEquals(page, slide) && JsonNode.DeepEquals(saved["size"], deck["size"])
            && JsonNode.DeepEquals(saved["theme"], deck["theme"]) && JsonNode.DeepEquals(saved["fonts"], deck["fonts"])
            && JsonNode.DeepEquals(saved["assets"], deck["assets"]) ? _doc.Revision : null;
    }

    private static bool RequiresServerPreview(JsonObject deck, JsonObject slide)
    {
        if (deck["fonts"] is JsonArray { Count: > 0 }) return true;
        var assets = LocalSlideDraft.UsedAssets(slide);
        return deck["assets"] is JsonArray entries && entries.OfType<JsonObject>().Any(asset =>
            assets.Contains(LocalSlideDraft.Id(asset)) && (string?)asset["mime"] == "image/svg+xml");
    }

    private async Task FetchImageAsync(string hash, int revision)
    {
        try
        {
            var bytes = await _service.ReadAssetAsync(_id, hash, revision, _life.Token);
            CheckAccount(); _doc.Draft.CacheAsset(hash, bytes);
        }
        catch (HttpRequestException ex)
        {
            DiagnosticLog.WriteFailure("slides", $"image_download presentation={_id} revision={revision}", ex);
            throw;
        }
    }
}
