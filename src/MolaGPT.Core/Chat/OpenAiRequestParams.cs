using System.Text.Json;
using MolaGPT.Core.Auth;
using MolaGPT.Core.Models;

namespace MolaGPT.Core.Chat;

internal static class OpenAiRequestParams
{
    public static bool IsMistralChatEndpoint(string? endpoint) =>
        Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps && uri.Host == "api.mistral.ai" && uri.IsDefaultPort
        && uri.AbsolutePath is "/v1/chat/completions" or "/v1/chat/completions/";

    public static string? OfficialPath(string? endpoint)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps || uri.Host != "api.openai.com" || !uri.IsDefaultPort)
            return null;

        return uri.AbsolutePath switch
        {
            "/v1/responses" or "/v1/responses/" => "/v1/responses",
            "/v1/chat/completions" or "/v1/chat/completions/" => "/v1/chat/completions",
            _ => null,
        };
    }

    public static void RemoveEmptyAssistantItems(IDictionary<string, object?> body)
    {
        if (!body.TryGetValue("input", out var value) || value is not JsonElement { ValueKind: JsonValueKind.Array } input)
            return;

        // Pi can serialize a blank text block from another protocol as a separate
        // message between a tool call and its output. Responses parsers may close
        // the tool-call group at that message and reject the following output.
        var items = input.EnumerateArray().Where(item =>
            !(ReadString(item, "type") == "message" && ReadString(item, "role") == "assistant"
              && item.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array
              && content.EnumerateArray().All(part => ReadString(part, "type") == "output_text"
                  && string.IsNullOrWhiteSpace(ReadString(part, "text"))))).ToArray();
        if (items.Length != input.GetArrayLength()) body["input"] = items;
    }

    private static string? ReadString(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value)
        && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    public static void Apply(IDictionary<string, object?> body, string? officialPath)
    {
        if (officialPath is null) return;
        var model = body.TryGetValue("model", out var value) ? value switch
        {
            string id => id,
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
            _ => null,
        } : null;

        var responses = officialPath == "/v1/responses";
        if (!ChatGptAccount.IsGpt62Model(model))
        {
            if (ModelCapabilityCatalog.Find(model)?.CanonicalId is not ("openai/gpt-6-luna" or "openai/gpt-6.1-terra"))
                return;
            if (body.TryGetValue(responses ? "reasoning" : "reasoning_effort", out var rawEffort))
            {
                var reasoning = JsonSerializer.SerializeToElement(rawEffort);
                var effort = responses ? ReadString(reasoning, "effort")
                    : reasoning.ValueKind == JsonValueKind.String ? reasoning.GetString() : null;
                if (effort == "none") return;
            }
        }

        body.Remove("temperature");
        body.Remove("top_p");
        body.Remove("top_logprobs");
        if (!responses)
        {
            body.Remove("logprobs");
        }
        else if (body.TryGetValue("include", out var include)
                 && JsonSerializer.SerializeToElement(include) is { ValueKind: JsonValueKind.Array } includes)
        {
            var remaining = includes.EnumerateArray()
                .Where(item => item.ValueKind != JsonValueKind.String || item.GetString() != "message.output_text.logprobs")
                .ToArray();
            if (remaining.Length == includes.GetArrayLength()) return;
            if (remaining.Length == 0) body.Remove("include");
            else body["include"] = remaining;
        }
    }
}
