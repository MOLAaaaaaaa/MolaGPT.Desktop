using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using MolaGPT.App.Rendering;

namespace MolaGPT.App.Views;

/// <summary>
/// Discrete sliding-capsule selector for reasoning effort levels.
/// Sizes track layers once per layout/level change and animates only
/// transforms via <see cref="ToolMotion"/> so gliding and dragging incur
/// zero per-frame layout passes on the low-latency swap chain.
/// </summary>
public sealed class ReasoningEffortSlider : Border
{
    private const double DragThresholdPx = 3;
    private static readonly TimeSpan GlideDuration = TimeSpan.FromMilliseconds(180);
    private static readonly TimeSpan SnapDuration = TimeSpan.FromMilliseconds(140);

    public static readonly StyledProperty<IReadOnlyList<string>?> LevelsProperty =
        AvaloniaProperty.Register<ReasoningEffortSlider, IReadOnlyList<string>?>(nameof(Levels));

    public static readonly StyledProperty<string?> SelectedLevelProperty =
        AvaloniaProperty.Register<ReasoningEffortSlider, string?>(
            nameof(SelectedLevel),
            defaultBindingMode: BindingMode.TwoWay);

    private readonly Panel _innerPanel = new();
    private readonly Canvas _overlayCanvas = new() { IsHitTestVisible = false, ClipToBounds = false };
    private readonly Border _trailClip;
    private readonly Border _trail;
    private readonly Border _thumb;
    private readonly UniformGrid _stopsGrid = new() { Rows = 1, IsHitTestVisible = false };
    private readonly TranslateTransform _trailTranslate = new();
    private readonly ScaleTransform _thumbScale = new(1, 1);
    private readonly TranslateTransform _thumbTranslate = new();
    private readonly ToolMotion _motion;

    private readonly List<TextBlock> _stopLabels = new();
    private IReadOnlyList<string> _levels = Array.Empty<string>();
    private int _selectedIndex = -1;
    private int _hoverIndex = -1;
    private int _appliedActiveIndex = -1;
    private int _appliedHoverIndex = -1;
    private bool _appliedOff;

    private double _trackWidth;
    private double _trackHeight;
    private double _segWidth;
    private double _maxThumbX;
    private double _visualRatio;
    private bool _hasLaidOut;
    private bool _pointerDown;
    private bool _isDragging;
    private double _pressX;

    public ReasoningEffortSlider()
    {
        Height = 36;
        Padding = new Thickness(3);
        BorderThickness = new Thickness(1);
        ClipToBounds = true;
        Focusable = true;
        Cursor = new Cursor(StandardCursorType.Hand);
        AutomationProperties.SetName(this, "推理强度");
        this.WithRadius("Radius.Md");

        _trail = new Border
        {
            Classes = { "effort-trail" },
            IsHitTestVisible = false,
            RenderTransform = _trailTranslate,
        }.WithRadius("Radius.Sm");

        _trailClip = new Border
        {
            ClipToBounds = true,
            IsHitTestVisible = false,
            IsVisible = false,
            Child = _trail,
        }.WithRadius("Radius.Sm");

        _thumb = new Border
        {
            Classes = { "effort-thumb" },
            BorderThickness = new Thickness(1),
            IsHitTestVisible = false,
            IsVisible = false,
            RenderTransformOrigin = RelativePoint.Center,
            RenderTransform = new TransformGroup
            {
                Children = { _thumbScale, _thumbTranslate }
            }
        }.WithRadius("Radius.Sm");

        _overlayCanvas.Children.Add(_trailClip);
        _overlayCanvas.Children.Add(_thumb);
        _innerPanel.Children.Add(_overlayCanvas);
        _innerPanel.Children.Add(_stopsGrid);
        Child = _innerPanel;

        _motion = new ToolMotion(this, OnMotionFrame);
        _innerPanel.SizeChanged += (_, _) => OnTrackResized();

        AddStyles();
    }

    public IReadOnlyList<string>? Levels
    {
        get => GetValue(LevelsProperty);
        set => SetValue(LevelsProperty, value);
    }

    public string? SelectedLevel
    {
        get => GetValue(SelectedLevelProperty);
        set => SetValue(SelectedLevelProperty, value);
    }

    private void AddStyles()
    {
        Styles.Add(new Style(x => x.OfType<ReasoningEffortSlider>())
        {
            Setters =
            {
                new Setter(BackgroundProperty, new DynamicResourceExtension("Brush.Bg.Sunken")),
                new Setter(BorderBrushProperty, new DynamicResourceExtension("Brush.Border.Subtle")),
            }
        });
        Styles.Add(new Style(x => x.OfType<ReasoningEffortSlider>().Class(":focus-visible"))
        {
            Setters =
            {
                new Setter(BorderBrushProperty, new DynamicResourceExtension("Brush.Primary.Border")),
            }
        });
        Styles.Add(new Style(x => x.OfType<Border>().Class("effort-trail"))
        {
            Setters =
            {
                new Setter(BackgroundProperty, new DynamicResourceExtension("Brush.Primary.Soft")),
            }
        });
        Styles.Add(new Style(x => x.OfType<Border>().Class("effort-thumb"))
        {
            Setters =
            {
                new Setter(BackgroundProperty, new DynamicResourceExtension("Brush.Segment.Active")),
                new Setter(BorderBrushProperty, new DynamicResourceExtension("Brush.Primary.Border")),
            }
        });
        Styles.Add(new Style(x => x.OfType<ReasoningEffortSlider>().Class("off").Descendant().OfType<Border>().Class("effort-thumb"))
        {
            Setters =
            {
                new Setter(BorderBrushProperty, new DynamicResourceExtension("Brush.Border")),
            }
        });
        Styles.Add(new Style(x => x.OfType<TextBlock>().Class("effort-stop"))
        {
            Setters =
            {
                new Setter(TextBlock.ForegroundProperty, new DynamicResourceExtension("Brush.Text.Secondary")),
                new Setter(TextBlock.FontWeightProperty, FontWeight.Normal),
            }
        });
        Styles.Add(new Style(x => x.OfType<TextBlock>().Class("effort-stop").Class("hover"))
        {
            Setters =
            {
                new Setter(TextBlock.ForegroundProperty, new DynamicResourceExtension("Brush.Text.Primary")),
            }
        });
        Styles.Add(new Style(x => x.OfType<TextBlock>().Class("effort-stop").Class("active"))
        {
            Setters =
            {
                new Setter(TextBlock.ForegroundProperty, new DynamicResourceExtension("Brush.Primary.Text")),
                new Setter(TextBlock.FontWeightProperty, FontWeight.SemiBold),
            }
        });
        Styles.Add(new Style(x => x.OfType<ReasoningEffortSlider>().Class("off").Descendant().OfType<TextBlock>().Class("effort-stop").Class("active"))
        {
            Setters =
            {
                new Setter(TextBlock.ForegroundProperty, new DynamicResourceExtension("Brush.Text.Primary")),
                new Setter(TextBlock.FontWeightProperty, FontWeight.SemiBold),
            }
        });
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == LevelsProperty)
        {
            RebuildStops();
        }
        else if (change.Property == SelectedLevelProperty)
        {
            SyncFromSelectedLevel(animate: !_isDragging && _hasLaidOut && this.IsAttachedToVisualTree());
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _pointerDown = false;
        _isDragging = false;
        _motion.Stop();
        ResetThumbScale();
        UpdateTrackLayout(force: true);
        SyncFromSelectedLevel(animate: false);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _motion.Stop();
        _pointerDown = false;
        _isDragging = false;
        SetHoverIndex(-1);
        ResetThumbScale();
        base.OnDetachedFromVisualTree(e);
    }

    private static bool LevelsEqual(IReadOnlyList<string> a, IReadOnlyList<string> b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (!string.Equals(a[i], b[i], StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    private void RebuildStops()
    {
        var next = Levels ?? Array.Empty<string>();
        if (LevelsEqual(_levels, next))
        {
            SyncFromSelectedLevel(animate: false);
            return;
        }

        _motion.Stop();
        _stopsGrid.Children.Clear();
        _stopLabels.Clear();
        _hoverIndex = -1;
        _appliedActiveIndex = -1;
        _appliedHoverIndex = -1;
        _levels = next;

        foreach (var level in _levels)
        {
            var text = EffortLabelConverter.Instance.Convert(level, typeof(string), null, CultureInfo.CurrentCulture) as string ?? level;
            var label = new TextBlock
            {
                Classes = { "effort-stop" },
                Text = text,
                FontSize = 12,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                TextAlignment = TextAlignment.Center,
            };
            _stopLabels.Add(label);
            _stopsGrid.Children.Add(new Border
            {
                Background = Brushes.Transparent,
                Padding = new Thickness(8, 0),
                MinWidth = 46,
                VerticalAlignment = VerticalAlignment.Stretch,
                Child = label
            });
        }

        UpdateTrackLayout(force: true);
        SyncFromSelectedLevel(animate: false);
    }

    private void OnTrackResized()
    {
        var wasLaidOut = _hasLaidOut;
        UpdateTrackLayout(force: false);
        if (!wasLaidOut && _hasLaidOut && _selectedIndex >= 0)
            _visualRatio = StopRatio(_selectedIndex);
        ApplyTransforms();
    }

    /// <summary>Updates static track/thumb dimensions only when size or stop count changes.</summary>
    private void UpdateTrackLayout(bool force)
    {
        var width = _innerPanel.Bounds.Width;
        var height = _innerPanel.Bounds.Height;
        var count = _levels.Count;
        if (width <= 0 || height <= 0 || count == 0)
        {
            _hasLaidOut = false;
            _trackWidth = 0;
            _trackHeight = 0;
            _segWidth = 0;
            _maxThumbX = 0;
            if (_thumb.IsVisible) _thumb.IsVisible = false;
            if (_trailClip.IsVisible) _trailClip.IsVisible = false;
            return;
        }

        var segWidth = width / count;
        var dimsChanged = force
            || Math.Abs(width - _trackWidth) > 0.01
            || Math.Abs(height - _trackHeight) > 0.01
            || Math.Abs(segWidth - _segWidth) > 0.01;

        _hasLaidOut = true;
        if (!dimsChanged) return;

        _trackWidth = width;
        _trackHeight = height;
        _segWidth = segWidth;
        _maxThumbX = Math.Max(0, width - segWidth);

        _trailClip.Width = width;
        _trailClip.Height = height;
        _trail.Width = width;
        _trail.Height = height;
        _thumb.Width = segWidth;
        _thumb.Height = height;

        if (!_trailClip.IsVisible) _trailClip.IsVisible = true;
        if (!_thumb.IsVisible) _thumb.IsVisible = true;
    }

    private void SyncFromSelectedLevel(bool animate)
    {
        var idx = FindIndex(SelectedLevel);
        _selectedIndex = idx;
        UpdateVisualClasses();

        if (idx < 0 || _levels.Count == 0)
        {
            _motion.Stop();
            if (_thumb.IsVisible) _thumb.IsVisible = false;
            if (_trailClip.IsVisible) _trailClip.IsVisible = false;
            return;
        }

        if (_hasLaidOut)
        {
            if (!_trailClip.IsVisible) _trailClip.IsVisible = true;
            if (!_thumb.IsVisible) _thumb.IsVisible = true;
        }

        var targetRatio = StopRatio(idx);
        if (animate && _hasLaidOut)
        {
            _motion.Start(_visualRatio, targetRatio, GlideDuration);
        }
        else
        {
            _motion.Stop();
            _visualRatio = targetRatio;
            ApplyTransforms();
        }
    }

    private int FindIndex(string? value)
    {
        if (_levels.Count == 0) return -1;
        if (!string.IsNullOrEmpty(value))
        {
            for (var i = 0; i < _levels.Count; i++)
            {
                if (string.Equals(_levels[i], value, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
        }
        return 0;
    }

    private double StopRatio(int index) =>
        _levels.Count <= 1 ? 0 : Math.Clamp((double)index / (_levels.Count - 1), 0, 1);

    private bool IsOffLevel(int index) =>
        index >= 0 && index < _levels.Count
        && (_levels[index].Equals("none", StringComparison.OrdinalIgnoreCase)
            || _levels[index].Equals("off", StringComparison.OrdinalIgnoreCase));

    private void UpdateVisualClasses()
    {
        var isOff = IsOffLevel(_selectedIndex);
        if (isOff != _appliedOff)
        {
            _appliedOff = isOff;
            Classes.Set("off", isOff);
        }

        if (_appliedActiveIndex != _selectedIndex)
        {
            if (_appliedActiveIndex >= 0 && _appliedActiveIndex < _stopLabels.Count)
                _stopLabels[_appliedActiveIndex].Classes.Set("active", false);
            if (_selectedIndex >= 0 && _selectedIndex < _stopLabels.Count)
            {
                _stopLabels[_selectedIndex].Classes.Set("hover", false);
                _stopLabels[_selectedIndex].Classes.Set("active", true);
            }
            _appliedActiveIndex = _selectedIndex;
        }

        var effectiveHover = _hoverIndex == _selectedIndex ? -1 : _hoverIndex;
        if (_appliedHoverIndex != effectiveHover)
        {
            if (_appliedHoverIndex >= 0 && _appliedHoverIndex < _stopLabels.Count)
                _stopLabels[_appliedHoverIndex].Classes.Set("hover", false);
            if (effectiveHover >= 0 && effectiveHover < _stopLabels.Count)
                _stopLabels[effectiveHover].Classes.Set("hover", true);
            _appliedHoverIndex = effectiveHover;
        }
    }

    private void SetHoverIndex(int index)
    {
        if (index == _hoverIndex) return;
        _hoverIndex = index;
        UpdateVisualClasses();
    }

    private void OnMotionFrame(double ratio)
    {
        _visualRatio = ratio;
        ApplyTransforms();
    }

    /// <summary>Hot-path per-frame update: mutates transforms only (0 layout passes).</summary>
    private void ApplyTransforms()
    {
        if (!_hasLaidOut || _levels.Count == 0 || _selectedIndex < 0) return;

        var thumbX = Math.Clamp(_visualRatio, 0, 1) * _maxThumbX;
        _thumbTranslate.X = thumbX;

        var isOff = IsOffLevel(_selectedIndex);
        if (isOff && !_isDragging)
        {
            _trailTranslate.X = -_trackWidth - 2;
        }
        else if (_levels.Count == 1)
        {
            _trailTranslate.X = isOff ? -_trackWidth - 2 : 0;
        }
        else if (isOff)
        {
            var reveal = Math.Min(_segWidth, thumbX * 2);
            _trailTranslate.X = reveal <= 0.5 ? -_trackWidth - 2 : Math.Clamp(reveal - _trackWidth, -_trackWidth, 0);
        }
        else
        {
            _trailTranslate.X = Math.Clamp(thumbX + _segWidth - _trackWidth, -_trackWidth, 0);
        }
    }

    private void CommitIndex(int index, bool animate)
    {
        if (_levels.Count == 0) return;
        index = Math.Clamp(index, 0, _levels.Count - 1);
        var level = _levels[index];
        var changed = !string.Equals(SelectedLevel, level, StringComparison.OrdinalIgnoreCase);
        _selectedIndex = index;
        UpdateVisualClasses();

        if (changed)
        {
            SetCurrentValue(SelectedLevelProperty, level);
            return;
        }

        if (!_isDragging)
        {
            var target = StopRatio(index);
            if (animate && _hasLaidOut)
                _motion.Start(_visualRatio, target, GlideDuration);
            else
            {
                _motion.Stop();
                _visualRatio = target;
                ApplyTransforms();
            }
        }
    }

    private int PositionToSegmentIndex(double x)
    {
        if (_segWidth <= 0 || _levels.Count <= 1) return 0;
        return Math.Clamp((int)Math.Floor(x / _segWidth), 0, _levels.Count - 1);
    }

    private double PositionToRatio(double x)
    {
        if (_maxThumbX <= 0 || _levels.Count <= 1) return 0;
        return Math.Clamp((x - _segWidth * 0.5) / _maxThumbX, 0, 1);
    }

    private void ResetThumbScale()
    {
        _thumbScale.ScaleX = 1;
        _thumbScale.ScaleY = 1;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (_levels.Count == 0 || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        Focus(NavigationMethod.Pointer);
        e.Pointer.Capture(this);
        var pos = e.GetPosition(_innerPanel);
        _pointerDown = true;
        _isDragging = false;
        _pressX = pos.X;

        var clickedIdx = PositionToSegmentIndex(pos.X);
        CommitIndex(clickedIdx, animate: true);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_levels.Count == 0) return;

        var pos = e.GetPosition(_innerPanel);
        if (!_pointerDown)
        {
            SetHoverIndex(PositionToSegmentIndex(pos.X));
            return;
        }

        if (!_isDragging && Math.Abs(pos.X - _pressX) > DragThresholdPx)
        {
            _isDragging = true;
            _motion.Stop();
            _thumbScale.ScaleX = 0.97;
            _thumbScale.ScaleY = 0.95;
        }

        if (!_isDragging) return;

        var nextRatio = PositionToRatio(pos.X);
        if (Math.Abs(nextRatio - _visualRatio) <= 0.0001) return;

        _visualRatio = nextRatio;
        var snapped = _levels.Count <= 1
            ? 0
            : Math.Clamp((int)Math.Round(_visualRatio * (_levels.Count - 1)), 0, _levels.Count - 1);
        if (snapped != _selectedIndex)
            CommitIndex(snapped, animate: false);

        ApplyTransforms();
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_pointerDown) return;
        FinishDrag(e.Pointer);
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (_pointerDown) FinishDrag(null);
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        SetHoverIndex(-1);
    }

    private void FinishDrag(IPointer? pointer)
    {
        _pointerDown = false;
        var wasDragging = _isDragging;
        _isDragging = false;
        ResetThumbScale();
        if (pointer is not null && Equals(pointer.Captured, this))
            pointer.Capture(null);

        if (wasDragging && _selectedIndex >= 0)
        {
            var target = StopRatio(_selectedIndex);
            if (_hasLaidOut)
                _motion.Start(_visualRatio, target, SnapDuration);
            else
            {
                _visualRatio = target;
                ApplyTransforms();
            }
        }
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (_levels.Count <= 1) return;
        var step = e.Delta.Y != 0 ? (e.Delta.Y > 0 ? 1 : -1)
                 : e.Delta.X != 0 ? (e.Delta.X > 0 ? 1 : -1)
                 : 0;
        if (step == 0) return;

        CommitIndex(_selectedIndex + step, animate: true);
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_levels.Count <= 1) return;

        int? next = e.Key switch
        {
            Key.Left or Key.Down => _selectedIndex - 1,
            Key.Right or Key.Up => _selectedIndex + 1,
            Key.Home => 0,
            Key.End => _levels.Count - 1,
            _ => null
        };
        if (next is null) return;

        CommitIndex(next.Value, animate: true);
        e.Handled = true;
    }
}
