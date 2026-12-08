using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using MolaGPT.Desktop.Services;

namespace MolaGPT.App.Views;

public partial class SlidesLibraryWindow : MolaContentWindow
{
    private readonly SlidesEditorService _slides;
    private readonly string? _account;
    private readonly List<SlidesLibraryItem> _decks = [];
    private readonly Action<string, string?, bool> _notify;
    private readonly Action<string, string>? _onStyleRenamed;
    private readonly Action<string>? _onStyleDeleted;
    private readonly Action? _onStylesMutated;
    private readonly CancellationTokenSource _cts = new();
    private readonly CancellationToken _lifetimeToken;
    private readonly List<Bitmap> _styleBitmaps = [];

    private SlidesAccess? _access;
    private List<SlidesStyle> _personalStyles = [];
    private bool _stylesLoaded;
    private bool _showingStyles;
    private bool _busy;
    private string? _renamingStyleId;

    public SlidesLibraryWindow() : this(null!, null, (_, _, _) => { })
    {
    }

    internal SlidesLibraryWindow(
        SlidesEditorService slides,
        string? account,
        Action<string, string?, bool> notify,
        Action<string, string>? onStyleRenamed = null,
        Action<string>? onStyleDeleted = null,
        Action? onStylesMutated = null)
    {
        InitializeComponent();
        _lifetimeToken = _cts.Token;
        _slides = slides;
        _account = account;
        _notify = notify;
        _onStyleRenamed = onStyleRenamed;
        _onStyleDeleted = onStyleDeleted;
        _onStylesMutated = onStylesMutated;

        PART_TabDecks.Click += (_, _) => ShowTab(styles: false);
        PART_TabStyles.Click += (_, _) => ShowTab(styles: true);

        PART_MenuImportDeck.Click += async (_, _) =>
        {
            PART_ImportMenuBtn.Flyout?.Hide();
            await ImportAsync(asStyle: false);
        };
        PART_MenuImportStyle.Click += async (_, _) =>
        {
            PART_ImportMenuBtn.Flyout?.Hide();
            await ImportAsync(asStyle: true);
        };
        PART_ImportDeckDirect.Click += async (_, _) => await ImportAsync(asStyle: false);
        PART_ImportStyleDirect.Click += async (_, _) => await ImportAsync(asStyle: true);
        PART_StylesEmptyImport.Click += async (_, _) => await ImportAsync(asStyle: true);

        PART_Search.TextChanged += (_, _) => RenderDecks();
        PART_ClearSearch.Click += (_, _) =>
        {
            PART_Search.Clear();
            PART_Search.Focus();
        };

        KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            if (_renamingStyleId is not null)
            {
                _renamingStyleId = null;
                RenderStyles();
                e.Handled = true;
                return;
            }
            Close(null);
            e.Handled = true;
        };

        Closed += (_, _) =>
        {
            _cts.Cancel();
            _cts.Dispose();
            DisposeStyleBitmaps();
        };
    }

    internal CancellationToken LifetimeToken => _lifetimeToken;

    internal void SetContents(SlidesAccess access, IReadOnlyList<SlidesLibraryItem> items)
    {
        _access = access;
        _decks.AddRange(items);
        PART_TabBar.IsVisible = access.CanUseStyles;
        PART_SingleTitle.IsVisible = !access.CanUseStyles;
        PART_StylesEmptyImport.IsVisible = access.CanImport && access.CanUseStyles;
        PART_Search.IsEnabled = true;
        PART_Loading.IsVisible = false;
        SyncChrome();
        RenderDecks();
    }

    private void ShowTab(bool styles)
    {
        if (_access?.CanUseStyles != true) styles = false;
        _showingStyles = styles;
        _renamingStyleId = null;
        PART_DecksPane.IsVisible = !styles;
        PART_StylesPane.IsVisible = styles;
        SyncChrome();
        if (styles && !_stylesLoaded)
            _ = LoadPersonalStylesAsync();
    }

    private void SyncChrome()
    {
        if (_access is not { } access) return;
        PART_TabDecksText.Text = _decks.Count > 0 ? $"演示文稿 · {_decks.Count}" : "演示文稿";
        PART_TabStylesText.Text = _stylesLoaded && _personalStyles.Count > 0
            ? $"设计风格 · {_personalStyles.Count}"
            : "设计风格";
        PART_TabDecks.Classes.Set("active", !_showingStyles);
        PART_TabStyles.Classes.Set("active", _showingStyles);

        PART_ImportMenuBtn.IsVisible = !_showingStyles && access.CanImport && access.CanUseStyles;
        PART_ImportDeckDirect.IsVisible = !_showingStyles && access.CanImport && !access.CanUseStyles;
        PART_ImportStyleDirect.IsVisible = _showingStyles && access.CanImport && access.CanUseStyles;

        var label = _busy ? "正在导入…" : "导入";
        PART_ImportMenuLabel.Text = label;
        PART_ImportDeckDirectLabel.Text = _busy ? "正在导入…" : "导入 PPTX";
        PART_ImportStyleDirectLabel.Text = _busy ? "正在导入…" : "导入设计风格";
        PART_ImportMenuBtn.IsEnabled = !_busy;
        PART_ImportDeckDirect.IsEnabled = !_busy;
        PART_ImportStyleDirect.IsEnabled = !_busy;
        PART_StylesEmptyImport.IsEnabled = !_busy;
    }

    private void RenderDecks()
    {
        if (_access is not { } access) return;
        var query = PART_Search.Text?.Trim() ?? "";
        PART_ClearSearch.IsVisible = query.Length > 0;
        var filtered = query.Length == 0
            ? _decks
            : _decks.Where(item => item.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToList();

        PART_FilterSummary.Text = query.Length == 0
            ? (_decks.Count > 0 ? $"共 {_decks.Count} 份" : "")
            : $"找到 {filtered.Count} 份";
        PART_FilterSummary.IsVisible = !string.IsNullOrEmpty(PART_FilterSummary.Text);

        PART_DeckRows.Children.Clear();
        if (filtered.Count == 0)
        {
            PART_DeckScroll.IsVisible = false;
            PART_DecksEmpty.IsVisible = true;
            PART_DecksEmptyTitle.Text = _decks.Count == 0 ? "还没有演示文稿" : "没有匹配的演示文稿";
            PART_DecksEmptyHint.Text = _decks.Count == 0
                ? (access.CanImport ? "在对话的更多工具中开始制作 PPT，或点击右上角导入 PPTX" : "在对话的更多工具中选择「制作 PPT」即可生成演示文稿")
                : "换个关键词试试";
            return;
        }

        PART_DeckScroll.IsVisible = true;
        PART_DecksEmpty.IsVisible = false;

        for (var i = 0; i < filtered.Count; i++)
        {
            var item = filtered[i];
            var icon = new Border
            {
                Classes = { "libraryicon" },
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Classes = { "icon", "libraryglyph" },
                    Text = "\uE786",
                    FontSize = 15,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };

            var title = new TextBlock
            {
                Text = item.Title,
                FontSize = 14,
                FontWeight = FontWeight.SemiBold,
                TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var meta = new TextBlock
            {
                Classes = { "muted" },
                Text = SlidesUiHelpers.BuildDeckMeta(item.SlideCount, item.UpdatedAt),
                FontSize = 12,
                TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var textColumn = new StackPanel
            {
                Margin = new Thickness(12, 0, 12, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Spacing = 2,
                Children = { title, meta }
            };

            var chevron = new TextBlock
            {
                Classes = { "icon", "librarychevron" },
                Text = "\uE76C",
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center
            };

            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
            grid.Children.Add(icon);
            Grid.SetColumn(textColumn, 1);
            grid.Children.Add(textColumn);
            Grid.SetColumn(chevron, 2);
            grid.Children.Add(chevron);

            var row = new Button
            {
                Classes = { "libraryrow" },
                Content = grid
            };
            ToolTip.SetTip(row, item.Title);
            row.Click += (_, _) =>
            {
                if (_account == _slides.Account) Close(item);
            };
            PART_DeckRows.Children.Add(row);
            if (i < filtered.Count - 1)
                PART_DeckRows.Children.Add(new Border { Classes = { "rowdivider" } });
        }
    }

    private async Task LoadPersonalStylesAsync()
    {
        if (_account != _slides.Account) return;
        PART_StylesLoading.IsVisible = true;
        PART_StylesEmpty.IsVisible = false;
        PART_StyleScroll.IsVisible = false;
        try
        {
            var all = await _slides.GetStylesAsync(_lifetimeToken);
            if (_account != _slides.Account || _lifetimeToken.IsCancellationRequested) return;
            _personalStyles = all.Where(s => !s.Builtin).ToList();
            _stylesLoaded = true;
            SyncChrome();
            RenderStyles();
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or InvalidOperationException)
        {
            if (!_lifetimeToken.IsCancellationRequested)
                _notify("无法加载设计风格", ex.Message, true);
        }
        finally
        {
            PART_StylesLoading.IsVisible = false;
        }
    }

    private void RenderStyles()
    {
        DisposeStyleBitmaps();
        PART_StyleRows.Children.Clear();

        if (_personalStyles.Count == 0)
        {
            PART_StyleScroll.IsVisible = false;
            PART_StylesEmpty.IsVisible = true;
            return;
        }

        PART_StyleScroll.IsVisible = true;
        PART_StylesEmpty.IsVisible = false;

        foreach (var style in _personalStyles)
        {
            PART_StyleRows.Children.Add(BuildStyleRow(style));
        }
    }

    private Border BuildStyleRow(SlidesStyle style)
    {
        var thumbHost = new Panel();
        thumbHost.Children.Add(SlidesUiHelpers.BuildPalettePlaceholder(style.Colors, compact: true));
        var image = new Image { Stretch = Stretch.UniformToFill, IsVisible = false };
        RenderOptions.SetBitmapInterpolationMode(image, BitmapInterpolationMode.HighQuality);
        thumbHost.Children.Add(image);
        _ = LoadStyleThumbAsync(style, image, _lifetimeToken);

        var thumbFrame = new Border
        {
            Classes = { "stylemini" },
            VerticalAlignment = VerticalAlignment.Center,
            Child = thumbHost
        };

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        grid.Children.Add(thumbFrame);

        var canRename = string.Equals(style.Status, "ready", StringComparison.Ordinal);
        var isEditing = canRename && string.Equals(_renamingStyleId, style.Id, StringComparison.Ordinal);
        if (isEditing)
        {
            var editor = new TextBox
            {
                Classes = { "field" },
                Text = style.Name,
                PlaceholderText = "风格名称",
                VerticalAlignment = VerticalAlignment.Center
            };
            var saveBtn = new Button { Classes = { "pillprimary" }, Content = "保存", Padding = new Thickness(14, 5), MinHeight = 30 };
            var cancelBtn = new Button { Classes = { "outline" }, Content = "取消", Padding = new Thickness(12, 5), MinHeight = 30 };

            async Task CommitRenameAsync()
            {
                var nextName = editor.Text?.Trim();
                if (string.IsNullOrEmpty(nextName) || nextName == style.Name)
                {
                    _renamingStyleId = null;
                    RenderStyles();
                    return;
                }
                editor.IsEnabled = saveBtn.IsEnabled = cancelBtn.IsEnabled = false;
                await RenameStyleAsync(style, nextName);
            }

            saveBtn.Click += async (_, _) => await CommitRenameAsync();
            cancelBtn.Click += (_, _) =>
            {
                _renamingStyleId = null;
                RenderStyles();
            };
            editor.KeyDown += async (_, e) =>
            {
                if (e.Key == Key.Enter)
                {
                    e.Handled = true;
                    await CommitRenameAsync();
                }
                else if (e.Key == Key.Escape)
                {
                    e.Handled = true;
                    _renamingStyleId = null;
                    RenderStyles();
                }
            };

            var editRow = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
                ColumnSpacing = 8,
                Margin = new Thickness(14, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            editRow.Children.Add(editor);
            Grid.SetColumn(saveBtn, 1);
            editRow.Children.Add(saveBtn);
            Grid.SetColumn(cancelBtn, 2);
            editRow.Children.Add(cancelBtn);

            Grid.SetColumn(editRow, 1);
            Grid.SetColumnSpan(editRow, 2);
            grid.Children.Add(editRow);

            Dispatcher.UIThread.Post(() =>
            {
                editor.Focus();
                editor.SelectAll();
            });
        }
        else
        {
            var nameRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children =
                {
                    new TextBlock
                    {
                        Text = style.Name,
                        FontSize = 14,
                        FontWeight = FontWeight.SemiBold,
                        TextWrapping = TextWrapping.NoWrap,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                }
            };
            if (string.Equals(style.Status, "draft", StringComparison.OrdinalIgnoreCase))
            {
                var badgeText = new TextBlock { Text = "待确认", FontSize = 11 };
                badgeText.Bind(TextBlock.ForegroundProperty, badgeText.GetResourceObservable("Brush.Warning.Foreground"));
                var badge = new Border
                {
                    Padding = new Thickness(6, 1),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = badgeText
                };
                badge.Bind(Border.BackgroundProperty, badge.GetResourceObservable("Brush.Warning.Surface"));
                badge.Bind(Border.CornerRadiusProperty, badge.GetResourceObservable("Radius.Xs"));
                nameRow.Children.Add(badge);
            }

            var metaParts = new List<string>();
            if (!string.IsNullOrWhiteSpace(style.SourceName)) metaParts.Add(style.SourceName!);
            if (style.SourcePages is > 0) metaParts.Add($"{style.SourcePages} 页");
            if (SlidesUiHelpers.FormatUpdatedAt(style.UpdatedAt) is { } updated) metaParts.Add(updated);
            var subtitle = metaParts.Count > 0 ? string.Join(" · ", metaParts) : "个人设计风格";

            var info = new StackPanel
            {
                Margin = new Thickness(14, 0, 12, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Spacing = 3,
                Children =
                {
                    nameRow,
                    new TextBlock
                    {
                        Classes = { "muted" },
                        Text = subtitle,
                        FontSize = 12,
                        TextWrapping = TextWrapping.NoWrap,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    }
                }
            };

            var renameBtn = new Button
            {
                Classes = { "inlineaction" },
                Content = new TextBlock { Classes = { "icon" }, Text = "\uE70F", FontSize = 13 }
            };
            ToolTip.SetTip(renameBtn, "重命名");
            Avalonia.Automation.AutomationProperties.SetName(renameBtn, $"重命名 {style.Name}");
            renameBtn.Click += (_, _) =>
            {
                _renamingStyleId = style.Id;
                RenderStyles();
            };

            var deleteBtn = new Button
            {
                Classes = { "inlineaction", "danger" },
                Content = new TextBlock { Classes = { "icon" }, Text = "\uE74D", FontSize = 13 }
            };
            ToolTip.SetTip(deleteBtn, "删除风格");
            Avalonia.Automation.AutomationProperties.SetName(deleteBtn, $"删除 {style.Name}");
            deleteBtn.Click += async (_, _) => await ConfirmDeleteStyleAsync(style);

            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 2,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { deleteBtn }
            };
            if (canRename) actions.Children.Insert(0, renameBtn);

            Grid.SetColumn(info, 1);
            grid.Children.Add(info);
            Grid.SetColumn(actions, 2);
            grid.Children.Add(actions);
        }

        return new Border
        {
            Classes = { "stylerow" },
            Child = grid
        };
    }

    private async Task LoadStyleThumbAsync(SlidesStyle style, Image target, CancellationToken ct)
    {
        if (_slides is null) return;
        try
        {
            var bytes = await _slides.ReadStyleThumbnailAsync(style, ct);
            if (ct.IsCancellationRequested || bytes is not { Length: > 0 }) return;
            var bitmap = SlidesUiHelpers.TryDecodeBitmap(bytes);
            if (bitmap is null) return;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (ct.IsCancellationRequested)
                {
                    bitmap.Dispose();
                    return;
                }
                _styleBitmaps.Add(bitmap);
                target.Source = bitmap;
                target.IsVisible = true;
            });
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private async Task RenameStyleAsync(SlidesStyle style, string nextName)
    {
        if (_account != _slides.Account) return;
        try
        {
            await _slides.RenameStyleAsync(style.Id, nextName, _lifetimeToken);
            if (_lifetimeToken.IsCancellationRequested || _account != _slides.Account) { Close(null); return; }
            _renamingStyleId = null;
            _onStyleRenamed?.Invoke(style.Id, nextName);
            _notify("已保存设计风格名称", null, false);
            await LoadPersonalStylesAsync();
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or InvalidOperationException)
        {
            if (!_lifetimeToken.IsCancellationRequested)
            {
                _notify("无法更新设计风格", ex.Message, true);
                RenderStyles();
            }
        }
    }

    private async Task ConfirmDeleteStyleAsync(SlidesStyle style)
    {
        if (_account != _slides.Account) return;
        if (!await Confirm.AskAsync(this, $"删除「{style.Name}」？", "已生成的演示文稿会保留。", "删除")
            || _lifetimeToken.IsCancellationRequested || _account != _slides.Account) return;

        try
        {
            await _slides.DeleteStyleAsync(style.Id, _lifetimeToken);
            if (_lifetimeToken.IsCancellationRequested || _account != _slides.Account) { Close(null); return; }
            _onStyleDeleted?.Invoke(style.Id);
            _notify("已删除设计风格", null, false);
            await LoadPersonalStylesAsync();
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or InvalidOperationException)
        {
            if (!_lifetimeToken.IsCancellationRequested)
                _notify("无法删除设计风格", ex.Message, true);
        }
    }

    private async Task ImportAsync(bool asStyle)
    {
        if (_busy || _access is not { CanImport: true } access || (asStyle && !access.CanUseStyles)
            || _account != _slides.Account) return;
        _busy = true;
        SyncChrome();
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = asStyle ? "导入 PPTX 为设计风格" : "导入 PPTX 文稿",
                FileTypeFilter = [new FilePickerFileType("PowerPoint 演示文稿") { Patterns = ["*.pptx"] }]
            });
            if (files.FirstOrDefault() is not { } file || _lifetimeToken.IsCancellationRequested || _account != _slides.Account) return;
            await using var stream = await file.OpenReadAsync();
            if (stream.CanSeek && access.MaxImportBytes > 0 && stream.Length > access.MaxImportBytes)
                throw new IOException($"PPTX 不能超过 {access.MaxImportBytes / 1024 / 1024} MB");
            var result = await _slides.ImportAsync(stream, file.Name, asStyle, _lifetimeToken);
            if (_lifetimeToken.IsCancellationRequested || _account != _slides.Account) return;

            var notes = result["notes"]?.AsArray().Select(note => (string?)note).Where(s => !string.IsNullOrWhiteSpace(s)) ?? [];
            _notify(asStyle ? "已导入设计风格" : "已导入演示文稿", string.Join("\n", notes), false);

            if (!asStyle && (string?)result["id"] is { } id && SlidesEditorService.IsPresentationId(id))
            {
                Close(new SlidesLibraryItem(
                    id,
                    Path.GetFileNameWithoutExtension(file.Name),
                    (int)result["revision"]!,
                    null,
                    null,
                    false,
                    DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
                return;
            }

            if (asStyle)
            {
                _onStylesMutated?.Invoke();
                _stylesLoaded = false;
                ShowTab(styles: true);
            }
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or InvalidOperationException)
        {
            if (!_lifetimeToken.IsCancellationRequested)
                _notify("导入 PPTX 失败", ex.Message, true);
        }
        finally
        {
            _busy = false;
            SyncChrome();
        }
    }

    private void DisposeStyleBitmaps()
    {
        foreach (var bmp in _styleBitmaps) bmp.Dispose();
        _styleBitmaps.Clear();
    }
}
