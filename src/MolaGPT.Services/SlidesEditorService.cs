using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MolaGPT.Core.Auth;
using MolaGPT.Core.Chat;

namespace MolaGPT.Desktop.Services;

public sealed record SlidesPresentationSummary(
    string Id,
    string? Title = null,
    int? SlideCount = null,
    int? Revision = null);

/// <summary>The cloud already holds a newer version than the save was based on.</summary>
public sealed class SlidesRevisionConflictException(string message) : Exception(message);

public sealed class SlidesEditorService(HttpClient http, MolaGptAuthService auth)
{
    public SlidesCore Core { get; } = new();

    private const string Endpoint = "https://chatgpt.wljay.cn/v2/api/auth/slides.php";
    private const string EditorOrigin = "https://chatgpt.wljay.cn";
    public string? Account => auth.CurrentUsername;
    private const string StreamRunsEndpoint = EditorOrigin + "/v2/api/auth/stream_runs.php";
    private static readonly Regex IdPattern = new(@"\Ap_[0-9a-f]{16}\z", RegexOptions.CultureInvariant);
    private static readonly Regex PageCountPattern = new(@"\A(?<count>\d+)\s*页\z", RegexOptions.CultureInvariant);

    private readonly ConcurrentDictionary<string, SlidesPresentationSummary> _summaries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _aiRevisions = new(StringComparer.Ordinal);

    public event EventHandler<SlidesPresentationSummary>? SummaryUpdated;
    public event EventHandler<(string Id, int Revision)>? AiUpdated;

    public static bool IsPresentationId(string? id) => id is not null && IdPattern.IsMatch(id);

    public static (string? Title, int? SlideCount) ParseToolMetadata(string? metadata)
    {
        if (string.IsNullOrWhiteSpace(metadata)) return (null, null);
        var trimmed = metadata.Trim();
        var separator = trimmed.LastIndexOf(" · ", StringComparison.Ordinal);
        if (separator > 0)
        {
            var tail = trimmed[(separator + 3)..].Trim();
            var match = PageCountPattern.Match(tail);
            if (match.Success && int.TryParse(match.Groups["count"].Value, CultureInfo.InvariantCulture, out var count) && count > 0)
            {
                var head = trimmed[..separator].Trim();
                return (head.Length > 0 ? head : null, count);
            }
        }
        var onlyCount = PageCountPattern.Match(trimmed);
        if (onlyCount.Success && int.TryParse(onlyCount.Groups["count"].Value, CultureInfo.InvariantCulture, out var pages) && pages > 0)
            return (null, pages);
        return (trimmed, null);
    }

    public static string SanitizeFileName(string? title)
    {
        var value = string.IsNullOrWhiteSpace(title) ? "演示文稿" : title.Trim();
        if (value.Length > 80) value = value[..80];
        var invalid = Path.GetInvalidFileNameChars();
        value = string.Concat(value.Select(c => char.IsControl(c) || invalid.Contains(c) ? '_' : c))
            .Trim()
            .TrimEnd('.', ' ');
        return value.Length == 0 ? "演示文稿" : value;
    }

    public bool TryGetSummary(string id, out SlidesPresentationSummary summary) =>
        _summaries.TryGetValue(id, out summary!);

    public void PublishSummary(SlidesPresentationSummary incoming)
    {
        if (!IsPresentationId(incoming.Id)) return;
        SlidesPresentationSummary? published = null;
        _summaries.AddOrUpdate(
            incoming.Id,
            _ =>
            {
                published = incoming;
                return incoming;
            },
            (_, current) =>
            {
                var nextRevision = incoming.Revision is > 0 && (current.Revision is null || incoming.Revision >= current.Revision)
                    ? incoming.Revision
                    : current.Revision;
                var preferIncomingDetails = incoming.Revision is null || current.Revision is null || incoming.Revision >= current.Revision;
                var nextTitle = preferIncomingDetails && !string.IsNullOrWhiteSpace(incoming.Title)
                    ? incoming.Title!.Trim()
                    : current.Title ?? incoming.Title?.Trim();
                var nextSlides = preferIncomingDetails && incoming.SlideCount is > 0
                    ? incoming.SlideCount
                    : current.SlideCount ?? incoming.SlideCount;
                var merged = new SlidesPresentationSummary(incoming.Id, nextTitle, nextSlides, nextRevision);
                if (merged == current) return current;
                published = merged;
                return merged;
            });
        if (published is not null) SummaryUpdated?.Invoke(this, published);
    }

    public void NotifyAiUpdated(string id, int revision)
    {
        if (!IsPresentationId(id) || revision <= 0) return;
        var changed = false;
        _aiRevisions.AddOrUpdate(
            id,
            _ =>
            {
                changed = true;
                return revision;
            },
            (_, current) =>
            {
                if (revision <= current) return current;
                changed = true;
                return revision;
            });
        if (changed) AiUpdated?.Invoke(this, (id, revision));
    }

    public async Task<JsonObject> GetAsync(string id, CancellationToken ct, int? revision = null)
    {
        ValidateId(id);
        var query = Endpoint + "?action=get&id=" + id + (revision.HasValue ? "&revision=" + revision.Value : "");
        using var request = new HttpRequestMessage(HttpMethod.Get, query);
        return await ReadObjectAsync(request, ct);
    }

    public async Task<JsonArray> GetVersionsAsync(string id, CancellationToken ct)
    {
        ValidateId(id);
        using var request = new HttpRequestMessage(HttpMethod.Get, Endpoint + "?action=revisions&id=" + id);
        return (await ReadObjectAsync(request, ct))["items"]!.AsArray();
    }

    public async Task<byte[]> ReadAssetAsync(string id, string hash, int revision, CancellationToken ct)
    {
        ValidateId(id);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{Endpoint}?action=asset&id={id}&sha={Uri.EscapeDataString(hash)}&revision={revision}");
        using var response = await SendAsync(request, ct);
        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    public async Task<JsonObject> UploadAsync(string id, byte[] image, string mime, CancellationToken ct)
    {
        ValidateId(id);
        using var body = new MultipartFormDataContent();
        body.Add(new StringContent("upload_image"), "action");
        body.Add(new StringContent(id), "id");
        var part = new ByteArrayContent(image);
        part.Headers.ContentType = new MediaTypeHeaderValue(mime);
        body.Add(part, "file", mime == "image/jpeg" ? "image.jpg" : "image.png");
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint) { Content = body };
        return (await ReadObjectAsync(request, ct))["asset"]!.AsObject();
    }

    public async Task<int> SaveAsync(string id, int revision, JsonArray ops, CancellationToken ct)
    {
        ValidateId(id);
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint)
        {
            Content = JsonContent.Create(new { action = "save", id, base_revision = revision, ops })
        };
        return (int)(await ReadObjectAsync(request, ct))["revision"]!;
    }

    /// <summary>Saves the given version again as the newest one.</summary>
    public async Task<int> RestoreAsync(string id, int revision, CancellationToken ct)
    {
        ValidateId(id);
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint)
        {
            Content = JsonContent.Create(new { action = "restore", id, revision })
        };
        return (int)(await ReadObjectAsync(request, ct))["revision"]!;
    }

    private async Task<JsonObject> ReadObjectAsync(HttpRequestMessage request, CancellationToken ct)
    {
        using var response = await SendAsync(request, ct);
        return (await response.Content.ReadFromJsonAsync<JsonObject>(cancellationToken: ct))
            ?? throw new InvalidDataException("服务器没有返回文稿数据");
    }

    public async Task<JsonObject> QueryStreamRunsAsync(JsonObject payload, CancellationToken ct)
    {
        var jwt = auth.CurrentJwt ?? throw new InvalidOperationException("请先登录 MolaGPT");
        using var request = new HttpRequestMessage(HttpMethod.Post, StreamRunsEndpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        request.Content = JsonContent.Create(payload);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        JsonNode? body = null;
        if (!string.IsNullOrWhiteSpace(text))
        {
            try { body = JsonNode.Parse(text); } catch { }
        }
        var result = new JsonObject
        {
            ["status"] = (int)response.StatusCode,
            ["body"] = body,
        };
        if (!response.IsSuccessStatusCode)
            result["message"] = ChatApiErrorHelper.ExtractErrorMessage(text) ?? $"无法获取对话状态（{(int)response.StatusCode}）";
        return result;
    }

    public async Task<HttpResponseMessage> OpenDownloadAsync(string id, int? revision, CancellationToken ct)
    {
        ValidateId(id);
        var url = Endpoint + "?action=download&id=" + id;
        if (revision is > 0) url += "&revision=" + revision.Value.ToString(CultureInfo.InvariantCulture);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        return await SendAsync(request, ct);
    }

    public async Task DownloadToStreamAsync(
        string id,
        int? revision,
        Stream destination,
        IProgress<double?>? progress,
        CancellationToken ct)
    {
        using var response = await OpenDownloadAsync(id, revision, ct);
        var total = response.Content.Headers.ContentLength;
        if (destination.CanSeek) destination.SetLength(0);
        await using var source = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[65536];
        long written = 0;
        var lastReport = Environment.TickCount64;
        progress?.Report(total is > 0 ? 0d : null);
        while (true)
        {
            var read = await source.ReadAsync(buffer, ct);
            if (read == 0) break;
            await destination.WriteAsync(buffer.AsMemory(0, read), ct);
            written += read;
            if (total is > 0 && progress is not null)
            {
                var now = Environment.TickCount64;
                if (now - lastReport >= 120 || written >= total.Value)
                {
                    lastReport = now;
                    progress.Report(Math.Clamp((double)written / total.Value, 0d, 1d));
                }
            }
        }
        await destination.FlushAsync(ct);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",
            auth.CurrentJwt ?? throw new InvalidOperationException("请先登录 MolaGPT"));
        var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.IsSuccessStatusCode) return response;
        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(ct);
            var detail = ChatApiErrorHelper.ExtractErrorMessage(text);
            if (response.StatusCode == HttpStatusCode.Conflict && text.Contains("\"revision_conflict\"", StringComparison.Ordinal))
                throw new SlidesRevisionConflictException(detail ?? "演示文稿已在其他位置更新");
            throw new HttpRequestException(detail ?? $"演示文稿请求失败（{(int)response.StatusCode}）", null, response.StatusCode);
        }
    }

    private static void ValidateId(string id)
    {
        if (!IsPresentationId(id)) throw new ArgumentException("无效的演示文稿", nameof(id));
    }
}
