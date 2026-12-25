using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;

namespace MolaGPT.App.Rendering;

/// <summary>
/// A 32×32 preview of an attachment that only exists as bytes in memory.
///
/// The WPF build did this with a BytesToImageConverter. A converter is the wrong
/// shape here: the decoded <see cref="Bitmap"/> is disposable, and a converter
/// has no point at which it can let one go, so every re-render of the chip strip
/// leaks another decode. Owning the bitmap in the control means it is released
/// when the bytes change or the chip is removed.
/// </summary>
public sealed class AttachmentThumbnail : Image
{
    public static readonly StyledProperty<byte[]?> BytesProperty =
        AvaloniaProperty.Register<AttachmentThumbnail, byte[]?>(nameof(Bytes));
    public static readonly StyledProperty<bool> IsImageProperty =
        AvaloniaProperty.Register<AttachmentThumbnail, bool>(nameof(IsImage));

    public byte[]? Bytes
    {
        get => GetValue(BytesProperty);
        set => SetValue(BytesProperty, value);
    }

    public bool IsImage
    {
        get => GetValue(IsImageProperty);
        set => SetValue(IsImageProperty, value);
    }

    private Bitmap? _owned;
    private int _version;

    static AttachmentThumbnail()
    {
        BytesProperty.Changed.AddClassHandler<AttachmentThumbnail>((x, _) => x.Refresh());
        IsImageProperty.Changed.AddClassHandler<AttachmentThumbnail>((x, _) => x.Refresh());
    }

    public AttachmentThumbnail()
    {
        Stretch = Stretch.UniformToFill;
        RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.HighQuality);
    }

    private async void Refresh()
    {
        var version = ++_version;
        Source = null;
        _owned?.Dispose();
        _owned = null;

        if (!this.IsAttachedToVisualTree() || !IsImage || Bytes is not { Length: > 0 } bytes) return;

        Bitmap? thumbnail;
        try
        {
            // Decoded to the chip size, not the source size: a 12MP photo behind
            // a 32px square is 48MB of surface for 1024 visible pixels.
            thumbnail = await Task.Run(() => ImageSourceLoader.Decode(bytes, 96));
        }
        catch
        {
            // A queued file that is not decodable as an image just shows the
            // generic glyph beneath this control.
            return;
        }
        if (version != _version)
        {
            thumbnail?.Dispose();
            return;
        }
        Source = _owned = thumbnail;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Refresh();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _version++;
        base.OnDetachedFromVisualTree(e);
        Source = null;
        _owned?.Dispose();
        _owned = null;
    }
}
