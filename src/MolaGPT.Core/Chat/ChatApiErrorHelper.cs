using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace MolaGPT.Core.Chat;

public sealed record ChatRequestError(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("retryable")] bool Retryable = false,
    [property: JsonPropertyName("reauth")] bool Reauth = false,
    [property: JsonPropertyName("retry_after")] int? RetryAfter = null,
    [property: JsonPropertyName("next_action")] string? NextAction = null,
    [property: JsonPropertyName("retry_at")] long? RetryAt = null,
    [property: JsonPropertyName("work_resume_entry_id")] string? WorkResumeEntryId = null)
{
    [JsonPropertyName("raw_details")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RawDetails { get; init; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Details { get; init; }

    [JsonIgnore]
    public bool NeedsSignIn => Reauth || NextAction == "sign_in";

    [JsonIgnore]
    public bool InvalidatesAccountSession => Type == "auth_expired";

    [JsonIgnore]
    public bool IsPausedWork => Type is "work_account_paused" or "work_paused";
}

public sealed class ChatRequestException(ChatRequestError error, string? diagnosticMessage = null)
    : InvalidOperationException(diagnosticMessage ?? error.Message)
{
    public ChatRequestError Error { get; } = error;
    public HttpStatusCode? UnstructuredHttpStatus { get; init; }
}

public static class ChatApiErrorHelper
{
    private static readonly Regex RawErrorSecrets = new(
        """
        \bBearer\s+[A-Za-z0-9._~+/\-]+=*
        | ((?:authorization|x-(?:goog-)?api-key|api[_-]?key|access[_-]?token|refresh[_-]?token|token|password|(?:client[_-]?)?secret)["']?\s*[:=]\s*)
          (?:"(?:\\.|[^"\\])*"?|'[^'\r\n]*'?|Bearer\s+[A-Za-z0-9._~+/\-]+=*|[^&\s,;}]+)
        | \b(?:sk|sess)-[A-Za-z0-9_-]{12,}\b
        | \beyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\b
        """, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.IgnorePatternWhitespace | RegexOptions.NonBacktracking);

    internal static ChatRequestError WithRawDetails(ChatRequestError error, string? body, int status = 0,
        string? requestId = null, string? credential = null)
    {
        var details = new StringBuilder();
        if (status > 0) details.Append("HTTP ").Append(status).AppendLine();
        if (!string.IsNullOrWhiteSpace(requestId)) details.Append("Request ID: ").AppendLine(requestId);
        if (!string.IsNullOrWhiteSpace(body)) details.Append(body.Trim());
        var text = details.ToString().TrimEnd();
        if (text.Length == 0) return error;

        if (!string.IsNullOrEmpty(credential))
            text = text.Replace(credential, "[redacted]", StringComparison.Ordinal);
        text = RawErrorSecrets.Replace(text, match =>
            match.Groups[1].Success ? match.Groups[1].Value + "\"[redacted]\"" : "[redacted]");
        const int maxLength = 16 * 1024;
        return error with { RawDetails = text.Length <= maxLength ? text : text[..maxLength] + "\n…" };
    }

    public static async Task EnsureSuccessAsync(
        HttpResponseMessage response,
        string context,
        CancellationToken ct,
        bool accountRequest = false,
        bool captureRawHttpError = false)
    {
        if (response.IsSuccessStatusCode) return;

        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var status = (int)response.StatusCode;
        var requestId = response.Headers.TryGetValues("x-request-id", out var ids) ? ids.FirstOrDefault()
            : response.Headers.TryGetValues("cf-ray", out var rays) ? rays.FirstOrDefault() : null;
        var credential = response.RequestMessage?.Headers.Authorization?.Parameter;
        if ((ReadHttpError(body, status, accountRequest)
            ?? (accountRequest && status == 401 ? AccountAuthExpired() : null)) is { } error)
            throw new ChatRequestException(WithRawDetails(error, body, status, requestId, credential));
        // 服务端 nginx 的长连接并发上限触发时回的是一页 HTML，剥完标签只剩「429 Too Many Requests nginx」
        var busy = status == 429 && body.TrimStart().StartsWith('<');
        var reason = response.ReasonPhrase;
        var label = string.IsNullOrWhiteSpace(reason) ? status.ToString() : $"{status} {reason}";
        var diagnostic = busy ? $"{context}失败：当前使用人数较多，请稍后再试。"
            : $"{context}失败：HTTP {label}";

        if (!captureRawHttpError)
        {
            var message = busy ? string.Empty : ExtractErrorMessage(body);
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(message) ? diagnostic : $"{diagnostic}，{message}");
        }
        var fallback = status switch
        {
            402 => new ChatRequestError("model_entitlement", "当前模型不可用或余额不足。", NextAction: "switch_model"),
            429 => new ChatRequestError("rate_limited", "当前使用人数较多，请稍后再试。", Retryable: true),
            _ => new ChatRequestError("server_error", "请求暂时无法完成，请稍后重试。", Retryable: true)
        };
        throw new ChatRequestException(WithRawDetails(fallback, body, status, requestId, credential), diagnostic)
        {
            UnstructuredHttpStatus = response.StatusCode
        };
    }

    public static async Task<ChatRequestError?> ReadAccountHttpErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var status = (int)response.StatusCode;
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var error = ReadHttpError(body, status, accountRequest: true)
            ?? (status == 401 ? AccountAuthExpired() : null);
        return error is null ? null : WithRawDetails(error, body, status,
            credential: response.RequestMessage?.Headers.Authorization?.Parameter);
    }

    internal static ChatRequestError ReadProviderHttpError(string body, int status) =>
        ReadHttpError(body, status) ?? ReadProviderError(ExtractErrorMessage(body), status);

    private static ChatRequestError? ReadHttpError(string body, int status, bool accountRequest = false)
    {
        if (!body.TrimStart().StartsWith('{')) return null;
        try
        {
            using var json = JsonDocument.Parse(body);
            return ReadBusinessError(json.RootElement, httpStatus: status, accountRequest: accountRequest);
        }
        catch (JsonException) { return null; }
    }

    private static ChatRequestError AccountAuthExpired() =>
        new("auth_expired", "登录状态已失效，请重新登录。", Reauth: true, NextAction: "sign_in");

    public const string LegacySharedQuotaNotice = "该供应商共享额度已用完，请稍后再试。";

    public static ChatRequestError? ReadLegacySharedQuota(string? text) =>
        string.Equals(text?.Trim(), LegacySharedQuotaNotice, StringComparison.Ordinal)
            ? new ChatRequestError("shared_quota_exhausted", LegacySharedQuotaNotice, NextAction: "switch_model")
            : null;

    public static string WithoutSharedQuotaTail(string text, ChatRequestError? error)
    {
        if (error?.Type != "shared_quota_exhausted") return text;
        var trimmed = text.TrimEnd();
        return trimmed.EndsWith(LegacySharedQuotaNotice, StringComparison.Ordinal)
            ? trimmed[..^LegacySharedQuotaNotice.Length].TrimEnd() : text;
    }

    public static ChatRequestError ReadProviderError(string? message, int httpStatus = 0, string? code = null)
    {
        var probe = $"{code} {message}";
        if (probe.Contains("共享额度已用完", StringComparison.Ordinal))
            return ReadLegacySharedQuota(LegacySharedQuotaNotice)!;
        if (new[] { "insufficient_quota", "quota_exceeded", "quota exceeded", "billing_hard_limit",
                "insufficient balance", "额度不足", "配额已用完", "余额不足" }
            .Any(s => probe.Contains(s, StringComparison.OrdinalIgnoreCase)))
            return new ChatRequestError("upstream_quota_exhausted",
                "当前模型的服务额度不足，请切换模型或稍后重试。", NextAction: "switch_model");
        if (httpStatus == 429 || new[] { "rate_limit_exceeded", "rate limit exceeded", "too many requests", "resource_exhausted" }
            .Any(s => probe.Contains(s, StringComparison.OrdinalIgnoreCase)))
            return new ChatRequestError("rate_limited", "当前模型请求较多，请稍后重试。", Retryable: true);
        if (httpStatus is 400 or 422)
            return new ChatRequestError("invalid_request", $"模型请求参数无效（HTTP {httpStatus}）。");
        return new ChatRequestError("upstream_unavailable", "模型暂时无法响应，请稍后重试。", Retryable: true);
    }

    public static ChatRequestError? ReadBusinessError(JsonElement root, string? eventName = null, int httpStatus = 0,
        bool accountRequest = false)
    {
        var namedError = IsErrorEvent(eventName);
        if (root.ValueKind != JsonValueKind.Object)
            return namedError ? ReadProviderError(root.ValueKind == JsonValueKind.String ? root.GetString() : null, httpStatus) : null;

        if (root.TryGetProperty("mola_error", out var explicitError) && ReadTypedError(explicitError) is { } typed)
            return typed;

        var hasError = root.TryGetProperty("error", out var node)
            && node.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined or JsonValueKind.False);
        if (hasError && node.ValueKind == JsonValueKind.Object && node.TryGetProperty("retryable", out _)
            && ReadTypedError(node) is { } business)
            return business;

        if (accountRequest && httpStatus == 401) return AccountAuthExpired();
        var conflict = node.ValueKind == JsonValueKind.String ? node.GetString() : ReadString(node, "code");
        if (httpStatus == 409 && conflict is "request_already_accepted" or "idempotency_conflict")
            return new ChatRequestError(conflict, ReadString(root, "message") ?? ReadString(node, "message")
                ?? "请求已经接收，请读取原有结果。");

        var failed = namedError || ReadString(root, "type") is "error" or "response.failed"
            || (ReadString(root, "object") == "response" && ReadString(root, "status") == "failed");
        if (!failed && root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array
            && choices.GetArrayLength() > 0)
            failed = ReadString(choices[0], "finish_reason") == "error";

        if (!hasError && !failed) return null;
        if (!hasError)
        {
            node = root;
            if (root.TryGetProperty("response", out var response) && response.ValueKind == JsonValueKind.Object
                && response.TryGetProperty("error", out var nested) && nested.ValueKind is not JsonValueKind.Null)
                node = nested;
        }
        var message = node.ValueKind == JsonValueKind.String ? node.GetString() : ReadString(node, "message");
        var code = ReadString(node, "code") ?? ReadString(node, "type") ?? ReadString(node, "status");
        if (httpStatus == 0 && node.ValueKind == JsonValueKind.Object && node.TryGetProperty("code", out var numeric)
            && numeric.ValueKind == JsonValueKind.Number && numeric.TryGetInt32(out var status))
            httpStatus = status;
        return ReadProviderError(message, httpStatus, code);
    }

    private static ChatRequestError? ReadTypedError(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object || string.IsNullOrWhiteSpace(ReadString(value, "message"))
            || string.IsNullOrWhiteSpace(ReadString(value, "type")))
            return null;
        ChatRequestError? error;
        try { error = value.Deserialize<ChatRequestError>(); }
        catch (JsonException) { return null; }
        return error is { RetryAt: null, RetryAfter: > 0 }
            ? error with { RetryAt = DateTimeOffset.UtcNow.AddSeconds(error.RetryAfter.Value).ToUnixTimeMilliseconds() }
            : error;
    }

    public static bool TryExtractStreamingError(JsonElement root, out string message)
    {
        message = string.Empty;

        if (TryReadErrorNode(root, out message))
            return true;

        if (string.Equals(ReadString(root, "type"), "error", StringComparison.OrdinalIgnoreCase))
        {
            message = ReadString(root, "message") ?? root.ToString();
            return true;
        }

        return false;
    }

    public static string ExtractErrorMessage(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return string.Empty;

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (TryReadErrorNode(doc.RootElement, out var message))
                return message;
            return ReadString(doc.RootElement, "message")
                   ?? ReadString(doc.RootElement, "detail")
                   ?? TrimForDisplay(body);
        }
        catch (JsonException)
        {
            return TrimForDisplay(StripHtml(body));
        }
    }

    private static bool IsErrorEvent(string? name) => name is "error" or "mola_error" or "response.failed";

    internal static JsonElement ReadStreamObject(JsonElement root, string? eventName)
    {
        if (IsErrorEvent(eventName) && ReadBusinessError(root, eventName) is { } error)
            throw new ChatRequestException(error);
        return root.ValueKind == JsonValueKind.Object ? root : throw new JsonException("Expected an SSE object.");
    }

    private static bool TryReadErrorNode(JsonElement root, out string message)
    {
        message = string.Empty;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("error", out var error)
            || error.ValueKind is JsonValueKind.Null or JsonValueKind.False)
            return false;

        if (error.ValueKind == JsonValueKind.String)
        {
            message = error.GetString() ?? string.Empty;
            return !string.IsNullOrWhiteSpace(message);
        }

        if (error.ValueKind == JsonValueKind.Object)
        {
            message = ReadString(error, "message")
                      ?? ReadString(error, "error")
                      ?? ReadString(error, "type")
                      ?? error.ToString();
            return !string.IsNullOrWhiteSpace(message);
        }

        message = error.ToString();
        return !string.IsNullOrWhiteSpace(message);
    }

    private static string? ReadString(JsonElement root, string propertyName)
    {
        return root.ValueKind == JsonValueKind.Object && root.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static string StripHtml(string text)
    {
        if (!text.Contains('<', StringComparison.Ordinal)) return text;

        var output = new StringBuilder(text.Length);
        var insideTag = false;
        foreach (var ch in text)
        {
            if (ch == '<')
            {
                insideTag = true;
                continue;
            }
            if (ch == '>')
            {
                insideTag = false;
                continue;
            }
            if (!insideTag) output.Append(ch);
        }
        return WebUtility.HtmlDecode(output.ToString());
    }

    private static string TrimForDisplay(string text)
    {
        var normalized = text
            .Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal)
            .Trim();
        return normalized.Length <= 800 ? normalized : normalized[..800] + "...";
    }
}
