using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MolaGPT.Core.Chat.Agents.External;

/// <summary>
/// Tool rows of external agents. Reading, searching and fetching reuse the names of
/// MolaGPT's own tools, whose rows already read well; what has no counterpart here
/// gets a name of its own.
/// </summary>
public static class AgentTools
{
    public const string Command = "agent_command";
    public const string Edit = "agent_edit";
    public const string Task = "agent_task";
    public const string Todo = "agent_todo";
    public const string Other = "agent_tool";
    /// <summary>Not a call: marks where the approval mode was changed during a reply.</summary>
    public const string Mode = "agent_mode";

    public const string Read = "read_file";
    public const string Glob = "glob_files";
    public const string Grep = "grep_files";
    public const string WebSearch = "web_search";
    public const string WebFetch = "web_fetch";

    private const int MaxOutputChars = 16_000;

    internal static readonly JsonSerializerOptions Json = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    internal static string Args(params (string Key, string? Value)[] pairs)
    {
        var args = new JsonObject();
        foreach (var (key, value) in pairs)
            if (!string.IsNullOrEmpty(value)) args[key] = value;
        return args.ToJsonString(Json);
    }

    internal static string SearchArgs(string? query) =>
        new JsonObject { ["queries"] = new JsonArray(query ?? string.Empty) }.ToJsonString(Json);

    /// <summary>The result of a row. The end of a long output is what matters (the
    /// error, the summary line), so that is the part kept. <c>plain</c> marks a result
    /// that is printed text and nothing else, unlike those of MolaGPT's own tools.</summary>
    internal static string Result(bool success, string? output, int? exitCode = null)
    {
        var text = output?.TrimEnd() ?? string.Empty;
        if (text.Length > MaxOutputChars) text = "…\n" + text[^MaxOutputChars..];
        var result = new JsonObject { ["success"] = success, ["content"] = text, ["plain"] = true };
        if (exitCode is { } code) result["exit_code"] = code;
        return result.ToJsonString(Json);
    }
}

internal static class JsonReading
{
    public static JsonElement? Obj(this JsonElement element, string name) => Property(element, name, JsonValueKind.Object);

    public static JsonElement? Array(this JsonElement element, string name) => Property(element, name, JsonValueKind.Array);

    public static string? Str(this JsonElement element, string name) =>
        Property(element, name, JsonValueKind.String)?.GetString();

    public static long? Long(this JsonElement element, string name) =>
        Property(element, name, JsonValueKind.Number) is { } value && value.TryGetInt64(out var number) ? number : null;

    public static bool True(this JsonElement element, string name) => Property(element, name, JsonValueKind.True) is not null;

    private static JsonElement? Property(JsonElement element, string name, JsonValueKind kind) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == kind
            ? value
            : null;
}
