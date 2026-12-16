using System.Globalization;
using System.Text.Json.Nodes;
using MolaGPT.Core.Chat.Providers;

namespace MolaGPT.Core.Voice;

/// <summary>Carries only a stable code: upstream payloads never reach logs or the UI.</summary>
public sealed class VoiceException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

public static class VoiceText
{
    public const string OfficialPrivacy = "录音将使用北京火山引擎科技有限公司提供的服务进行识别。MolaGPT 不会以任何形式储存录音。";
    public const string CustomPrivacy = "录音直接发送到火山引擎进行识别，不经过 MolaGPT。";

    public static string Error(string? code) => code switch
    {
        "not_configured" => "未配置语音输入",
        "auth_expired" => "登录已失效，请重新登录",
        "not_eligible" => "仅向支持者开放",
        "disabled" => "官方语音暂未开放",
        "quota_exceeded" => "本月时长已用完",
        "upstream_balance" => "语音服务余额不足",
        "invalid_key" => "API Key 无效",
        "service_not_enabled" => "该项目未开通“流式语音识别 2.0”权限",
        "busy" or "rate_limited" => "语音服务繁忙",
        "connect_timeout" or "ticket_timeout" => "语音连接超时",
        "audio_backlog" => "网络较慢，录音已停止",
        "finalize_timeout" => "识别超时",
        "network_error" => "语音连接已中断",
        "no_speech" => "未检测到语音",
        "recording_error" => "麦克风不可用",
        "permission_denied" => "未获得麦克风权限",
        "storage_error" => "安全存储不可用",
        _ => "语音识别失败",
    };

    /// <summary>Official allowance line shared by settings and the first-use dialog.</summary>
    public static string Allowance(bool loggedIn, MolaGptVoiceStatus? voice, bool withReset = true)
    {
        if (!loggedIn) return "请先登录";
        if (voice is null) return "正在获取额度";
        var reset = withReset && voice.ResetAt is { } at
            ? " · " + DateTimeOffset.FromUnixTimeSeconds(at).ToOffset(TimeSpan.FromHours(8))
                .ToString("M 月 d 日", CultureInfo.InvariantCulture) + "重置"
            : "";
        if (!voice.Available) return Error(voice.Reason) + (voice.Reason == "quota_exceeded" ? reset : "");
        if (voice.RemainingMs is not { } remaining) return "支持者权益";
        var minutes = remaining / 60_000;
        return (minutes > 0 ? $"本月剩余 {minutes} 分钟" : "本月剩余不足 1 分钟") + reset;
    }
}

public static class VoiceLinks
{
    public const string VolcPrivacy = "https://www.volcengine.com/docs/6256/64902";
    public const string VolcTerms = "https://www.volcengine.com/docs/6256/64903";
    public const string Console = "https://console.volcengine.com/speech";
    public const string ApiKeys = "https://console.volcengine.com/speech/new/setting/apikeys?projectName=default";
}

internal abstract record VoiceEvent
{
    public sealed record Ready : VoiceEvent;
    public sealed record Partial(string Text) : VoiceEvent;
    public sealed record Final(string Text) : VoiceEvent;
}

internal static class VoicePacket
{
    public static JsonObject Parse(string raw)
    {
        try
        {
            return JsonNode.Parse(raw) as JsonObject ?? throw new VoiceException("protocol_error");
        }
        catch (System.Text.Json.JsonException)
        {
            throw new VoiceException("protocol_error");
        }
    }

    public static string? Field(this JsonObject packet, string name) =>
        packet[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    public static int? Int(this JsonObject packet, string name) =>
        packet[name] is JsonValue value && value.TryGetValue<int>(out var number) ? number : null;

    public static VoiceEvent Relay(JsonObject packet, string round) => packet.Field("type") switch
    {
        "ready" when packet.Field("session_id") == round => new VoiceEvent.Ready(),
        "partial" => new VoiceEvent.Partial(packet.Field("text") ?? throw new VoiceException("protocol_error")),
        "final" when packet.Int("audio_ms") is not null =>
            new VoiceEvent.Final(packet.Field("text") ?? throw new VoiceException("protocol_error")),
        "error" => throw new VoiceException(packet.Field("code") ?? "protocol_error"),
        _ => throw new VoiceException("protocol_error"),
    };
}

/// <summary>Each item's partial is a whole-sentence snapshot; the final text follows the committed predecessor links.</summary>
internal sealed class DoubaoTranscript
{
    private sealed class Item
    {
        public string? Previous;
        public bool Linked;
        public string Text = "";
        public bool Complete;
    }

    private readonly Dictionary<string, Item> _items = new();
    private readonly List<string> _order = new();
    private readonly HashSet<string> _events = new();

    public VoiceEvent? Accept(JsonObject packet)
    {
        if (packet.Field("event_id") is { } eventId && !_events.Add(eventId)) return null;
        var type = packet.Field("type");
        switch (type)
        {
            case "session.created":
                return new VoiceEvent.Ready();
            case "session.closed":
                return new VoiceEvent.Final(Render(final: true));
            case "input_audio_buffer.committed" or "conversation.item.added" or "conversation.item.done":
            {
                var id = packet.Field("item_id") ?? (packet["item"] as JsonObject)?.Field("id")
                    ?? throw new VoiceException("protocol_error");
                var item = Get(id);
                if (packet.ContainsKey("previous_item_id"))
                {
                    var previous = packet.Field("previous_item_id");
                    if (item.Linked && item.Previous != previous) throw new VoiceException("protocol_error");
                    item.Previous = previous;
                    item.Linked = true;
                }
                return null;
            }
            case "conversation.item.input_audio_transcription.partial"
                or "conversation.item.input_audio_transcription.completed":
            {
                var item = Get(packet.Field("item_id") ?? throw new VoiceException("protocol_error"));
                if (item.Complete) return null;
                item.Complete = type.EndsWith(".completed", StringComparison.Ordinal);
                item.Text = packet.Field(item.Complete ? "transcript" : "partial_transcript")
                    ?? throw new VoiceException("protocol_error");
                return new VoiceEvent.Partial(Render(final: false));
            }
            case "session.failed" or "error":
            {
                var error = packet["error"] as JsonObject;
                // This client never commits, so any rejected append leaves the transcript incomplete.
                throw new VoiceException(error?.Field("code") switch
                {
                    "empty_audio" => "no_speech",
                    "audio_input_timeout" => "network_error",
                    "server_overloaded" or "input_audio_buffer_commit_capacity" => "busy",
                    "insufficient_balance" or "insufficient_quota" => "upstream_balance",
                    _ => error?.Field("type") switch
                    {
                        "authentication_error" => "invalid_key",
                        "authorization_error" => "service_not_enabled",
                        "rate_limit_error" => "rate_limited",
                        _ => "protocol_error",
                    },
                });
            }
            case null:
                throw new VoiceException("protocol_error");
            default:
                return null;
        }
    }

    private Item Get(string id)
    {
        if (_items.TryGetValue(id, out var item)) return item;
        _order.Add(id);
        return _items[id] = new Item();
    }

    private string Render(bool final)
    {
        var remaining = new List<string>(_order);
        var result = new System.Text.StringBuilder();
        string? previous = null;
        while (remaining.Count > 0)
        {
            var next = remaining.FirstOrDefault(id => _items[id].Linked && _items[id].Previous == previous);
            if (next is null)
            {
                // While recording, the next sentence's partial can arrive before its commit.
                if (final) throw new VoiceException("protocol_error");
                foreach (var id in remaining) result.Append(_items[id].Text);
                break;
            }
            if (final && !_items[next].Complete) throw new VoiceException("protocol_error");
            result.Append(_items[next].Text);
            previous = next;
            remaining.Remove(next);
        }
        return result.ToString();
    }
}
