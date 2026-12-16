using System.Threading.Channels;

namespace MolaGPT.Core.Voice;

/// <summary>Shared between one recording's capture thread and its session; never reused.</summary>
public sealed class VoiceCaptureControl(Action<int, float> meter)
{
    private volatile bool _stopped;
    private int _maxMs = VoiceFormat.MaxMs;
    private int _elapsedMs;

    public bool Stopped => _stopped;
    public void Stop() => _stopped = true;

    /// <summary>Lowered to <c>ready.max_record_ms</c> once the session knows it.</summary>
    public int MaxMs
    {
        get => Volatile.Read(ref _maxMs);
        set => Volatile.Write(ref _maxMs, value);
    }

    /// <summary>Counted from captured samples, not wall time.</summary>
    public int ElapsedMs
    {
        get => Volatile.Read(ref _elapsedMs);
        set => Volatile.Write(ref _elapsedMs, value);
    }

    /// <summary>Elapsed milliseconds and a 0..1 waveform level, every 50 ms of audio.</summary>
    public Action<int, float> Meter { get; } = meter;

    public const int MeterWindowSamples = 800;

    /// <summary>Maps normalized RMS to a log-scale height that keeps room noise low (same curve as Android).</summary>
    public static float Level(double rms)
    {
        if (!double.IsFinite(rms) || rms <= 0) return 0;
        var linear = Math.Clamp((20 * Math.Log10(rms) + 52) / 34, 0, 1);
        return (float)Math.Pow(linear, 1.25);
    }
}

public interface IVoiceCapture
{
    /// <summary>
    /// Records 16 kHz mono S16LE into independent 100 ms packets until stopped, cancelled or
    /// <see cref="VoiceCaptureControl.MaxMs"/>, then writes the short tail packet and returns.
    /// A full channel is <c>audio_backlog</c>; device failures throw a <see cref="VoiceException"/>.
    /// </summary>
    Task RecordAsync(VoiceCaptureControl control, ChannelWriter<byte[]> frames, CancellationToken ct);
}
