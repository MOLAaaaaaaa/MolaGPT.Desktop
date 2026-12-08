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

public sealed record SlidesSaveResult(int Revision, JsonObject? Deck);
public sealed record SlidesAccess(bool CanCreate, bool CanImport, bool CanUseStyles,
    string? PreferredModel, IReadOnlySet<string> Models, long MaxImportBytes);
public sealed record SlidesLibraryItem(string Id, string Title, int Revision, int? SlideCount,
    string? ConversationId, bool ConversationDeleted, long? UpdatedAt = null);
public sealed record SlidesStyle(
    string Id,
    string Name,
    bool Builtin,
    string? Description = null,
    string? Category = null,
    IReadOnlyList<string>? Colors = null,
    string? ThumbnailUrl = null,
    string? SourceName = null,
    int? SourcePages = null,
    string? Status = null,
    int Revision = 0,
    long? UpdatedAt = null);

public sealed class SlidesEditorService(HttpClient http, MolaGptAuthService auth)
{
    public SlidesCore Core { get; } = new();

    public async Task<SlidesAccess> GetAccessAsync(CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Endpoint + "?action=status");
        var result = await ReadObjectAsync(request, ct);
        var models = (result["creation_models"] as JsonArray ?? []).Select(node => (string?)node)
            .OfType<string>().ToHashSet(StringComparer.Ordinal);
        return new((bool?)result["enabled"] == true && (bool?)result["can_edit"] == true
            && (bool?)result["skill_enabled"] == true,
            (bool?)result["import_enabled"] == true, (bool?)result["styles_enabled"] == true,
            (string?)result["preferred_creation_model"], models, (long?)result["max_import_bytes"] ?? 0);
    }

    public async Task<IReadOnlyList<SlidesLibraryItem>> ListAsync(CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Endpoint + "?action=list");
        var result = await ReadObjectAsync(request, ct);
        return result["items"]!.AsArray().OfType<JsonObject>()
            .Where(item => IsPresentationId((string?)item["id"]))
            .Select(item => new SlidesLibraryItem(
                (string)item["id"]!,
                (string?)item["title"] is { Length: > 0 } title ? title : "演示文稿",
                (int)item["revision"]!,
                (int?)item["slide_count"],
                (string?)item["conversation_id"],
                (bool?)item["conversation_deleted"] == true,
                (long?)item["updated_at"])).ToArray();
    }

    public async Task<IReadOnlyList<SlidesStyle>> GetStylesAsync(CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Endpoint + "?action=styles");
        var result = await ReadObjectAsync(request, ct);
        return result["items"]!.AsArray().OfType<JsonObject>().Select(item =>
        {
            var colors = (item["colors"] as JsonArray ?? [])
                .Select(node => (string?)node)
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Cast<string>()
                .Take(6)
                .ToArray();
            return new SlidesStyle(
                (string)item["id"]!,
                (string)item["name"]!,
                (bool?)item["builtin"] == true,
                (string?)item["description"],
                (string?)item["design_category"],
                colors,
                (string?)item["thumbnail_url"],
                (string?)item["source_name"],
                (int?)item["source_pages"],
                (string?)item["status"],
                (int?)item["revision"] ?? 0,
                (long?)item["updated_at"]);
        }).ToArray();
    }

    public async Task<byte[]?> ReadStyleThumbnailAsync(SlidesStyle style, CancellationToken ct)
    {
        var key = style.Builtin
            ? $"builtin:{style.Id}:{style.Revision}"
            : $"user:{Account ?? ""}:{style.Id}:{style.Revision}";
        if (_styleThumbnails.TryGetValue(key, out var cached)) return cached;

        byte[]? bytes = null;
        if (style.Builtin && style.ThumbnailUrl is { Length: > 0 } rel
            && rel.StartsWith("/v2/slides/presets/", StringComparison.Ordinal))
        {
            try
            {
                using var response = await http.GetAsync(EditorOrigin + rel, HttpCompletionOption.ResponseHeadersRead, ct);
                if (response.IsSuccessStatusCode)
                    bytes = await response.Content.ReadAsByteArrayAsync(ct);
            }
            catch (HttpRequestException) { }
        }

        if (bytes is not { Length: > 0 } && !string.IsNullOrEmpty(auth.CurrentJwt))
        {
            await _styleThumbGate.WaitAsync(ct);
            try
            {
                if (_styleThumbnails.TryGetValue(key, out cached)) return cached;
                var url = style.Builtin
                    ? $"{Endpoint}?action=style_sample&id={Uri.EscapeDataString(style.Id)}&slide=cover&width=480"
                    : $"{Endpoint}?action=style_page&id={Uri.EscapeDataString(style.Id)}&page=1&width=480";
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                using var response = await SendAsync(request, ct);
                bytes = await response.Content.ReadAsByteArrayAsync(ct);
            }
            finally { _styleThumbGate.Release(); }
        }

        if (bytes is { Length: > 0 }) _styleThumbnails[key] = bytes;
        return bytes;
    }

    public void InvalidateStyleThumbnail(string id)
    {
        foreach (var key in _styleThumbnails.Keys)
        {
            if (key.Contains($":{id}:", StringComparison.Ordinal))
                _styleThumbnails.TryRemove(key, out _);
        }
    }

    public async Task RenameStyleAsync(string id, string name, CancellationToken ct)
    {
        var account = Account;
        using var get = new HttpRequestMessage(HttpMethod.Get, $"{Endpoint}?action=style&id={Uri.EscapeDataString(id)}");
        var current = await ReadObjectAsync(get, ct);
        if (account != Account) throw new OperationCanceledException("登录账户已更改");
        if ((bool?)current["can_edit"] != true || (string?)current["style"]?["status"] != "ready")
            throw new InvalidOperationException("请先在网页端确认设计风格，再修改名称");
        var profile = current["profile"]!.AsObject();
        profile["name"] = name;
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint)
        {
            Content = JsonContent.Create(new { action = "style_save", id, base_revision = (int)current["revision"]!, profile })
        };
        _ = await ReadObjectAsync(request, ct);
    }

    public async Task DeleteStyleAsync(string id, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint)
        {
            Content = JsonContent.Create(new { action = "style_delete", id })
        };
        _ = await ReadObjectAsync(request, ct);
        InvalidateStyleThumbnail(id);
    }

    public async Task<JsonObject> ImportAsync(Stream stream, string name, bool asStyle, CancellationToken ct)
    {
        using var body = new MultipartFormDataContent();
        body.Add(new StringContent("import"), "action");
        body.Add(new StringContent(asStyle ? "style" : "presentation"), "as");
        var file = new StreamContent(stream);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/vnd.openxmlformats-officedocument.presentationml.presentation");
        body.Add(file, "file", name);
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint) { Content = body };
        return await ReadObjectAsync(request, ct);
    }

    private const string Endpoint = "https://chatgpt.wljay.cn/v2/api/auth/slides.php";
    private const string EditorOrigin = "https://chatgpt.wljay.cn";
    public string? Account => auth.CurrentUsername;
    private const string StreamRunsEndpoint = EditorOrigin + "/v2/api/auth/stream_runs.php";
    private static readonly Regex IdPattern = new(@"\Ap_[0-9a-f]{16}\z", RegexOptions.CultureInvariant);
    private static readonly Regex PageCountPattern = new(@"\A(?<count>\d+)\s*页\z", RegexOptions.CultureInvariant);

    private readonly ConcurrentDictionary<string, SlidesPresentationSummary> _summaries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _aiRevisions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte[]> _styleThumbnails = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _styleThumbGate = new(2, 2);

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

    public async Task<byte[]> ReadPreviewAsync(string id, string slideId, int revision, CancellationToken ct)
    {
        ValidateId(id);
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"{Endpoint}?action=thumbnail&id={id}&slide={Uri.EscapeDataString(slideId)}&revision={revision}");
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

    public async Task<SlidesSaveResult> SaveAsync(string id, int revision, JsonArray ops, CancellationToken ct)
    {
        ValidateId(id);
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint)
        {
            Content = JsonContent.Create(new { action = "save", id, base_revision = revision, ops })
        };
        var result = await ReadObjectAsync(request, ct);
        return new((int)result["revision"]!, result["deck"] as JsonObject);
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
