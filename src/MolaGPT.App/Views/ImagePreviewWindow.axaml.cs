using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;      // ClipboardExtensions.SetBitmapAsync
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;          // FindAncestorOfType
using MolaGPT.App.Rendering;

namespace MolaGPT.App.Views;

/// <summary>
/// Full-size image preview. Click anywhere, or press Esc/Enter/Space, to close;
/// the floating toolbar copies or saves.
///
/// Replaces three near-identical throwaway <c>new Window { Content = new Image }</c>
/// blocks (markdown image, composer attachment chip, image workbench result),
/// each of which came up with the host OS title bar and no way to get the
/// picture back out again.
/// </summary>
public partial class ImagePreviewWindow : MolaWindow
{
    private Bitmap? _bitmap;
    private byte[]? _bytes;
    private string? _caption;
    private bool _ownsBitmap;

    public ImagePreviewWindow()
    {
        InitializeComponent();

        PART_Copy.Click += async (_, _) => await CopyAsync();
        PART_Save.Click += async (_, _) => await SaveAsync();
        PART_Close.Click += (_, _) => Close();

        // Press, not release: a release-based close fires when a drag that
        // started on the toolbar happens to end over the image.
        AddHandler(PointerPressedEvent, OnPointerPressed, handledEventsToo: false);
        KeyDown += OnKeyDown;
        Closed += (_, _) =>
        {
            PART_Image.Source = null;
            if (_ownsBitmap) _bitmap?.Dispose();
            _bitmap = null;
            _bytes = null;
        };
    }

    /// <summary>Shows encoded image bytes — an attachment, or a tool result.</summary>
    public static async Task ShowAsync(Window? owner, byte[]? bytes, string? caption, Bitmap? fallback = null)
    {
        if (owner is null) return;

        Bitmap? bitmap = null;
        try
        {
            if (bytes is { Length: > 0 })
                bitmap = await Task.Run(() => ImageSourceLoader.Decode(bytes, 0));
        }
        catch
        {
            // A damaged original can still have a usable transcript thumbnail.
        }

        if (bitmap is not null) await ShowCoreAsync(owner, bitmap, bytes, caption, ownsBitmap: true);
        else if (fallback is not null) await ShowCoreAsync(owner, fallback, null, caption, ownsBitmap: false);
    }

    /// <summary>
    /// Shows an image named by URL. Goes through <see cref="ImageSourceLoader"/>
    /// so the same http / file:// / bare-Windows-path / data: handling the
    /// transcript already does applies here too.
    /// </summary>
    public static async Task ShowAsync(
        Window? owner, string? url, string? caption, Bitmap? fallback = null, IReadOnlyList<string>? projectFolders = null)
    {
        if (owner is null || string.IsNullOrWhiteSpace(url)) return;

        url = url.Trim().Trim('"', '\'');
        if (!ImageSourceLoader.IsRemote(url) && !url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            // Read the scoped file once for both display and save. The preview
            // owns this full-resolution bitmap and releases it on close.
            var bytes = await Task.Run(() => ImageSourceLoader.TryResolveLocalPath(url, out var path, projectFolders)
                ? TryReadAllBytesAsync(path)
                : Task.FromResult<byte[]?>(null));
            await ShowAsync(owner, bytes, caption, fallback);
            return;
        }

        var bitmap = await ImageSourceLoader.LoadAsync(url, decodeWidth: 0);
        await ShowAsync(owner, bitmap ?? fallback, caption);
    }

    /// <summary>
    /// Shows a bitmap the caller already holds. The caller keeps ownership —
    /// workbench results stay in their list after the preview closes.
    /// </summary>
    public static Task ShowAsync(Window? owner, Bitmap? bitmap, string? caption, byte[]? bytes = null)
    {
        if (owner is null || bitmap is null) return Task.CompletedTask;
        return ShowCoreAsync(owner, bitmap, bytes, caption, ownsBitmap: false);
    }

    private static Task ShowCoreAsync(
        Window owner, Bitmap bitmap, byte[]? bytes, string? caption, bool ownsBitmap)
    {
        if (!owner.IsVisible || owner.WindowState == WindowState.Minimized)
        {
            if (ownsBitmap) bitmap.Dispose();
            return Task.CompletedTask;
        }
        var window = new ImagePreviewWindow
        {
            _bitmap = bitmap,
            _bytes = bytes,
            _caption = caption,
            _ownsBitmap = ownsBitmap
        };

        window.PART_Image.Source = bitmap;
        window.PART_Caption.Text = caption ?? string.Empty;
        window.PART_CaptionHost.IsVisible = !string.IsNullOrWhiteSpace(caption);
        window.Title = string.IsNullOrWhiteSpace(caption) ? "图片预览" : caption;
        window.SizeToImage(owner, bitmap);

        // Modal: the preview is a detour, and leaving one open behind the main
        // window is how you end up with a stack of them.
        return window.ShowDialog(owner);
    }

    /// <summary>
    /// Fits the frame to the picture instead of using one fixed size, then keeps
    /// it inside the screen the owner is on. A fixed frame either crops large
    /// images or strands small ones in the middle of empty space.
    /// </summary>
    private void SizeToImage(Window owner, Bitmap bitmap)
    {
        // Toolbar, caption and the surface's own padding all sit outside the
        // picture, so the frame has to be larger than the pixels it shows.
        const double chromeWidth = 14 * 2;
        const double chromeHeight = 14 * 2 + 34;

        var scaling = owner.RenderScaling <= 0 ? 1.0 : owner.RenderScaling;
        var maxWidth = 1280.0;
        var maxHeight = 860.0;

        if (owner.Screens.ScreenFromWindow(owner) is { } screen)
        {
            var area = screen.WorkingArea;
            maxWidth = Math.Min(maxWidth, area.Width / scaling - 80);
            maxHeight = Math.Min(maxHeight, area.Height / scaling - 80);
        }

        var natural = bitmap.Size;
        Width = Math.Clamp(natural.Width + chromeWidth, 420, Math.Max(420, maxWidth));
        Height = Math.Clamp(natural.Height + chromeHeight, 320, Math.Max(320, maxHeight));
    }

    private static async Task<byte[]?> TryReadAllBytesAsync(string path)
    {
        try { return await ImageSourceLoader.ReadFileAsync(path); }
        catch { return null; }
    }

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is Visual notificationSource
            && notificationSource.FindAncestorOfType<NotificationHost>(includeSelf: true) is not null) return;
        // Anything with its own meaning — the buttons — keeps its click.
        if (e.Source is Control source
            && source.FindAncestorOfType<Button>(includeSelf: true) is not null)
        {
            return;
        }

        Close();
        e.Handled = true;
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Source is Visual source
            && source.FindAncestorOfType<NotificationHost>(includeSelf: true) is not null) return;
        if (e.Key is not (Key.Escape or Key.Enter or Key.Space)) return;
        Close();
        e.Handled = true;
    }

    private async Task CopyAsync()
    {
        if (_bitmap is null || Clipboard is null) return;

        try
        {
            await Clipboard.SetBitmapAsync(_bitmap);
            FlashCopied();
        }
        catch
        {
            // The clipboard is shared state and another process can hold it.
        }
    }

    /// <summary>
    /// Confirms the copy on the button that was clicked. A transient label is
    /// enough here — a toast would outlive the window it belongs to.
    /// </summary>
    private void FlashCopied()
    {
        PART_Copy.Content = "已复制";
        DispatcherTimer.RunOnce(
            () => PART_Copy.Content = "复制",
            TimeSpan.FromMilliseconds(1100));
    }

    private async Task SaveAsync()
    {
        if (StorageProvider is not { } storage) return;

        var suggested = BuildSuggestedFileName();
        var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "保存图片",
            SuggestedFileName = suggested,
            DefaultExtension = Path.GetExtension(suggested).TrimStart('.'),
            FileTypeChoices =
            [
                new FilePickerFileType("PNG 图片") { Patterns = ["*.png"] },
                new FilePickerFileType("JPEG 图片") { Patterns = ["*.jpg", "*.jpeg"] },
                FilePickerFileTypes.All
            ]
        });
        if (file is null) return;

        var wantsJpeg = (file.Name.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
                         || file.Name.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase));

        try
        {
            await using var stream = await file.OpenWriteAsync();

            // Straight through when the bytes we hold are already the format the
            // filename promises: decoding and re-encoding a JPEG to write the
            // same picture back out only loses quality.
            if (_bytes is { Length: > 0 } bytes && wantsJpeg == IsJpeg(bytes))
            {
                await stream.WriteAsync(bytes);
                return;
            }

            _bitmap?.Save(stream, wantsJpeg
                ? new JpegBitmapEncoderOptions { Quality = 95 }
                : PngBitmapEncoderOptions.Default);
        }
        catch
        {
            // Read-only target, vanished drive. Nothing was written, and the
            // picker already told the user where they aimed.
        }
    }

    private static bool IsJpeg(byte[] bytes) =>
        bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF;

    private string BuildSuggestedFileName()
    {
        if (string.IsNullOrWhiteSpace(_caption)) return "image.png";

        var name = Path.GetFileName(_caption.Trim());
        return !string.IsNullOrWhiteSpace(name)
               && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
               && Path.HasExtension(name)
            ? name
            : "image.png";
    }
}
