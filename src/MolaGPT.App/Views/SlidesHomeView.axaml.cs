using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using MolaGPT.Desktop.Services;

namespace MolaGPT.App.Views;

/// <summary>
/// Empty-conversation MolaGPT Slides creation stage inspired by the Web experience:
/// displays brand header, builtin/personal style gallery with live toggle selection,
/// contextual style import, and a direct link to the presentations library.
/// </summary>
public partial class SlidesHomeView : UserControl
{
    private readonly List<SlidesStyle> _styles = [];
    private readonly List<Bitmap> _bitmaps = [];

    private SlidesEditorService? _slides;
    private SlidesAccess? _access;
    private string? _loadedAccount;
    private string? _selectedStyleId;
    private bool _brand = true;
    private bool _showingPersonal;
    private bool _stylesLoaded;
    private bool _loading;
    private bool _importing;
    private bool _suppressBrandEvent;
    private CancellationTokenSource? _loadCts;
    private CancellationToken _loadToken;

    public event EventHandler<(string? StyleId, string? StyleName, bool Brand)>? StyleSelectionChanged;
    public event EventHandler? LibraryRequested;
    public event EventHandler<(string Title, string? Detail, bool IsError)>? NotificationRequested;

    public SlidesHomeView()
    {
        InitializeComponent();

        PART_TabBuiltin.Click += (_, _) => SetTab(personal: false);
        PART_TabPersonal.Click += (_, _) => SetTab(personal: true);
        PART_ClearStyle.Click += (_, _) => PickStyle(null);
        PART_OpenLibrary.Click += (_, _) => LibraryRequested?.Invoke(this, EventArgs.Empty);
        PART_DisabledLibrary.Click += (_, _) => LibraryRequested?.Invoke(this, EventArgs.Empty);
        PART_Retry.Click += (_, _) => _ = LoadStylesAsync(force: true);
        PART_ImportStyle.Click += async (_, _) => await ImportStyleAsync();
        PART_EmptyImportStyle.Click += async (_, _) => await ImportStyleAsync();
        PART_Brand.IsCheckedChanged += (_, _) =>
        {
            if (_suppressBrandEvent) return;
            _brand = PART_Brand.IsChecked == true;
            var chosen = SelectedStyle();
            if (chosen is { Builtin: false })
                StyleSelectionChanged?.Invoke(this, (chosen.Id, chosen.Name, _brand));
        };
        PART_Content.SizeChanged += (_, _) => UpdateGridColumns();

        DetachedFromVisualTree += (_, _) => CancelPendingWork();
    }

    public void SetBottomReserve(double reserve)
    {
        PART_Scroll.Margin = new Thickness(0, 0, 0, Math.Max(0, reserve));
    }

    internal void Activate(
        SlidesEditorService slides,
        SlidesAccess? access,
        string? currentStyleId,
        bool currentBrand)
    {
        _slides = slides;
        if (access is not null) _access = access;
        _selectedStyleId = currentStyleId;
        _brand = currentBrand;

        var account = slides.Account;
        if (!string.Equals(_loadedAccount, account, StringComparison.Ordinal))
        {
            _loadedAccount = account;
            _styles.Clear();
            _stylesLoaded = false;
            _showingPersonal = false;
            if (access is null) _access = null;
        }

        if (_access is { CanUseStyles: false })
        {
            PART_GallerySection.IsVisible = false;
            PART_StylesDisabled.IsVisible = true;
            return;
        }

        PART_StylesDisabled.IsVisible = false;
        PART_GallerySection.IsVisible = true;

        if (_stylesLoaded)
        {
            if (PART_StyleGrid.Children.Count == 0 || _loadCts is null)
            {
                ResetLoadToken();
                RenderGrid();
            }
            SyncSelection(currentStyleId, currentBrand);
            return;
        }

        _ = LoadStylesAsync(force: false);
    }

    internal void Deactivate()
    {
        CancelPendingWork();
        PART_StyleGrid.Children.Clear();
    }

    internal void MarkStylesDirty()
    {
        _stylesLoaded = false;
        if (IsVisible && _slides is not null && _access is not { CanUseStyles: false })
            _ = LoadStylesAsync(force: true);
    }

    internal void SyncSelection(string? styleId, bool brand)
    {
        _selectedStyleId = styleId is not null && _styles.Any(s => s.Id == styleId) ? styleId : null;
        _brand = brand;
        var chosen = SelectedStyle();
        if (chosen is not null && chosen.Builtin == _showingPersonal)
        {
            _showingPersonal = !chosen.Builtin;
            RenderGrid();
            return;
        }
        UpdateSelectionState();
    }

    private SlidesStyle? SelectedStyle() =>
        _selectedStyleId is { Length: > 0 } id ? _styles.FirstOrDefault(s => s.Id == id) : null;

    private async Task LoadStylesAsync(bool force)
    {
        if (_slides is null) return;
        if (_loading && !force) return;

        ResetLoadToken();
        var ct = _loadToken;
        var account = _slides.Account;
        _loading = true;
        PART_Error.IsVisible = false;
        PART_PersonalEmpty.IsVisible = false;
        PART_StyleGrid.IsVisible = false;
        PART_Loading.IsVisible = true;
        SyncTabs();

        try
        {
            var access = _access ?? await _slides.GetAccessAsync(ct);
            if (ct.IsCancellationRequested || account != _slides.Account) return;
            _access = access;

            if (!access.CanUseStyles)
            {
                PART_GallerySection.IsVisible = false;
                PART_StylesDisabled.IsVisible = true;
                return;
            }

            var loaded = await _slides.GetStylesAsync(ct);
            if (ct.IsCancellationRequested || account != _slides.Account) return;

            _styles.Clear();
            _styles.AddRange(loaded);
            _stylesLoaded = true;
            if (_selectedStyleId is not null && _styles.All(s => s.Id != _selectedStyleId))
                _selectedStyleId = null;
            if (SelectedStyle() is { Builtin: false })
                _showingPersonal = true;

            RenderGrid();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or InvalidOperationException)
        {
            if (ct.IsCancellationRequested) return;
            PART_ErrorText.Text = string.IsNullOrWhiteSpace(ex.Message) ? "设计暂时无法加载" : ex.Message;
            PART_Error.IsVisible = true;
        }
        finally
        {
            if (!ct.IsCancellationRequested)
            {
                _loading = false;
                PART_Loading.IsVisible = false;
            }
        }
    }

    private void SetTab(bool personal)
    {
        if (_showingPersonal == personal) return;
        _showingPersonal = personal;
        RenderGrid();
    }

    private void SyncTabs()
    {
        var builtinCount = _styles.Count(s => s.Builtin);
        var personalCount = _styles.Count(s => !s.Builtin);
        PART_TabBuiltinText.Text = builtinCount > 0 ? $"内置设计 · {builtinCount}" : "内置设计";
        PART_TabPersonalText.Text = personalCount > 0 ? $"我的设计 · {personalCount}" : "我的设计";
        PART_TabBuiltin.Classes.Set("active", !_showingPersonal);
        PART_TabPersonal.Classes.Set("active", _showingPersonal);

        var canImportStyle = _access is { CanImport: true, CanUseStyles: true };
        PART_TabPersonal.IsVisible = personalCount > 0 || canImportStyle;
        PART_ImportStyle.IsVisible = _showingPersonal && canImportStyle;
        PART_EmptyImportStyle.IsVisible = canImportStyle;
    }

    private void RenderGrid()
    {
        SyncTabs();
        DisposeBitmaps();
        PART_StyleGrid.Children.Clear();
        PART_Error.IsVisible = false;

        var visibleStyles = _styles.Where(s => s.Builtin != _showingPersonal).ToArray();
        if (_showingPersonal && visibleStyles.Length == 0)
        {
            PART_StyleGrid.IsVisible = false;
            PART_PersonalEmpty.IsVisible = true;
            UpdateSelectionState();
            return;
        }

        PART_PersonalEmpty.IsVisible = false;
        PART_StyleGrid.IsVisible = true;

        var ct = _loadToken;
        foreach (var style in visibleStyles)
        {
            var currentStyle = style;
            var card = SlidesUiHelpers.BuildStyleCard(
                currentStyle,
                isSelected: string.Equals(_selectedStyleId, currentStyle.Id, StringComparison.Ordinal),
                onClick: () => PickStyle(string.Equals(_selectedStyleId, currentStyle.Id, StringComparison.Ordinal) ? null : currentStyle),
                out var image);
            PART_StyleGrid.Children.Add(card);
            _ = LoadStyleThumbnailAsync(currentStyle, image, ct);
        }

        UpdateGridColumns();
        UpdateSelectionState();
    }

    private void PickStyle(SlidesStyle? style)
    {
        _selectedStyleId = style?.Id;
        if (style is not null) _brand = true;
        UpdateSelectionState();
        StyleSelectionChanged?.Invoke(this, (style?.Id, style?.Name, style?.Builtin == true || _brand));
    }

    private void UpdateSelectionState()
    {
        var activeKey = _selectedStyleId ?? "";
        foreach (var child in PART_StyleGrid.Children.OfType<Button>())
            child.Classes.Set("selected", string.Equals(child.Tag as string ?? "", activeKey, StringComparison.Ordinal));

        var chosen = SelectedStyle();
        PART_SelectionBar.IsVisible = chosen is not null;
        if (chosen is not null)
            PART_SelectionHint.Text = $"已选：{chosen.Name}";

        var showBrand = chosen is { Builtin: false };
        PART_BrandRow.IsVisible = showBrand;
        if (showBrand)
        {
            _suppressBrandEvent = true;
            PART_Brand.IsChecked = _brand;
            _suppressBrandEvent = false;
        }
    }

    private void UpdateGridColumns()
    {
        var width = PART_Content.Bounds.Width;
        if (width <= 0) return;
        PART_StyleGrid.Columns = width < 580 ? 2 : 3;
    }

    private async Task LoadStyleThumbnailAsync(SlidesStyle style, Image target, CancellationToken ct)
    {
        if (_slides is null || ct.IsCancellationRequested) return;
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
                _bitmaps.Add(bitmap);
                target.Source = bitmap;
                target.IsVisible = true;
            });
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private async Task ImportStyleAsync()
    {
        if (_importing || _slides is null || _access is not { CanImport: true, CanUseStyles: true } access) return;
        var account = _slides.Account;
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null) return;

        var ct = _loadToken;
        _importing = true;
        PART_ImportStyle.IsEnabled = PART_EmptyImportStyle.IsEnabled = false;
        try
        {
            var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "导入 PPTX 为设计风格",
                FileTypeFilter = [new FilePickerFileType("PowerPoint 演示文稿") { Patterns = ["*.pptx"] }]
            });
            if (files.FirstOrDefault() is not { } file || ct.IsCancellationRequested || account != _slides.Account) return;
            await using var stream = await file.OpenReadAsync();
            if (stream.CanSeek && access.MaxImportBytes > 0 && stream.Length > access.MaxImportBytes)
                throw new IOException($"PPTX 不能超过 {access.MaxImportBytes / 1024 / 1024} MB");

            var result = await _slides.ImportAsync(stream, file.Name, asStyle: true, ct);
            if (ct.IsCancellationRequested || account != _slides.Account) return;

            var notes = result["notes"]?.AsArray().Select(n => (string?)n).Where(s => !string.IsNullOrWhiteSpace(s)) ?? [];
            NotificationRequested?.Invoke(this, ("已导入设计风格", string.Join("\n", notes), false));

            var fresh = await _slides.GetStylesAsync(ct);
            if (ct.IsCancellationRequested || account != _slides.Account) return;
            _styles.Clear();
            _styles.AddRange(fresh);
            _stylesLoaded = true;

            var importedId = (string?)result["style_id"];
            var imported = !string.IsNullOrWhiteSpace(importedId)
                ? _styles.FirstOrDefault(s => s.Id == importedId)
                : null;
            _showingPersonal = true;
            RenderGrid();
            if (imported is not null) PickStyle(imported);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or HttpRequestException or InvalidOperationException)
        {
            if (!ct.IsCancellationRequested)
                NotificationRequested?.Invoke(this, ("导入设计风格失败", ex.Message, true));
        }
        finally
        {
            _importing = false;
            PART_ImportStyle.IsEnabled = PART_EmptyImportStyle.IsEnabled = true;
        }
    }

    private void ResetLoadToken()
    {
        var prev = _loadCts;
        _loadCts = new CancellationTokenSource();
        _loadToken = _loadCts.Token;
        if (prev is not null)
        {
            prev.Cancel();
            prev.Dispose();
        }
    }

    private void CancelPendingWork()
    {
        _loading = false;
        var prev = _loadCts;
        _loadCts = null;
        if (prev is not null)
        {
            prev.Cancel();
            prev.Dispose();
        }
        DisposeBitmaps();
    }

    private void DisposeBitmaps()
    {
        foreach (var bmp in _bitmaps) bmp.Dispose();
        _bitmaps.Clear();
    }
}
