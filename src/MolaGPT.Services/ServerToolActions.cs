using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using MolaGPT.Core.Auth;
using MolaGPT.Core.Chat;

namespace MolaGPT.Desktop.Services;

public sealed class ServerToolActions(HttpClient http, MolaGptAuthService auth)
{
    private const string BaseUrl = "https://chatgpt.wljay.cn/v2/api/auth/";

    private Task<HttpResponseMessage> PostAsync(string ticket, string action, CancellationToken ct) =>
        PostAsync("tool_retry.php", new { ticket, action }, ct);

    private async Task<HttpResponseMessage> PostAsync(string path, object body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, BaseUrl + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", auth.CurrentJwt ?? throw new InvalidOperationException("请先登录"));
        request.Content = JsonContent.Create(body);
        var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.IsSuccessStatusCode) return response;
        using (response)
        {
            var detail = ChatApiErrorHelper.ExtractErrorMessage(await response.Content.ReadAsStringAsync(ct));
            var message = $"请求失败（{(int)response.StatusCode}）";
            if (!string.IsNullOrWhiteSpace(detail)) message += "：" + detail;
            throw new HttpRequestException(message, inner: null, response.StatusCode);
        }
    }

    public async Task<string> RetryAsync(string ticket, CancellationToken ct)
    {
        using var response = await PostAsync(ticket, "retry", ct);
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
        return body?["html"]?.GetValue<string>() ?? throw new InvalidOperationException("服务端未返回工具结果");
    }

    /// <summary>撤销对话里的一次记忆保存或删除，返回撤销后的卡片。</summary>
    public async Task<string> UndoMemoryAsync(string undoId, string toolCallId, string? toolIcon = null, CancellationToken ct = default)
    {
        using var response = await PostAsync("memory_undo.php", new { undo_id = undoId }, ct);
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
        return UndoneMemoryCard(toolCallId, body!["title"]!.GetValue<string>(), body["detail"]!.GetValue<string>(), toolIcon);
    }

    public static string UndoneMemoryCard(string toolCallId, string title, string detail, string? toolIcon = null)
    {
        var icon = string.IsNullOrWhiteSpace(toolIcon) ? "memory" : toolIcon;
        return "<blockquote class=\"tool-status completed\" data-tool-call=\"" + WebUtility.HtmlEncode(toolCallId)
            + "\" data-tool-name=\"memory\" data-tool-icon=\"" + WebUtility.HtmlEncode(icon)
            + "\" data-tool-live=\"true\"><p>" + WebUtility.HtmlEncode(title)
            + "</p><div class=\"tool-status-meta\">" + WebUtility.HtmlEncode(detail) + "</div></blockquote>";
    }

    public async Task DownloadAsync(string ticket, Stream destination, CancellationToken ct)
    {
        using var response = await PostAsync(ticket, "file", ct);
        await response.Content.CopyToAsync(destination, ct);
    }
}
