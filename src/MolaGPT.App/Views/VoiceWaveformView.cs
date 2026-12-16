using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using MolaGPT.ViewModels;

namespace MolaGPT.App.Views;

/// <summary>Level bars for the take, newest on the right. Redraws only when a level arrives.</summary>
public sealed class VoiceWaveformView : Control
{
    private const double Bar = 3;
    private const double Gap = 2;

    public static readonly StyledProperty<VoiceWaveform?> WaveformProperty =
        AvaloniaProperty.Register<VoiceWaveformView, VoiceWaveform?>(nameof(Waveform));

    public static readonly StyledProperty<IBrush?> FillProperty =
        AvaloniaProperty.Register<VoiceWaveformView, IBrush?>(nameof(Fill));

    static VoiceWaveformView() => AffectsRender<VoiceWaveformView>(FillProperty);

    public VoiceWaveform? Waveform
    {
        get => GetValue(WaveformProperty);
        set => SetValue(WaveformProperty, value);
    }

    public IBrush? Fill
    {
        get => GetValue(FillProperty);
        set => SetValue(FillProperty, value);
    }

    private VoiceWaveform? _observed;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == WaveformProperty) Observe(Waveform);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Observe(Waveform);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Observe(null);
        base.OnDetachedFromVisualTree(e);
    }

    private void Observe(VoiceWaveform? waveform)
    {
        if (_observed is not null) _observed.Changed -= InvalidateVisual;
        _observed = waveform;
        if (_observed is not null) _observed.Changed += InvalidateVisual;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        if (Waveform is not { } waveform || Fill is not { } fill) return;
        var count = Math.Min(waveform.Capacity, (int)((Bounds.Width + Gap) / (Bar + Gap)));
        var middle = Bounds.Height / 2;
        var x = Bounds.Width - count * (Bar + Gap) + Gap;
        for (var i = waveform.Capacity - count; i < waveform.Capacity; i++, x += Bar + Gap)
        {
            // Silence stays a row of dots rather than vanishing.
            var height = Math.Max(Bar, waveform[i] * Bounds.Height);
            context.DrawRectangle(fill, null, new RoundedRect(new Rect(x, middle - height / 2, Bar, height), Bar / 2));
        }
    }
}
