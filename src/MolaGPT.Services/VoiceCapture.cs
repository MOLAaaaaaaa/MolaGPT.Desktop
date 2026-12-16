using System.Runtime.InteropServices;
using System.Threading.Channels;
using MolaGPT.Core.Voice;
using Windows.Media;
using Windows.Media.Audio;
using Windows.Media.Capture;
using Windows.Media.MediaProperties;
using Windows.Media.Render;
using WinRT;

namespace MolaGPT.Desktop.Services;

/// <summary>
/// Default capture device through AudioGraph. The graph itself runs at 16 kHz mono float so
/// Windows resamples and downmixes; asking only the output node for 16 kHz sums channels unscaled.
/// </summary>
public sealed class VoiceCapture : IVoiceCapture
{
    private const int SampleRate = 16_000;

    public async Task RecordAsync(VoiceCaptureControl control, ChannelWriter<byte[]> frames, CancellationToken ct)
    {
        var settings = new AudioGraphSettings(AudioRenderCategory.Speech)
        {
            EncodingProperties = AudioEncodingProperties.CreatePcm(SampleRate, 1, 32),
        };
        settings.EncodingProperties.Subtype = "Float";
        var created = await AudioGraph.CreateAsync(settings).AsTask(ct).ConfigureAwait(false);
        if (created.Status != AudioGraphCreationStatus.Success) throw new VoiceException("recording_error");
        using var graph = created.Graph;
        if (graph.EncodingProperties.SampleRate != SampleRate || graph.EncodingProperties.ChannelCount != 1)
            throw new VoiceException("recording_error");

        var input = await graph.CreateDeviceInputNodeAsync(MediaCategory.Speech).AsTask(ct).ConfigureAwait(false);
        if (input.Status == AudioDeviceNodeCreationStatus.AccessDenied) throw new VoiceException("permission_denied");
        if (input.Status != AudioDeviceNodeCreationStatus.Success) throw new VoiceException("recording_error");
        using var device = input.DeviceInputNode;
        using var output = graph.CreateFrameOutputNode();
        device.AddOutgoingConnection(output);

        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var packet = new byte[VoiceFormat.PacketBytes];
        var samples = Array.Empty<float>();
        var filled = 0;
        var total = 0;
        double power = 0;
        var window = 0;

        void Finish()
        {
            if (filled > 0 && !frames.TryWrite(packet.AsSpan(0, filled).ToArray())) throw new VoiceException("audio_backlog");
            filled = 0;
            done.TrySetResult();
        }

        var gate = new object();
        long lastSample = Environment.TickCount64;
        using var watchdog = new Timer(_ =>
        {
            if (Environment.TickCount64 - Interlocked.Read(ref lastSample) >= 3000)
                done.TrySetException(new VoiceException("recording_error"));
        }, null, 3000, 500);

        void OnQuantum(AudioGraph sender, object args)
        {
            lock (gate) ReadQuantum();
        }

        void ReadQuantum()
        {
            if (done.Task.IsCompleted) return;
            try
            {
                if (control.Stopped)
                {
                    Finish();
                    return;
                }
                using var frame = output.GetFrame();
                using var buffer = frame.LockBuffer(AudioBufferAccessMode.Read);
                var count = (int)buffer.Length / sizeof(float);
                if (count == 0) return;
                Interlocked.Exchange(ref lastSample, Environment.TickCount64);
                if (samples.Length < count) samples = new float[count];
                using (var reference = buffer.CreateReference())
                {
                    // The pointer is only valid inside this callback; copy out before anything else.
                    reference.As<IMemoryBufferByteAccess>().GetBuffer(out var data, out _);
                    Marshal.Copy(data, samples, 0, count);
                }
                var max = control.MaxMs * (SampleRate / 1000);
                for (var i = 0; i < count && total < max; i++, total++)
                {
                    var value = (short)Math.Clamp((int)Math.Round(samples[i] * 32767f), short.MinValue, short.MaxValue);
                    packet[filled++] = (byte)value;
                    packet[filled++] = (byte)(value >> 8);
                    if (filled == packet.Length)
                    {
                        if (!frames.TryWrite(packet)) throw new VoiceException("audio_backlog");
                        packet = new byte[VoiceFormat.PacketBytes];
                        filled = 0;
                    }
                    power += (double)value * value;
                    if (++window == VoiceCaptureControl.MeterWindowSamples)
                    {
                        control.ElapsedMs = (total + 1) / (SampleRate / 1000);
                        control.Meter(control.ElapsedMs, VoiceCaptureControl.Level(Math.Sqrt(power / window) / 32768));
                        power = 0;
                        window = 0;
                    }
                }
                control.ElapsedMs = total / (SampleRate / 1000);
                if (total >= max) Finish();
            }
            catch (VoiceException e)
            {
                done.TrySetException(e);
            }
            catch (Exception)
            {
                // WinRT callbacks run outside the awaiting task's exception boundary.
                done.TrySetException(new VoiceException("recording_error"));
            }
        }

        graph.QuantumStarted += OnQuantum;
        graph.UnrecoverableErrorOccurred += OnFailure;
        void OnFailure(AudioGraph sender, AudioGraphUnrecoverableErrorOccurredEventArgs args) =>
            done.TrySetException(new VoiceException("recording_error"));
        using var cancel = ct.Register(() => done.TrySetCanceled(ct));
        try
        {
            graph.Start();
            await done.Task.ConfigureAwait(false);
        }
        finally
        {
            done.TrySetCanceled();
            graph.QuantumStarted -= OnQuantum;
            graph.UnrecoverableErrorOccurred -= OnFailure;
            // Drain any in-flight callback before releasing its nodes. Stop may wait for callbacks.
            lock (gate) { }
            graph.Stop();
        }
    }

    [ComImport, Guid("5B0D3235-4DBA-4D44-865E-8F1D0E4FD04D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMemoryBufferByteAccess
    {
        void GetBuffer(out IntPtr buffer, out uint capacity);
    }
}
