using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using MolaGPT.Desktop.Services;

namespace MolaGPT.App.Rendering;

public sealed class WorkbenchThumbnail : Image
{
    public static readonly StyledProperty<string?> ImagePathProperty =
        AvaloniaProperty.Register<WorkbenchThumbnail, string?>(nameof(ImagePath));
    public static readonly StyledProperty<PixelSize> ImageSizeProperty =
        AvaloniaProperty.Register<WorkbenchThumbnail, PixelSize>(nameof(ImageSize));
    public static readonly StyledProperty<Func<byte[]>?> FallbackBytesProperty =
        AvaloniaProperty.Register<WorkbenchThumbnail, Func<byte[]>?>(nameof(FallbackBytes));

    private static readonly SemaphoreSlim DecodeGate = new(1, 1);
    private readonly List<Visual> _ancestors = [];
    private Rect _viewport;
    private Window? _window;
    private ScrollLoadDeferral? _scrollDeferral;
    private CancellationTokenSource? _load;
    private Bitmap? _bitmap;
    private int _decodedWidth;

    public string? ImagePath
    {
        get => GetValue(ImagePathProperty);
        set => SetValue(ImagePathProperty, value);
    }

    public PixelSize ImageSize
    {
        get => GetValue(ImageSizeProperty);
        set => SetValue(ImageSizeProperty, value);
    }

    public Func<byte[]>? FallbackBytes
    {
        get => GetValue(FallbackBytesProperty);
        set => SetValue(FallbackBytesProperty, value);
    }

    static WorkbenchThumbnail() => AffectsMeasure<WorkbenchThumbnail>(ImageSizeProperty);

    public WorkbenchThumbnail()
    {
        EffectiveViewportChanged += (_, e) =>
        {
            _viewport = e.EffectiveViewport;
            UpdateLoading();
        };
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _window = TopLevel.GetTopLevel(this) as Window;
        if (_window is not null) _window.ScalingChanged += OnScalingChanged;
        _scrollDeferral = ScrollLoadDeferral.For(this);
        foreach (var ancestor in this.GetVisualAncestors())
        {
            _ancestors.Add(ancestor);
            ancestor.PropertyChanged += OnAncestorChanged;
        }
        UpdateLoading();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        foreach (var ancestor in _ancestors) ancestor.PropertyChanged -= OnAncestorChanged;
        _ancestors.Clear();
        if (_window is not null) _window.ScalingChanged -= OnScalingChanged;
        _window = null;
        _viewport = default;
        ReleaseBitmap();
        _scrollDeferral = null;
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ImagePathProperty || change.Property == FallbackBytesProperty) ReleaseBitmap();
        if (change.Property == ImagePathProperty || change.Property == FallbackBytesProperty || change.Property == BoundsProperty
            || change.Property == ImageSizeProperty || change.Property == IsVisibleProperty) UpdateLoading();
    }

    private void OnAncestorChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty || e.Property == Window.WindowStateProperty) UpdateLoading();
    }

    private void OnScalingChanged(object? sender, EventArgs e) => UpdateLoading();

    protected override Size MeasureOverride(Size availableSize)
    {
        var pixels = ImageSize;
        if (pixels.Width <= 0 || pixels.Height <= 0) return default;
        var width = Math.Min(640, pixels.Width);
        var height = width * (double)pixels.Height / pixels.Width;
        var scale = Math.Min(availableSize.Width / width, availableSize.Height / height);
        if (double.IsPositiveInfinity(scale)) scale = 1;
        if (StretchDirection == Avalonia.Media.StretchDirection.DownOnly) scale = Math.Min(1, scale);
        return new Size(width * scale, height * scale);
    }

    // With no Source, Image normally arranges to a point at the centre.
    // A tall thumbnail must start loading as soon as its edge enters view.
    protected override Size ArrangeOverride(Size finalSize) =>
        Source is null ? finalSize : base.ArrangeOverride(finalSize);

    private void UpdateLoading()
    {
        var visible = _window is { IsVisible: true } window && window.WindowState != WindowState.Minimized
            && IsEffectivelyVisible && _viewport.Width > 0 && _viewport.Height > 0
            && new Rect(Bounds.Size).Intersects(_viewport.Inflate(160));
        if (!visible)
        {
            ReleaseBitmap();
            return;
        }
        if (_load is not null || (string.IsNullOrEmpty(ImagePath) && FallbackBytes is null)) return;

        // Grow in steps when the window moves to a higher DPI or a wider
        // layout. Keep the existing bitmap on screen until its replacement is ready.
        var width = Math.Min(640, (int)Math.Ceiling(Bounds.Width * _window!.RenderScaling / 128) * 128);
        width = Math.Min(width, ImageSize.Width);
        if (width <= _decodedWidth) return;
        _scrollDeferral ??= ScrollLoadDeferral.For(this);
        if (_scrollDeferral?.Defer(this, UpdateLoading) != true)
            _ = LoadAsync(ImagePath, FallbackBytes, width);
    }

    private async Task LoadAsync(string? path, Func<byte[]>? fallback, int decodeWidth)
    {
        var load = new CancellationTokenSource();
        _load = load;
        Bitmap? bitmap = null;
        try
        {
            await DecodeGate.WaitAsync(load.Token);
            try
            {
                bitmap = await Task.Run(async () =>
                {
                    var bytes = path is null ? fallback!() : await ImageSourceLoader.ReadFileAsync(path, load.Token);
                    load.Token.ThrowIfCancellationRequested();
                    return ImageSourceLoader.Decode(bytes, decodeWidth);
                }, load.Token);
            }
            finally { DecodeGate.Release(); }

            if (load.IsCancellationRequested || bitmap is null) return;
            var previous = _bitmap;
            _decodedWidth = decodeWidth;
            _bitmap = bitmap;
            Source = bitmap;
            bitmap = null;
            previous?.Dispose();
            _load = null;
            UpdateLoading();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            DiagnosticLog.WriteFailure("images", "load thumbnail", ex);
        }
        finally
        {
            bitmap?.Dispose();
            if (ReferenceEquals(_load, load)) _load = null;
            load.Dispose();
        }
    }

    private void ReleaseBitmap()
    {
        _scrollDeferral?.Cancel(this);
        _load?.Cancel();
        _load = null;
        _decodedWidth = 0;
        Source = null;
        _bitmap?.Dispose();
        _bitmap = null;
    }
}
