using System.Buffers;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using MolaGPT.Core.Auth;
using MolaGPT.Core.Net;

namespace MolaGPT.Core.Voice;

public static class VoiceFormat
{
    public const int MaxMs = 120_000;
    public const int BytesPerMs = 32;
    public const int PacketMs = 100;
    public const int PacketBytes = PacketMs * BytesPerMs;
}

/// <summary>A plain class rather than a record, so ToString never prints a credential.</summary>
public abstract class VoiceAccess
{
    /// <summary>The official path signs a ticket, opens the relay and the relay opens Doubao: it cannot share the direct budget.</summary>
    public abstract int StartupMs { get; }
    public int BufferPackets => StartupMs / VoiceFormat.PacketMs + 1;
}

public sealed class CustomVoiceAccess(string apiKey) : VoiceAccess
{
    internal string ApiKey { get; } = apiKey;
    public override int StartupMs => 5_000;
}

public enum VoiceConnection { Connecting, Ready, Closed }

internal sealed class VoiceTicket(string ticket, int maxMs)
{
    public string Ticket { get; } = ticket;
    public int MaxMs { get; } = maxMs;
}

/// <summary>
/// One authenticated relay connection kept on standby. Recordings run on it one at a
/// time; each owns its round id and callbacks, and only one writer touches the socket.
/// </summary>
public sealed class OfficialVoiceChannel : VoiceAccess
{
    internal const string RelayUrl = "wss://chatgpt.wljay.cn/v2/voice/stream";
    private static readonly HashSet<string> RetryableCodes = ["network_error", "connect_timeout", "finalize_timeout", "audio_backlog"];

    private readonly ClientWebSocket _socket = new();
    private readonly HttpMessageInvoker _invoker;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<string> _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _gate = new();
    private VoiceConnection _state = VoiceConnection.Connecting;

    internal readonly SemaphoreSlim Rounds = new(1, 1);
    internal volatile VoiceRound? Active;

    private OfficialVoiceChannel(IWebProxy proxy) => _invoker = VoiceSockets.Invoker(proxy);

    public override int StartupMs => 12_000;
    public VoiceConnection State { get { lock (_gate) return _state; } }
    public bool Retryable { get; private set; }

    /// <summary>Completes with the close reason once the connection is gone for good.</summary>
    public Task<string> Closed => _closed.Task;
    /// <summary>Faults with the close reason if the connection never reaches standby.</summary>
    public Task Ready => _ready.Task;

    internal static OfficialVoiceChannel Open(Func<CancellationToken, Task<VoiceTicket>> issue, IWebProxy proxy)
    {
        var channel = new OfficialVoiceChannel(proxy);
        _ = channel.RunAsync(issue);
        return channel;
    }

    private async Task RunAsync(Func<CancellationToken, Task<VoiceTicket>> issue)
    {
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        startup.CancelAfter(StartupMs);
        try
        {
            var ticket = await issue(startup.Token).ConfigureAwait(false);
            _socket.Options.SetRequestHeader("User-Agent", UserAgentProvider.FixedUa);
            _socket.Options.SetRequestHeader("Authorization", "Bearer " + ticket.Ticket);
            _socket.Options.SetRequestHeader("X-Voice-Standby", "2");
            VoiceSockets.Configure(_socket);
            await VoiceSockets.ConnectAsync(_socket, new Uri(RelayUrl), _invoker, status => status switch
            {
                401 => "auth_expired",
                403 => "not_eligible",
                429 => "rate_limited",
                _ => "network_error",
            }, startup.Token).ConfigureAwait(false);
            var receiving = ReceiveLoopAsync();
            await _ready.Task.WaitAsync(startup.Token).ConfigureAwait(false);
            await receiving.ConfigureAwait(false);
        }
        catch (VoiceException e)
        {
            Disconnect(e.Code);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            Disconnect("released");
        }
        catch (OperationCanceledException) when (startup.IsCancellationRequested)
        {
            Disconnect("connect_timeout");
        }
        catch (Exception e) when (e is HttpRequestException or WebSocketException or OperationCanceledException or IOException)
        {
            // The account handler cancels a ticket request whose account was switched meanwhile.
            Disconnect("network_error");
        }
        finally
        {
            _socket.Dispose();
            _invoker.Dispose();
        }
    }

    /// <summary>One long-lived reader: .NET only answers pings while a receive is pending.</summary>
    private async Task ReceiveLoopAsync()
    {
        var buffer = new ArrayBufferWriter<byte>(4096);
        try
        {
            while (await VoiceSockets.ReadTextAsync(_socket, buffer).ConfigureAwait(false) is { } text)
            {
                var packet = VoicePacket.Parse(text);
                var type = packet.Field("type");
                var round = packet.Field("round");
                if (type == "error" && round is null)
                {
                    Disconnect(packet.Field("code") ?? "protocol_error");
                    return;
                }
                if (type == "standby")
                {
                    lock (_gate)
                    {
                        if (_state == VoiceConnection.Connecting) _state = VoiceConnection.Ready;
                    }
                    _ready.TrySetResult();
                    continue;
                }
                if (State == VoiceConnection.Connecting || round is null) throw new VoiceException("protocol_error");
                if (Active is { } active && active.Round == round) active.Receive(packet);
            }
            Disconnect(_socket.CloseStatus == WebSocketCloseStatus.NormalClosure ? "idle" : "network_error");
        }
        catch (VoiceException e)
        {
            Disconnect(e.Code);
        }
        catch (Exception e) when (e is WebSocketException or ObjectDisposedException or OperationCanceledException or IOException)
        {
            Disconnect("network_error");
        }
    }

    /// <summary>The only send path; callers are serialized by <see cref="Rounds"/>.</summary>
    internal async Task SendAsync(ReadOnlyMemory<byte> data, WebSocketMessageType type)
    {
        try
        {
            await VoiceSockets.SendAsync(_socket, data, type).ConfigureAwait(false);
        }
        catch (VoiceException e)
        {
            Disconnect(e.Code);
            throw;
        }
    }

    internal Task SendTextAsync(string json) => SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text);

    public void Disconnect(string code)
    {
        lock (_gate)
        {
            if (_state == VoiceConnection.Closed) return;
            _state = VoiceConnection.Closed;
            Retryable = RetryableCodes.Contains(code);
        }
        _ready.TrySetException(new VoiceException(code));
        _ = _ready.Task.Exception;
        _closed.TrySetResult(code);
        Active?.Fail(code == "idle" ? "network_error" : code);
        _lifetime.Cancel();
        _socket.Abort();
    }
}

/// <summary>Callbacks for one recording; network threads complete it, the session awaits it.</summary>
internal sealed class VoiceRound(string? round, bool probe, Action<string> onPartial)
{
    private readonly DoubaoTranscript _transcript = new();
    private readonly string _id = Guid.NewGuid().ToString();
    private int _sequence;

    public string? Round { get; } = round;
    public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<string> Final { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public volatile bool Finishing;
    public volatile bool RemoteEnded;
    public int MaxMs { get; private set; } = VoiceFormat.MaxMs;

    public string EventId() => _id + "-" + Interlocked.Increment(ref _sequence);

    public void Receive(JsonObject packet)
    {
        if (Final.Task.IsCompleted) return;
        if (Round is not null && packet.Field("type") is "final" or "error") RemoteEnded = true;
        try
        {
            if (Round is not null && packet.Field("type") == "ready")
            {
                MaxMs = packet.Int("max_record_ms") is { } max and > 0 and <= VoiceFormat.MaxMs
                    ? max : throw new VoiceException("protocol_error");
            }
            switch (Round is not null ? VoicePacket.Relay(packet, Round) : _transcript.Accept(packet))
            {
                case VoiceEvent.Ready:
                    if (!Ready.TrySetResult()) Fail("protocol_error");
                    break;
                case VoiceEvent.Partial partial:
                    if (Ready.Task.IsCompletedSuccessfully) onPartial(partial.Text);
                    else Fail("protocol_error");
                    break;
                case VoiceEvent.Final final:
                    if (Finishing) Final.TrySetResult(final.Text);
                    else Fail("protocol_error");
                    break;
            }
        }
        catch (VoiceException e)
        {
            if (probe && Finishing && e.Code == "no_speech") Final.TrySetResult("");
            else Fail(e.Code);
        }
    }

    public void Fail(string code)
    {
        var failure = new VoiceException(code);
        Ready.TrySetException(failure);
        Final.TrySetException(failure);
        _ = Ready.Task.Exception;
        _ = Final.Task.Exception;
    }
}

internal static class VoiceSockets
{
    private const int MaxMessageBytes = 256 * 1024;
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// A private handler per connection: no redirects (ClientWebSocket would replay custom
    /// headers such as X-Api-Key to the new host), no cookies, and the caller's proxy.
    /// </summary>
    public static HttpMessageInvoker Invoker(IWebProxy proxy) => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        Proxy = proxy,
        UseProxy = true,
        ConnectTimeout = TimeSpan.FromSeconds(5),
    });

    public static void Configure(ClientWebSocket socket)
    {
        // Without a timeout .NET sends unsolicited pongs, which never reach nginx as reads.
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(20);
        socket.Options.CollectHttpResponseDetails = true;
    }

    public static async Task ConnectAsync(ClientWebSocket socket, Uri uri, HttpMessageInvoker invoker,
        Func<int, string> rejected, CancellationToken ct)
    {
        try
        {
            await socket.ConnectAsync(uri, invoker, ct).ConfigureAwait(false);
        }
        catch (WebSocketException) when (socket.HttpStatusCode != 0 && !ct.IsCancellationRequested)
        {
            throw new VoiceException(rejected((int)socket.HttpStatusCode));
        }
    }

    public static async Task SendAsync(ClientWebSocket socket, ReadOnlyMemory<byte> data, WebSocketMessageType type)
    {
        // Cancelling a send aborts the socket, which is what a stalled connection deserves.
        using var timeout = new CancellationTokenSource(SendTimeout);
        try
        {
            await socket.SendAsync(data, type, true, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is OperationCanceledException or WebSocketException or ObjectDisposedException or IOException)
        {
            throw new VoiceException("network_error");
        }
    }

    /// <summary>Returns the next complete text message, or null once the peer closes.</summary>
    public static async Task<string?> ReadTextAsync(ClientWebSocket socket, ArrayBufferWriter<byte> buffer)
    {
        buffer.Clear();
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer.GetMemory(4096), CancellationToken.None).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close) return null;
            if (result.MessageType != WebSocketMessageType.Text) throw new VoiceException("protocol_error");
            buffer.Advance(result.Count);
            if (buffer.WrittenCount > MaxMessageBytes) throw new VoiceException("protocol_error");
            if (result.EndOfMessage) return Encoding.UTF8.GetString(buffer.WrittenSpan);
        }
    }
}

/// <summary>Signs tickets through the account client only; neither WebSocket inherits its cookies, renewal or redirects.</summary>
public sealed class VoiceClient(HttpClient account, Func<string?> accountToken, AppProxy proxy)
{
    private const string TicketUrl = "https://chatgpt.wljay.cn/v2/api/auth/voice_session.php";
    private const string DoubaoUrl = "wss://openspeech.bytedance.com/api/v3/speech-to-text/realtime";
    private const string SessionTail = ""","session":{"type":"transcription","audio":{"input":{"format":{"type":"pcm","rate":16000},"transcription":{"model":"seed-asr-realtime-2.0","delay":"medium"},"turn_detection":null}}}}""";

    public OfficialVoiceChannel PrepareOfficial() => OfficialVoiceChannel.Open(IssueTicketAsync, proxy.Official);

    private async Task<VoiceTicket> IssueTicketAsync(CancellationToken ct)
    {
        var token = accountToken();
        if (string.IsNullOrEmpty(token)) throw new VoiceException("auth_expired");
        using var request = new HttpRequestMessage(HttpMethod.Post, TicketUrl);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await account.SendAsync(request, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Unauthorized) throw new VoiceException("auth_expired");
        if (response.StatusCode == HttpStatusCode.NotFound) throw new VoiceException("disabled");
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            string? code = null;
            try { code = VoicePacket.Parse(body).Field("code"); }
            catch (VoiceException) { }
            throw new VoiceException(code ?? "busy");
        }
        var json = VoicePacket.Parse(body);
        if (json.Int("max_record_ms") is not (> 0 and var max) || json.Field("url") != OfficialVoiceChannel.RelayUrl
            || json.Field("ticket") is not { Length: > 0 } ticket)
            throw new VoiceException("protocol_error");
        return new VoiceTicket(ticket, Math.Min(max, VoiceFormat.MaxMs));
    }

    /// <summary>Opens a Doubao session and closes it at once without audio.</summary>
    public Task VerifyAsync(string apiKey, CancellationToken ct) =>
        RunAsync(new CustomVoiceAccess(apiKey), null, _ => { }, _ => { }, ct);

    /// <param name="frames">PCM packets; the writer completes it when capture stops, or faults it with a <see cref="VoiceException"/>.</param>
    public async Task<string> TranscribeAsync(VoiceAccess access, ChannelReader<byte[]> frames,
        Action<int> onReady, Action<string> onPartial, CancellationToken ct)
    {
        if (access is not OfficialVoiceChannel channel) return await RunAsync(access, frames, onReady, onPartial, ct).ConfigureAwait(false);
        await channel.Rounds.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await RunAsync(access, frames, onReady, onPartial, ct).ConfigureAwait(false);
        }
        finally
        {
            channel.Rounds.Release();
        }
    }

    private async Task<string> RunAsync(VoiceAccess access, ChannelReader<byte[]>? frames,
        Action<int> onReady, Action<string> onPartial, CancellationToken ct)
    {
        var channel = access as OfficialVoiceChannel;
        ClientWebSocket? doubao = null;
        HttpMessageInvoker? invoker = null;
        VoiceRound? listener = null;
        var started = false;
        var normal = false;
        try
        {
            using (var startup = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                startup.CancelAfter(access.StartupMs);
                try
                {
                    if (channel is not null)
                    {
                        await channel.Ready.WaitAsync(startup.Token).ConfigureAwait(false);
                        listener = new VoiceRound(Guid.NewGuid().ToString(), false, onPartial);
                        channel.Active = listener;
                        started = true;
                        await channel.SendTextAsync($$"""{"type":"start","round":"{{listener.Round}}"}""").ConfigureAwait(false);
                    }
                    else
                    {
                        var key = ((CustomVoiceAccess)access).ApiKey;
                        if (key.Length == 0 || key.Any(c => c < 33 || c > 126)) throw new VoiceException("invalid_key");
                        listener = new VoiceRound(null, frames is null, onPartial);
                        doubao = new ClientWebSocket();
                        invoker = VoiceSockets.Invoker(proxy.General);
                        doubao.Options.SetRequestHeader("X-Api-Key", key);
                        VoiceSockets.Configure(doubao);
                        await VoiceSockets.ConnectAsync(doubao, new Uri(DoubaoUrl), invoker, status => status switch
                        {
                            401 => "invalid_key",
                            403 => "service_not_enabled",
                            429 => "rate_limited",
                            _ => "network_error",
                        }, startup.Token).ConfigureAwait(false);
                        _ = ReceiveDoubaoAsync(doubao, listener);
                        await SendDoubaoAsync(doubao, """{"type":"session.create","event_id":""" + "\"" + listener.EventId() + "\"" + SessionTail).ConfigureAwait(false);
                    }
                    await listener.Ready.Task.WaitAsync(startup.Token).ConfigureAwait(false);
                }
                catch (Exception e) when (e is OperationCanceledException or WebSocketException or HttpRequestException
                    && !ct.IsCancellationRequested)
                {
                    throw new VoiceException(startup.IsCancellationRequested ? "connect_timeout" : "network_error");
                }
            }

            onReady(listener.MaxMs);
            if (frames is not null)
            {
                var limit = listener.MaxMs * VoiceFormat.BytesPerMs;
                var sent = 0;
                while (true)
                {
                    var wait = frames.WaitToReadAsync(ct).AsTask();
                    if (await Task.WhenAny(wait, listener.Final.Task).ConfigureAwait(false) != wait)
                    {
                        await listener.Final.Task.ConfigureAwait(false);
                        throw new VoiceException("protocol_error");
                    }
                    if (!await wait.ConfigureAwait(false)) break;
                    while (frames.TryRead(out var frame))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (listener.Final.Task.IsCompleted)
                        {
                            await listener.Final.Task.ConfigureAwait(false);
                            throw new VoiceException("protocol_error");
                        }
                        // The limit may already have been reached inside the startup buffer.
                        var count = Math.Min(frame.Length, limit - sent);
                        if (count <= 0) continue;
                        if (channel is not null) await channel.SendAsync(frame.AsMemory(0, count), WebSocketMessageType.Binary).ConfigureAwait(false);
                        else await SendDoubaoAsync(doubao!, $$"""{"type":"input_audio_buffer.append","event_id":"{{listener.EventId()}}","audio":"{{Convert.ToBase64String(frame, 0, count)}}"}""").ConfigureAwait(false);
                        sent += count;
                        // The relay allows a 2 s burst: send 1 s at once to leave room for jitter, then catch up at 2x.
                        if ((channel is null || sent >= 1000 * VoiceFormat.BytesPerMs) && count == VoiceFormat.PacketBytes)
                            await Task.Delay(VoiceFormat.PacketMs / 2, ct).ConfigureAwait(false);
                    }
                }
            }

            ct.ThrowIfCancellationRequested();
            if (listener.Final.Task.IsCompleted) await listener.Final.Task.ConfigureAwait(false);
            listener.Finishing = true;
            if (channel is not null) await channel.SendTextAsync("""{"type":"finish"}""").ConfigureAwait(false);
            else await SendDoubaoAsync(doubao!, $$"""{"type":"session.close","event_id":"{{listener.EventId()}}"}""").ConfigureAwait(false);
            string text;
            try
            {
                text = await listener.Final.Task.WaitAsync(TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                throw new VoiceException("finalize_timeout");
            }
            normal = true;
            if (frames is not null && string.IsNullOrWhiteSpace(text)) throw new VoiceException("no_speech");
            return text.Trim();
        }
        catch (VoiceException e)
        {
            if (e.Code == "no_speech" && channel is not null) normal = true;
            if (channel is not null && e.Code is "network_error" or "connect_timeout" or "finalize_timeout" or "protocol_error" or "audio_backlog")
                channel.Disconnect(e.Code);
            throw;
        }
        finally
        {
            if (channel is not null)
            {
                channel.Active = null;
                // The relay never confirms a cancel; anything already queued must not be transcribed for this round.
                if (!normal && started && listener?.RemoteEnded != true && channel.State == VoiceConnection.Ready)
                {
                    try { await channel.SendTextAsync("""{"type":"cancel"}""").ConfigureAwait(false); }
                    catch (VoiceException) { /* SendAsync already discarded the connection. */ }
                }
            }
            else if (doubao is not null)
            {
                if (normal)
                {
                    using var close = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    try { await doubao.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, close.Token).ConfigureAwait(false); }
                    catch (Exception e) when (e is OperationCanceledException or WebSocketException) { }
                }
                doubao.Abort();
                doubao.Dispose();
                invoker?.Dispose();
            }
        }
    }

    private static Task SendDoubaoAsync(ClientWebSocket socket, string json) =>
        VoiceSockets.SendAsync(socket, Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text);

    private static async Task ReceiveDoubaoAsync(ClientWebSocket socket, VoiceRound listener)
    {
        var buffer = new ArrayBufferWriter<byte>(4096);
        try
        {
            while (await VoiceSockets.ReadTextAsync(socket, buffer).ConfigureAwait(false) is { } text)
                listener.Receive(VoicePacket.Parse(text));
            listener.Fail("network_error");
        }
        catch (VoiceException e)
        {
            listener.Fail(e.Code);
        }
        catch (Exception e) when (e is WebSocketException or ObjectDisposedException or OperationCanceledException or IOException)
        {
            listener.Fail("network_error");
        }
    }
}
