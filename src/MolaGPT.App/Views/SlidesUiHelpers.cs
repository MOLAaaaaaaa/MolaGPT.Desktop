using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using MolaGPT.Desktop.Services;

namespace MolaGPT.App.Views;

/// <summary>Maintains a fixed width:height ratio (16:9 for slide thumbnails) during measure and arrange.</summary>
public sealed class AspectRatioBox : Decorator
{
    public static readonly StyledProperty<double> RatioProperty =
        AvaloniaProperty.Register<AspectRatioBox, double>(nameof(Ratio), 16d / 9d);

    public double Ratio
    {
        get => GetValue(RatioProperty);
        set => SetValue(RatioProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var ratio = Ratio > 0.01 ? Ratio : 16d / 9d;
        double width;
        double height;

        if (!double.IsInfinity(availableSize.Width))
        {
            width = availableSize.Width;
            height = width / ratio;
            if (!double.IsInfinity(availableSize.Height) && height > availableSize.Height)
            {
                height = availableSize.Height;
                width = height * ratio;
            }
        }
        else if (!double.IsInfinity(availableSize.Height))
        {
            height = availableSize.Height;
            width = height * ratio;
        }
        else
        {
            width = 160;
            height = width / ratio;
        }

        var target = new Size(Math.Max(0, Math.Floor(width)), Math.Max(0, Math.Floor(height)));
        Child?.Measure(target);
        return target;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Child?.Arrange(new Rect(finalSize));
        return finalSize;
    }
}

internal static class SlidesUiHelpers
{
    public static Bitmap? TryDecodeBitmap(byte[]? bytes)
    {
        if (bytes is not { Length: > 0 }) return null;
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            return new Bitmap(stream);
        }
        catch
        {
            return null;
        }
    }

    public static string? FormatUpdatedAt(long? unixSeconds)
    {
        if (unixSeconds is not > 0) return null;
        var local = DateTimeOffset.FromUnixTimeSeconds(unixSeconds.Value).ToLocalTime();
        var now = DateTimeOffset.Now;
        var delta = now - local;
        if (delta.TotalMinutes >= -5 && delta.TotalMinutes < 1) return "刚刚";
        if (local.Date == now.Date) return $"今天 {local:HH:mm}";
        if (local.Date == now.Date.AddDays(-1)) return $"昨天 {local:HH:mm}";
        if (local.Year == now.Year) return $"{local.Month}月{local.Day}日";
        return $"{local.Year}/{local.Month}/{local.Day}";
    }

    public static string BuildDeckMeta(int? slideCount, long? updatedAt)
    {
        var updated = FormatUpdatedAt(updatedAt);
        return (slideCount, updated) switch
        {
            ( > 0, { Length: > 0 }) => $"{slideCount} 页 · {updated}",
            ( > 0, _) => $"{slideCount} 页",
            (_, { Length: > 0 }) => updated,
            _ => "演示文稿"
        };
    }

    /// <summary>
    /// Lightweight slide-proportioned preview shown while a style's PNG thumbnail loads
    /// (or as fallback if preview fetching fails). Uses the style's own palette when available.
    /// </summary>
    public static Control BuildPalettePlaceholder(IReadOnlyList<string>? hexColors, bool compact = false)
    {
        var parsed = (hexColors ?? [])
            .Select(TryParseColor)
            .OfType<Color>()
            .ToArray();

        if (parsed.Length == 0)
        {
            var fallback = new Border();
            fallback.Bind(Border.BackgroundProperty, fallback.GetResourceObservable("Brush.Bg.Tertiary"));
            var icon = new TextBlock
            {
                Classes = { "icon" },
                Text = "\uE786",
                FontSize = compact ? 16 : 22,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Opacity = 0.45
            };
            fallback.Child = icon;
            return fallback;
        }

        var bg = parsed[0];
        var fg = parsed.Length > 1 ? parsed[1] : (IsLight(bg) ? Color.Parse("#1F2429") : Color.Parse("#F2F4F7"));
        var accent = parsed.Length > 2 ? parsed[2] : fg;
        var soft = parsed.Length > 3 ? parsed[3] : Color.FromArgb(44, fg.R, fg.G, fg.B);

        var pad = compact ? new Thickness(8, 7) : new Thickness(14, 12);
        var titleH = compact ? 5d : 8d;
        var bodyH = compact ? 3d : 4d;
        var accentH = compact ? 3d : 4d;

        var layout = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*"),
            Margin = pad
        };

        var accentBar = new Border
        {
            Width = compact ? 22 : 34,
            Height = accentH,
            HorizontalAlignment = HorizontalAlignment.Left,
            CornerRadius = new CornerRadius(2),
            Background = new SolidColorBrush(accent),
            Margin = new Thickness(0, 0, 0, compact ? 5 : 8)
        };
        Grid.SetRow(accentBar, 0);
        layout.Children.Add(accentBar);

        var titleBar = new Border
        {
            Height = titleH,
            Width = compact ? 52 : 96,
            HorizontalAlignment = HorizontalAlignment.Left,
            CornerRadius = new CornerRadius(2),
            Background = new SolidColorBrush(Color.FromArgb(205, fg.R, fg.G, fg.B)),
            Margin = new Thickness(0, 0, 0, compact ? 4 : 6)
        };
        Grid.SetRow(titleBar, 1);
        layout.Children.Add(titleBar);

        var bodyBar = new Border
        {
            Height = bodyH,
            Width = compact ? 38 : 74,
            HorizontalAlignment = HorizontalAlignment.Left,
            CornerRadius = new CornerRadius(2),
            Background = new SolidColorBrush(Color.FromArgb(110, fg.R, fg.G, fg.B))
        };
        Grid.SetRow(bodyBar, 2);
        layout.Children.Add(bodyBar);

        var cardStub = new Border
        {
            Height = compact ? 10 : 18,
            VerticalAlignment = VerticalAlignment.Bottom,
            CornerRadius = new CornerRadius(compact ? 3 : 4),
            Background = new SolidColorBrush(soft),
            Margin = new Thickness(0, compact ? 4 : 10, 0, 0)
        };
        Grid.SetRow(cardStub, 3);
        layout.Children.Add(cardStub);

        return new Border
        {
            Background = new SolidColorBrush(bg),
            Child = layout
        };
    }

    /// <summary>3px bottom color strip matching the Web Slides gallery cards.</summary>
    public static Control? BuildColorStrip(IReadOnlyList<string>? hexColors)
    {
        var parsed = (hexColors ?? [])
            .Select(TryParseColor)
            .OfType<Color>()
            .Take(5)
            .ToArray();
        if (parsed.Length == 0) return null;

        var strip = new UniformGrid
        {
            Rows = 1,
            Columns = parsed.Length,
            Height = 3,
            VerticalAlignment = VerticalAlignment.Bottom,
            IsHitTestVisible = false
        };
        foreach (var color in parsed)
            strip.Children.Add(new Border { Background = new SolidColorBrush(color) });
        return strip;
    }

    public static string FormatStyleSubtitle(SlidesStyle style)
    {
        if (!string.IsNullOrWhiteSpace(style.Description)) return style.Description!;
        if (string.Equals(style.Status, "draft", StringComparison.OrdinalIgnoreCase))
            return "确认配色、字体与品牌元素";
        if (style.SourcePages is > 0) return $"导入风格 · {style.SourcePages} 页参考";
        if (!string.IsNullOrWhiteSpace(style.SourceName)) return style.SourceName!;
        return "沿用已有文稿的设计";
    }

    /// <summary>
    /// Shared frameless 16:9 style card used by both the empty-chat Slides stage and the setup dialog.
    /// Visual styling relies on the host window/view styles: stylecard, styleframe, stylering, stylecheck, stylename, stylenote.
    /// </summary>
    public static Button BuildStyleCard(SlidesStyle style, bool isSelected, Action onClick, out Image thumbnailImage)
    {
        var thumbLayers = new Panel();
        thumbLayers.Children.Add(BuildPalettePlaceholder(style.Colors));

        thumbnailImage = new Image
        {
            Stretch = Stretch.UniformToFill,
            IsVisible = false
        };
        RenderOptions.SetBitmapInterpolationMode(thumbnailImage, BitmapInterpolationMode.HighQuality);
        thumbLayers.Children.Add(thumbnailImage);

        if (BuildColorStrip(style.Colors) is { } strip)
            thumbLayers.Children.Add(strip);

        var clippedThumb = new Border
        {
            Classes = { "styleframe" },
            Child = thumbLayers
        };

        var checkIcon = new TextBlock
        {
            Classes = { "icon" },
            Text = "\uE73E",
            FontSize = 10,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        checkIcon.Bind(TextBlock.ForegroundProperty, checkIcon.GetResourceObservable("Brush.Text.OnPrimary"));

        var frameOverlay = new Panel();
        frameOverlay.Children.Add(clippedThumb);
        frameOverlay.Children.Add(new Border { Classes = { "stylering" } });
        frameOverlay.Children.Add(new Border
        {
            Classes = { "stylecheck" },
            Child = checkIcon
        });

        var frame = new AspectRatioBox { Ratio = 16d / 9d, Child = frameOverlay };

        var nameBlock = new TextBlock { Classes = { "stylename" }, Text = style.Name };
        var isDraft = string.Equals(style.Status, "draft", StringComparison.OrdinalIgnoreCase);
        Control titleHeader;
        if (isDraft)
        {
            var badgeText = new TextBlock { Text = "待确认", FontSize = 10.5 };
            badgeText.Bind(TextBlock.ForegroundProperty, badgeText.GetResourceObservable("Brush.Warning.Foreground"));
            var badge = new Border
            {
                Padding = new Thickness(5, 1),
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = badgeText
            };
            badge.Bind(Border.BackgroundProperty, badge.GetResourceObservable("Brush.Warning.Surface"));
            badge.Bind(Border.CornerRadiusProperty, badge.GetResourceObservable("Radius.Xs"));

            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            row.Children.Add(nameBlock);
            Grid.SetColumn(badge, 1);
            row.Children.Add(badge);
            titleHeader = row;
        }
        else
        {
            titleHeader = nameBlock;
        }

        var subtitle = FormatStyleSubtitle(style);
        var noteBlock = new TextBlock { Classes = { "stylenote" }, Text = subtitle };
        var caption = new StackPanel
        {
            Margin = new Thickness(2, 7, 2, 0),
            Spacing = 2,
            Children = { titleHeader, noteBlock }
        };

        var button = new Button
        {
            Classes = { "stylecard" },
            Tag = style.Id,
            Content = new StackPanel { Children = { frame, caption } }
        };
        if (isSelected) button.Classes.Add("selected");
        ToolTip.SetTip(button, string.IsNullOrWhiteSpace(subtitle) ? style.Name : $"{style.Name} — {subtitle}");
        button.Click += (_, _) => onClick();
        return button;
    }

    private static Color? TryParseColor(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return Color.TryParse(value.Trim(), out var color) ? color : null;
    }

    private static bool IsLight(Color c) => (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) > 155;
}
