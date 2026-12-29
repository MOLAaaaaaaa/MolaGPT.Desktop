using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using MolaGPT.Desktop.Services;

namespace MolaGPT.App.Views;

internal sealed partial class SlidesEditorWindow
{
    /// <summary>What the model is doing in the reply that edits this presentation, parsed by the web editor's run log parser.</summary>
    private sealed class ActivityState
    {
        public DateTimeOffset Started { get; } = DateTimeOffset.Now;
        public JsonObject? Log;
        public bool Finished;
        public string? Error;
    }

    private ActivityState? _activity;
    private CancellationTokenSource? _aiTracking;
    private readonly DispatcherTimer _elapsed = new() { Interval = TimeSpan.FromSeconds(1) };

    /// <summary>The web editor's「让 MolaGPT 修改」dialog: scope, request, and the same message to the conversation.</summary>
    private async Task OpenAiDialogAsync()
    {
        if (!Editable || _busy) return;
        await CommitTextEditAsync();
        var selected = SelectedElements.Select(LocalSlideDraft.Id).ToList();
        var pageId = LocalSlideDraft.Id(Page);
        var pageNumber = _index + 1;
        var scopes = new List<(string Key, string Label)>();
        if (selected.Count > 0) scopes.Add(("elements", $"选中的 {selected.Count} 个元素"));
        scopes.Add(("slide", $"第 {pageNumber} 页"));
        scopes.Add(("deck", "整份演示文稿"));
        var scope = scopes[0].Key;
        var choices = new List<ToggleButton>();
        foreach (var (key, label) in scopes)
        {
            var choice = new ToggleButton { Classes = { "se-choice" }, Content = label, IsChecked = key == scope };
            choice.Click += (_, _) => { scope = key; foreach (var c in choices) c.IsChecked = c == choice; };
            choices.Add(choice);
        }
        var request = new TextBox { Classes = { "se-input" }, AcceptsReturn = true, MinHeight = 104, MaxLength = 2000 };
        var status = new TextBlock { Classes = { "se-status" } };
        var cancel = new Button { Classes = { "se-btn" }, Content = "取消" };
        var send = new Button { Classes = { "se-btn", "primary" }, Content = "发送" };
        var dialog = Dialog("让 MolaGPT 修改", 560, "修改要求将发送到原对话内让 MolaGPT 修改，可在此页面实时预览修改进度。",
            [Field("修改范围", Tools(choices.ToArray())), Field("修改要求", request)], status, cancel, send);
        cancel.Click += (_, _) => dialog.Close();
        send.Click += async (_, _) =>
        {
            var text = request.Text?.Trim();
            if (string.IsNullOrEmpty(text)) { request.Focus(); return; }
            send.IsEnabled = false;
            status.Text = "";
            try
            {
                if (_doc.ConversationDeleted || string.IsNullOrWhiteSpace(_doc.Conversation)) throw new InvalidOperationException("原对话已删除");
                await EnsureSynced();
                var page = Pages.Select(LocalSlideDraft.Id).ToList().IndexOf(pageId);
                if (scope != "deck" && page < 0) throw new InvalidOperationException("该页面已删除，请重新选择修改范围");
                var title = (string?)_doc.Deck["title"] is { Length: > 0 } t ? t : "未命名演示文稿";
                var where = scope == "deck" ? "" : $"第 {page + 1} 页（页面 ID {pageId}）";
                var elements = scope == "elements" ? $"的选中元素（元素 ID {string.Join("、", selected)}）" : "";
                var (run, failure) = await _startAiEdit(_doc.Conversation!, $"修改演示文稿「{title}」（文稿 ID {_id}）{where}{elements}：{text}");
                dialog.Close();
                await TrackAiAsync(run, failure);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogFailure("ai_edit_start", ex);
                status.Text = ex.Message;
                send.IsEnabled = true;
            }
        };
        dialog.Opened += (_, _) => request.Focus();
        await dialog.ShowDialog(this);
    }

    private async Task TrackAiAsync(string run, Task<string?> failure)
    {
        _busy = true;
        try
        {
            _aiRun = run;
            DiagnosticLog.Write("slides", $"ai_edit_started presentation={_id} revision={_doc.Revision} run={run}");
            _aiTracking = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
            _doc.Locked = true;
            _activity = new ActivityState();
            _selection.Clear();
            _working.IsVisible = true;
            _elapsed.Tick -= OnElapsed; _elapsed.Tick += OnElapsed; _elapsed.Start();
            OnElapsed(null, EventArgs.Empty);
            RefreshAll();
            try { await TrackRunAsync(run, failure, _aiTracking.Token); _activity.Finished = true; }
            catch (OperationCanceledException) when (_aiTracking.IsCancellationRequested && !_life.IsCancellationRequested) { _activity.Finished = true; }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogFailure($"ai_edit_track run={run}", ex);
                _activity.Error = ex.Message;
            }
        }
        finally
        {
            _busy = false;
            if (_aiRun != null)
            {
                _service.Core.RunLogDrop(_aiRun);
                _aiRun = null;
                _aiTracking?.Dispose(); _aiTracking = null;
                _doc.Locked = false;
                _elapsed.Stop();
                _working.IsVisible = false;
                if (!_closed) { RefreshAll(); await _doc.PullAsync(); }
            }
        }
    }

    /// <summary>"恢复编辑": stop waiting for the reply; its later versions still arrive through the chat.</summary>
    private void StopAiTracking() => _aiTracking?.Cancel();

    private void OnElapsed(object? sender, EventArgs e)
    {
        if (_activity == null) return;
        var seconds = (int)(DateTimeOffset.Now - _activity.Started).TotalSeconds;
        var current = (string?)_activity.Log?["current"];
        _workingText.Text = $"MolaGPT 正在修改 · {seconds / 60}:{seconds % 60:00}" + (string.IsNullOrEmpty(current) ? "" : "　" + current);
    }

    private async Task TrackRunAsync(string run, Task<string?> failure, CancellationToken ct)
    {
        var start = DateTimeOffset.UtcNow; long cursor = 0; var seen = false;
        while (true)
        {
            CheckAccount();
            var result = await _service.QueryStreamRunsAsync(new JsonObject { ["action"] = "log", ["run_id"] = run, ["from"] = cursor }, ct);
            var status = (int?)result["status"]; var body = result["body"] as JsonObject;
            if (status == 404 && !seen && DateTimeOffset.UtcNow - start < TimeSpan.FromMinutes(1))
            {
                if (failure.IsCompleted && await failure is { } message) throw new InvalidOperationException(message);
            }
            else if (status == 404 && seen) return; // The log of a private-mode reply is deleted when it ends.
            else if (status != 200 || body == null)
            {
                DiagnosticLog.Write("slides", $"ai_edit_log_response presentation={_id} run={run} http={status} valid_json={body is not null}");
                throw new InvalidOperationException((string?)result["message"] ?? "无法读取修改过程，请在原对话查看");
            }
            else
            {
                seen = true;
                var runStatus = (string?)body["status"];
                if (runStatus == "completed" && (string?)body["end_reason"] == "ok" && _doc.Conversation is { } conversation)
                    _observeCompletedRun(conversation, run);
                cursor = (long?)body["cursor"] ?? cursor;
                if ((string?)body["data"] is { Length: > 0 } data && _activity != null)
                {
                    _activity.Log = _service.Core.RunLogFeed(run, data);
                    if (_activity.Log["revisions"]?[_id] is { } revision && (int)revision > _doc.Revision) await _doc.PullAsync((int)revision);
                    OnElapsed(null, EventArgs.Empty);
                    BuildProperties();
                }
                if (runStatus is "error" or "lost" or "stopped")
                {
                    DiagnosticLog.Write("slides", $"ai_edit_run_end presentation={_id} run={run} status={runStatus}");
                    throw new InvalidOperationException((failure.IsCompleted ? await failure : null) ?? "修改未完成，请在原对话查看");
                }
                if (runStatus != "streaming") return;
            }
            var delay = Task.Delay(1500, ct);
            if (!seen && !failure.IsCompleted) await Task.WhenAny(delay, failure).WaitAsync(ct);
            else await delay;
        }
    }

    private void BuildActivity()
    {
        var activity = _activity!;
        var title = activity.Error != null ? "修改未完成" : activity.Finished ? "修改已完成" : "MolaGPT 正在修改";
        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 14, 0, 4) };
        head.Children.Add(new TextBlock { Text = title, Classes = { "se-sectitle" }, VerticalAlignment = VerticalAlignment.Center });
        if (_aiRun == null)
        {
            var close = new Button { Classes = { "se-icon" }, Content = "", Width = 26, Height = 26, FontSize = 11 };
            ToolTip.SetTip(close, "关闭");
            close.Click += (_, _) => { _activity = null; BuildProperties(); };
            Grid.SetColumn(close, 1); head.Children.Add(close);
        }
        _panel.Children.Add(head);
        if (activity.Error != null) _panel.Children.Add(new TextBlock { Text = activity.Error, Classes = { "se-stepnote" } });
        var entries = activity.Log?["entries"]?.AsArray().OfType<JsonObject>().ToList() ?? [];
        var list = new StackPanel { Spacing = 12, Margin = new Thickness(0, 6, 0, 0) };
        foreach (var entry in entries)
        {
            if ((string?)entry["kind"] == "text")
            {
                if ((string?)entry["text"] is { Length: > 0 } text) list.Children.Add(new TextBlock { Text = text.Trim(), Classes = { "se-step" } });
                continue;
            }
            var phase = (string?)entry["phase"];
            var (glyph, brush) = phase switch
            {
                "completed" => ("", this.FindResource(ActualThemeVariant, "Brush.Success") as IBrush),
                "error" or "cancelled" => ("", this.FindResource(ActualThemeVariant, "Brush.Danger.Foreground") as IBrush),
                _ => ("", this.FindResource(ActualThemeVariant, "Brush.Primary.Text") as IBrush ?? Brand),
            };
            var detail = new StackPanel { Spacing = 2, Children = { new TextBlock { Text = (string?)entry["label"] ?? "", Classes = { "se-step" } } } };
            var note = (string?)entry["error"] is { Length: > 0 } error ? error : (string?)entry["meta"];
            if (!string.IsNullOrEmpty(note)) detail.Children.Add(new TextBlock { Text = note, Classes = { "se-stepnote" } });
            if (entry["images"]?.AsArray().Count is > 0 and var images) detail.Children.Add(new TextBlock { Text = $"{images} 张图片", Classes = { "se-stepnote" } });
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("20,*") };
            row.Children.Add(new TextBlock { Text = glyph, Classes = { "se-glyph" }, Foreground = brush, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) });
            Grid.SetColumn(detail, 1); row.Children.Add(detail);
            list.Children.Add(row);
        }
        if (_aiRun != null && (string?)activity.Log?["live"] is { Length: > 0 } live)
            list.Children.Add(new TextBlock { Text = live + "…", Classes = { "se-stepnote" } });
        if (list.Children.Count == 0 && _aiRun != null)
            list.Children.Add(new TextBlock { Text = "等待对话开始回复", Classes = { "se-stepnote" } });
        _panel.Children.Add(list);
    }

    // ------------------------------------------------------------------ versions, download, slideshow

    /// <summary>A dialog laid out like the web editor's: description, fields, then status and buttons at the bottom.</summary>
    private MolaDialogWindow Dialog(string title, double width, string description, Control[] fields, TextBlock status, params Button[] buttons)
    {
        var dialog = new MolaDialogWindow(title) { Width = width, MaxWidth = width, MinWidth = width };
        dialog.Styles.Add(EditorStyles());
        status.IsVisible = false;
        status.PropertyChanged += (_, e) => { if (e.Property == TextBlock.TextProperty) status.IsVisible = !string.IsNullOrEmpty(status.Text); };
        var body = new StackPanel { Spacing = 20, Margin = new Thickness(24, 16, 24, 0) };
        body.Children.Add(new TextBlock { Text = description, Classes = { "se-dialogtext" } });
        body.Children.AddRange(fields);
        var foot = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, HorizontalAlignment = HorizontalAlignment.Right };
        foot.Children.AddRange(buttons);
        dialog.SetBody(new StackPanel
        {
            Children = { body, new StackPanel { Spacing = 10, Margin = new Thickness(24, 18, 24, 22), Children = { status, foot } } },
        });
        return dialog;
    }

    private static Control Field(string title, Control content) =>
        new StackPanel { Spacing = 10, Children = { new TextBlock { Text = title, Classes = { "se-fieldtitle" } }, content } };

    private static readonly Dictionary<string, string> Sources = new()
    {
        ["model"] = "MolaGPT 生成", ["editor"] = "手动编辑", ["restore"] = "恢复版本", ["import"] = "导入",
    };

    /// <summary>The web editor's version history: versions on the left, the chosen version's pages on the right.</summary>
    private async Task HistoryAsync()
    {
        if (!_doc.Loaded) return;
        await CommitTextEditAsync();
        if (Editable) await EnsureSynced();
        CheckAccount();
        var list = new StackPanel { Spacing = 2 };
        var preview = new WrapPanel { ItemSpacing = 10, LineSpacing = 10 };
        var previewText = new TextBlock { Text = "正在加载…", Classes = { "se-note" }, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 40) };
        var previewHost = new Panel { Children = { new ScrollViewer { Content = preview }, previewText } };
        var status = new TextBlock { Classes = { "se-status" } };
        var download = new Button { Classes = { "se-btn" }, Content = "下载此版本", IsEnabled = false };
        var restore = new Button { Classes = { "se-btn", "primary" }, Content = "恢复此版本", IsEnabled = false, IsVisible = Editable };
        var columns = new Grid { ColumnDefinitions = new ColumnDefinitions("200,*"), ColumnSpacing = 16, Height = 440 };
        columns.Children.Add(new ScrollViewer { Content = list });
        var previewBox = new Border { Classes = { "se-previewbox" }, Child = previewHost };
        Grid.SetColumn(previewBox, 1); columns.Children.Add(previewBox);
        var dialog = Dialog("版本记录", 980, "可将演示文稿恢复为任一历史版本，或单独下载。", [columns], status, download, restore);
        dialog.SizeToContent = SizeToContent.Height;
        var bitmaps = new List<Bitmap>();
        dialog.Closed += (_, _) => { foreach (var b in bitmaps) b.Dispose(); };
        var current = 0;
        var ticket = 0;
        async Task Select(int revision, Button item)
        {
            current = revision;
            var mine = ++ticket;
            foreach (var other in list.Children.OfType<Button>()) other.Classes.Set("selected", other == item);
            preview.Children.Clear(); previewText.Text = "正在加载…"; previewText.IsVisible = true;
            download.IsEnabled = restore.IsEnabled = false;
            status.Text = "";
            try
            {
                var version = await _service.GetAsync(_id, _life.Token, revision);
                if (mine != ticket) return;
                var deck = version["deck"]!.AsObject();
                var width = 180.0; var height = width * Num(deck["size"]?["height"], 540) / Num(deck["size"]?["width"], 960);
                foreach (var slide in deck["slides"]!.AsArray().OfType<JsonObject>())
                {
                    var image = new Image { Stretch = Stretch.Uniform };
                    preview.Children.Add(new Border { Classes = { "se-historythumb" }, Width = width, Height = height, Child = image });
                    var bitmap = await RenderSlideAsync(slide, 400, false, _life.Token, deck, revision, useServerThumbnail: true);
                    if (mine != ticket || !dialog.IsVisible) { bitmap.Dispose(); return; }
                    bitmaps.Add(bitmap); image.Source = bitmap;
                    previewText.IsVisible = false;
                }
                previewText.IsVisible = preview.Children.Count == 0;
                previewText.Text = "该版本没有页面";
                download.IsEnabled = true;
                restore.IsEnabled = revision != _doc.Revision;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogFailure($"version_preview selected_revision={revision}", ex);
                if (mine == ticket) previewText.Text = ex.Message;
            }
        }
        download.Click += async (_, _) =>
        {
            download.IsEnabled = false;
            try { await DownloadAsync(current); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogFailure($"export selected_revision={current}", ex);
                status.Text = ex.Message;
            }
            download.IsEnabled = true;
        };
        restore.Click += async (_, _) =>
        {
            restore.IsEnabled = false;
            try
            {
                await EnsureSynced();
                await _service.RestoreAsync(_id, current, _life.Token);
                await _doc.PullAsync();
                dialog.Close();
                _notifications.Success("已恢复所选版本");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogFailure($"version_restore selected_revision={current}", ex);
                status.Text = ex.Message;
                restore.IsEnabled = true;
            }
        };
        dialog.Opened += async (_, _) =>
        {
            try
            {
                var items = (await _service.GetVersionsAsync(_id, _life.Token)).OfType<JsonObject>().ToArray();
                foreach (var v in items)
                {
                    var revision = (int)v["revision"]!;
                    var source = (string?)v["source"] ?? "";
                    var item = new Button
                    {
                        Classes = { "se-historyitem" },
                        Content = new StackPanel
                        {
                            Spacing = 1,
                            Children =
                            {
                                new TextBlock { Text = DateTimeOffset.FromUnixTimeSeconds((long)v["created_at"]!).LocalDateTime.ToString("M月d日 HH:mm"), FontSize = 13, FontWeight = FontWeight.Medium },
                                new TextBlock { Text = Sources.GetValueOrDefault(source, source) + (revision == _doc.Revision ? " · 当前版本" : ""), Classes = { "se-note" } },
                            },
                        },
                    };
                    item.Click += (_, _) => _ = Select(revision, item);
                    list.Children.Add(item);
                }
                if (list.Children.FirstOrDefault() is Button first) await Select((int)items[0]["revision"]!, first);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogFailure("version_list", ex);
                previewText.Text = ex.Message;
            }
        };
        await dialog.ShowDialog(this);
    }

    private async Task ExportAsync()
    {
        _downloadButton.IsEnabled = false;
        _downloadButton.Content = "正在准备…";
        try
        {
            await EnsureSynced();
            await DownloadAsync(_doc.Revision, _downloadButton);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogFailure("export", ex);
            if (!_closed) ShowProblem(ex.Message);
        }
        finally
        {
            _downloadButton.Content = DownloadLabel;
            _downloadButton.IsEnabled = true;
        }
    }

    private async Task DownloadAsync(int revision, Button? progressButton = null)
    {
        CheckAccount();
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "保存演示文稿",
            SuggestedFileName = SlidesEditorService.SanitizeFileName((string?)_doc.Deck["title"]) + ".pptx",
            DefaultExtension = "pptx",
            FileTypeChoices = [new FilePickerFileType("PowerPoint 演示文稿") { Patterns = ["*.pptx"] }]
        });
        if (file == null) return;
        // Download fully before replacing a file the user may already have.
        var temp = Path.GetTempFileName();
        var receiving = true;
        try
        {
            IProgress<double?>? progress = null;
            if (progressButton != null)
            {
                progressButton.Content = "正在下载…";
                progress = new Progress<double?>(fraction =>
                {
                    if (receiving && fraction is >= 0 and < 1)
                        progressButton.Content = $"下载中 {(int)(fraction.Value * 100)}%";
                });
            }
            await using (var output = File.Create(temp)) await _service.DownloadToStreamAsync(_id, revision, output, progress, _life.Token);
            receiving = false;
            if (progressButton != null) progressButton.Content = "正在保存…";
            CheckAccount();
            await using var input = File.OpenRead(temp);
            await using (var output = await file.OpenWriteAsync()) { if (output.CanSeek) output.SetLength(0); await input.CopyToAsync(output, _life.Token); }
            var path = file.TryGetLocalPath();
            _notifications.Notify(new AppNotification
            {
                Key = "slides-download-" + _id,
                Kind = NotifyKind.Success,
                Title = "已保存演示文稿",
                Body = file.Name,
                ActionText = CanOpenSavedPresentation(path) ? "打开 PPTX" : null,
                Action = CanOpenSavedPresentation(path) ? () => OpenSavedPresentation(path!, _notifications) : null
            });
        }
        finally
        {
            receiving = false;
            File.Delete(temp);
        }
    }

    private bool _presenting;

    private async Task ShowAsync()
    {
        if (!_doc.Loaded || _presenting) return;
        _presenting = true;
        try { await PresentAsync(); }
        finally { _presenting = false; }
    }

    private async Task PresentAsync()
    {
        await CommitTextEditAsync();
        int page = _index; int sequence = 0; bool finished = false, drawing = false;
        var aspect = _paper.Width / _paper.Height;
        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        var pixels = screen is null ? 1920 : PresentationPixelWidth(screen.Bounds.Width, screen.Bounds.Height, aspect);
        // The first page is drawn before the window appears, so it never opens on a black screen.
        Bitmap? current = await RenderSlideAsync(Pages[page]!.AsObject(), pixels, false, _life.Token);
        var image = new Image { Stretch = Stretch.Uniform, Source = current };
        RenderOptions.SetBitmapInterpolationMode(image, BitmapInterpolationMode.HighQuality);
        var window = new Window
        {
            Title = "放映", Position = screen?.Bounds.Position ?? Position,
            WindowState = WindowState.FullScreen, Background = Brushes.Black, Content = image,
        };
        window.Styles.Add(EditorStyles());
        using var presentationLife = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
        async Task Display()
        {
            sequence++;
            if (drawing) return;
            drawing = true;
            try
            {
                while (!finished)
                {
                    var ticket = sequence;
                    var bitmap = await RenderSlideAsync(Pages[page]!.AsObject(), pixels, false, presentationLife.Token);
                    if (!finished && ticket == sequence)
                    {
                        var old = current; current = bitmap; image.Source = bitmap; old?.Dispose();
                        return;
                    }
                    bitmap.Dispose();
                }
            }
            catch (OperationCanceledException) when (presentationLife.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (!finished)
                {
                    LogFailure("slideshow_render", ex);
                    window.Close();
                    ShowProblem(ex.Message);
                }
            }
            finally { drawing = false; }
        }
        void UpdateResolution()
        {
            var client = window.ClientSize;
            if (!window.IsVisible || client.Width <= 0 || client.Height <= 0) return;
            var width = PresentationPixelWidth(client.Width * window.RenderScaling, client.Height * window.RenderScaling, aspect);
            if (width == pixels) return;
            pixels = width;
            _ = Display();
        }
        window.Opened += (_, _) => UpdateResolution();
        window.SizeChanged += (_, _) => UpdateResolution();
        window.ScalingChanged += (_, _) => UpdateResolution();
        void Navigate(int delta)
        {
            if (page + delta >= Pages.Count) { window.Close(); return; }
            page = Math.Max(0, page + delta); _ = Display();
        }
        window.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) window.Close();
            if (e.Key is Key.Right or Key.Down or Key.PageDown or Key.Space or Key.Enter) Navigate(1);
            if (e.Key is Key.Left or Key.Up or Key.PageUp or Key.Back) Navigate(-1);
        };
        image.PointerPressed += (_, e) => { if (e.GetCurrentPoint(image).Properties.IsLeftButtonPressed) Navigate(1); };
        var wheel = new WheelPaging();
        window.PointerWheelChanged += (_, e) =>
        {
            if (wheel.Turn(e) is { } direction && page + direction >= 0 && page + direction < Pages.Count) Navigate(direction);
        };
        window.ContextRequested += (_, e) =>
        {
            e.Handled = true;
            ShowMenu(image,
            [
                [new("上一页", () => Navigate(-1), page > 0), new("下一页", () => Navigate(1), page < Pages.Count - 1)],
                [new("结束放映", window.Close)],
            ], e.TryGetPosition(image, out Point _));
        };
        window.Closed += (_, _) => { finished = true; presentationLife.Cancel(); image.Source = null; current?.Dispose(); };
        await window.ShowDialog(this);
    }

    private static int PresentationPixelWidth(double width, double height, double aspect) =>
        Math.Max(1, (int)Math.Round(Math.Min(width, height * aspect)));
}
