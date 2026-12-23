using System.Reflection;
using System.Text.Json;
using MolaGPT.Core.Chat.Tools;
using MolaGPT.Core.Chat.Tools.Browser;
using MolaGPT.Core.Chat.Tools.ComputerUse;

namespace MolaGPT.Core.Chat.LocalTools;

public sealed record LocalToolOptions(
    bool Network,
    bool WebPage,
    string SearchProvider = "duckduckgo",
    string? SearchApiKey = null,
    string? SearchBaseUrl = null,
    int SearchMaxResults = 6,
    int WebPageMaxCharacters = 12000,
    // Per search hit, not per call. A hit is a lead the model may then web_fetch;
    // letting providers hand back whole page bodies here is what blew one turn's
    // context past 390K tokens.
    int SearchSnippetMaxCharacters = 1500,
    IReadOnlyList<McpServerOptions>? McpServers = null,
    VisionProxyOptions? Vision = null,
    ImageGenerationOptions? ImageGeneration = null,
    PythonExecutionOptions? Python = null,
    bool FileTools = false,
    string? DeniedPathPrefixes = null,
    ToolPermissionMode PermissionMode = ToolPermissionMode.Approval,
    ToolPermissionMode ImageGenerationPermissionMode = ToolPermissionMode.Approval,
    ToolPermissionMode VisionPermissionMode = ToolPermissionMode.Approval,
    ToolPermissionMode McpPermissionMode = ToolPermissionMode.Approval,
    string? WorkspaceRoot = null,
    string? ReadableRootPrefixes = null,
    BrowserControlOptions? Browser = null,
    ToolPermissionMode BrowserPermissionMode = ToolPermissionMode.Approval,
    // Rebuilt every turn from the global switches and the conversation's own
    // override, so turning memory off really means the tool is not on the wire —
    // not merely that the model was not told about it.
    bool Memory = false,
    bool MemoryRecall = false,
    // Work only: Python may run in the background (and time out into it), and the
    // task tools are on the wire.
    bool BackgroundTasks = false,
    bool Subagents = false,
    // Interactive user questions are available only to a user-facing Work turn.
    // Remote and wake callers can leave this off for the turn they create.
    bool UserQuestions = false,
    // Set on a sub-agent's own requests. Its tool list stays identical to the
    // parent's — that is what keeps the cached prefix shared — so what it may not
    // do is enforced when a call arrives, not by leaving tools out.
    bool IsSubagent = false,
    // The conversation whose working directory tools use. A sub-agent has its own
    // transcript but works in its parent's folder, so the two ids differ.
    string? WorkspaceConversationId = null,
    string? AgentId = null,
    // 网页读取改走供应商的抓取接口时填这里（目前只有 DeepSeek 的
    // /v1/tools/fetch）。留空就是本机抓取：没有设置开关、没有多一次计费。
    string? FetchProvider = null,
    string? FetchApiKey = null,
    string? FetchBaseUrl = null,
    ComputerUseOptions? ComputerUse = null,
    ToolPermissionMode ComputerUsePermissionMode = ToolPermissionMode.Approval,
    string? BrowserSkillPath = null,
    string? ComputerUseSkillPath = null,
    // The user's folders this conversation works in, when it belongs to a project,
    // the main one first. WorkspaceRoot stays the conversation's own directory
    // either way.
    IReadOnlyList<string>? ProjectFolders = null,
    string? ProjectId = null)
{
    public bool HasAny =>
        Network
        || WebPage
        || FileTools
        || McpServers?.Any(server => server.Enabled) == true
        || Vision?.Enabled == true
        || ImageGeneration?.Enabled == true
        || Python?.Enabled == true
        || Browser?.Enabled == true
        || ComputerUse?.Enabled == true
        || UserQuestions;

    /// <summary>
    /// Denied path prefixes as a list (split from the comma string), with the
    /// always-denied built-ins folded in. Derived rather than stored so that no
    /// caller — settings page, wire payload, or a future one — can hand the file
    /// tools a list with the credential store missing from it.
    /// </summary>
    public IReadOnlyList<string> DeniedPathPrefixList =>
        ProtectedPaths.Combine(
            string.IsNullOrWhiteSpace(DeniedPathPrefixes)
                ? Array.Empty<string>()
                : DeniedPathPrefixes.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    /// <summary>
    /// Directories the read-only tools may reach without asking, on top of the
    /// working directory — the skill folders of whatever skills are switched on
    /// for this turn.
    ///
    /// Deliberately a per-turn option rather than a stored grant. The model is
    /// told about these skills in its own system prompt, so reading them back is
    /// the app answering its own question, not a decision about the user's files;
    /// and because the list is rebuilt every turn it follows the skill toggles
    /// automatically instead of lingering as a permission nobody remembers giving.
    /// The Python tool has been handled this way all along (its skill roots go in
    /// via AllowedPathPrefixes); this is the same idea for read_file and friends.
    /// </summary>
    public IReadOnlyList<string> ReadableRootList =>
        string.IsNullOrWhiteSpace(ReadableRootPrefixes)
            ? Array.Empty<string>()
            : ReadableRootPrefixes.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>The project's main folder.</summary>
    public string? ProjectRoot => ProjectFolders?[0];

    /// <summary>Where file tools start and relative paths resolve: the same folder
    /// Python runs in.</summary>
    public string? FilesRoot => ProjectRoot ?? WorkspaceRoot;

    public static LocalToolOptions FromExtraBody(IReadOnlyDictionary<string, object>? extraBody)
    {
        if (extraBody is null || !extraBody.TryGetValue("enabled_tools", out var raw) || raw is null)
            return new LocalToolOptions(false, false);

        return new LocalToolOptions(
            ReadBool(raw, "network"),
            ReadBool(raw, "steelBrowser"),
            ReadString(raw, "searchProvider") ?? "duckduckgo",
            ReadString(raw, "searchApiKey"),
            ReadString(raw, "searchBaseUrl"),
            ReadInt(raw, "searchMaxResults") is { } maxResults ? Math.Clamp(maxResults, 1, 10) : 6,
            ReadInt(raw, "webPageMaxCharacters") is { } maxChars ? Math.Clamp(maxChars, 1000, 30000) : 12000,
            ReadInt(raw, "searchSnippetMaxCharacters") is { } maxSnippet ? Math.Clamp(maxSnippet, 200, 10000) : 1500,
            ReadMcpServers(raw),
            ReadVision(raw),
            ReadImageGeneration(raw),
            ReadPythonExecution(raw),
            ReadBool(raw, "fileTools"),
            ReadString(raw, "fileToolsDeniedPaths"),
            ReadEnum(raw, "permissionMode", ToolPermissionMode.Approval),
            ReadEnum(raw, "imageGenerationPermissionMode", ToolPermissionMode.Approval),
            ReadEnum(raw, "visionPermissionMode", ToolPermissionMode.Approval),
            ReadEnum(raw, "mcpPermissionMode", ToolPermissionMode.Approval),
            WorkspaceRoot: null,
            ReadableRootPrefixes: ReadString(raw, "fileToolsReadableRoots"),
            Browser: ReadBrowser(raw),
            BrowserPermissionMode: ReadEnum(raw, "browserPermissionMode", ToolPermissionMode.Approval),
            Memory: ReadBool(raw, "memory"),
            MemoryRecall: ReadBool(raw, "memoryRecall"),
            BackgroundTasks: ReadBool(raw, "backgroundTasks"),
            Subagents: ReadBool(raw, "subagents"),
            UserQuestions: ReadBool(raw, "userQuestions"),
            IsSubagent: ReadBool(raw, "subagent"),
            WorkspaceConversationId: ReadString(raw, "workspaceConversation"),
            AgentId: ReadString(raw, "agentId"),
            FetchProvider: ReadString(raw, "fetchProvider"),
            FetchApiKey: ReadString(raw, "fetchApiKey"),
            FetchBaseUrl: ReadString(raw, "fetchBaseUrl"),
            BrowserSkillPath: ReadString(raw, "browserSkillPath"),
            ComputerUseSkillPath: ReadString(raw, "computerUseSkillPath"),
            ProjectFolders: ReadStringList(raw, "projectFolders"),
            ProjectId: ReadString(raw, "projectId"),
            ComputerUse: ReadComputerUse(raw),
            ComputerUsePermissionMode: ReadEnum(raw, "computerUsePermissionMode", ToolPermissionMode.Approval));
    }

    private static ComputerUseOptions? ReadComputerUse(object raw)
    {
        var node = ReadValue(raw, "computerUse") ?? ReadValue(raw, "computer_use");
        if (node is null) return null;

        if (node is bool enabled)
            return new ComputerUseOptions(Enabled: enabled);

        if (node is JsonElement element
            && element.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return new ComputerUseOptions(Enabled: element.ValueKind == JsonValueKind.True);
        }

        return new ComputerUseOptions(
            Enabled: ReadBool(node, "enabled"),
            DriverExecutablePath: ReadString(node, "driverExecutablePath"),
            IsolatedHomeDirectory: ReadString(node, "isolatedHomeDirectory"),
            MaxImageDimension: ReadInt(node, "maxImageDimension") is { } dim
                ? Math.Clamp(dim, 320, 1600)
                : ComputerUseOptions.DefaultMaxImageDimension,
            MaxImageBytes: ReadInt(node, "maxImageBytes") is { } bytes
                ? Math.Clamp(bytes, 64_000, 900_000)
                : ComputerUseOptions.DefaultMaxImageBytes,
            CallTimeoutSeconds: ReadInt(node, "callTimeoutSeconds") is { } timeout
                ? Math.Clamp(timeout, 10, 120)
                : ComputerUseOptions.DefaultCallTimeoutSeconds);
    }

    private static BrowserControlOptions? ReadBrowser(object raw)
    {
        var node = ReadValue(raw, "browser");
        if (node is null) return null;

        if (node is bool enabled)
            return new BrowserControlOptions(Enabled: enabled);

        if (node is JsonElement element
            && element.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return new BrowserControlOptions(Enabled: element.ValueKind == JsonValueKind.True);
        }

        return new BrowserControlOptions(
            ReadBool(node, "enabled"),
            // An unusable or non-loopback address falls back to whatever the
            // daemon's own config says, not to a hardcoded port.
            WebBridgeAddress.Resolve(ReadString(node, "daemonUrl")),
            ReadInt(node, "snapshotMaxCharacters") is { } snap ? Math.Clamp(snap, 1000, 80000) : 20000,
            ReadInt(node, "timeoutSeconds") is { } timeout ? Math.Clamp(timeout, 5, 180) : 45,
            ReadString(node, "allowedHosts"),
            ReadString(node, "blockedHosts"),
            ReadString(node, "sensitiveHosts"));
    }

    private static IReadOnlyList<McpServerOptions> ReadMcpServers(object raw)
    {
        var node = ReadValue(raw, "mcpServers");
        if (node is null) return Array.Empty<McpServerOptions>();

        if (node is JsonElement element)
        {
            if (element.ValueKind != JsonValueKind.Array) return Array.Empty<McpServerOptions>();
            return element.EnumerateArray()
                .Select(item => ReadMcpServer(item))
                .Where(server => server is not null)
                .Cast<McpServerOptions>()
                .ToArray();
        }

        if (node is IEnumerable<object?> items)
        {
            return items
                .Select(ReadMcpServer)
                .Where(server => server is not null)
                .Cast<McpServerOptions>()
                .ToArray();
        }

        return Array.Empty<McpServerOptions>();
    }

    private static McpServerOptions? ReadMcpServer(object? raw)
    {
        if (raw is null) return null;
        if (raw is McpServerOptions options) return options;
        var id = ReadString(raw, "id") ?? Guid.NewGuid().ToString("N");
        var name = ReadString(raw, "name") ?? id;
        var transport = ReadString(raw, "transport") ?? McpTransports.Http;
        var url = ReadString(raw, "url") ?? string.Empty;
        var command = ReadString(raw, "command");
        var stdio = string.Equals(transport, McpTransports.Stdio, StringComparison.OrdinalIgnoreCase);
        if (stdio ? string.IsNullOrWhiteSpace(command) : string.IsNullOrWhiteSpace(url)) return null;
        return new McpServerOptions(
            id,
            name,
            url,
            transport,
            ReadString(raw, "headerName") ?? "Authorization",
            ReadString(raw, "token"),
            ReadNullableBool(raw, "enabled") ?? true,
            command,
            ReadStringList(raw, "arguments"),
            ReadString(raw, "workingDirectory"),
            ReadStringMap(raw, "environment"),
            McpExposures.Normalize(ReadString(raw, "exposure")));
    }

    private static VisionProxyOptions? ReadVision(object raw)
    {
        var node = ReadValue(raw, "vision");
        if (node is null) return null;

        return new VisionProxyOptions(
            ReadBool(node, "enabled"),
            ReadString(node, "providerId"),
            ReadString(node, "modelId"));
    }

    private static ImageGenerationOptions? ReadImageGeneration(object raw)
    {
        var node = ReadValue(raw, "image_generation");
        if (node is null) return null;

        return new ImageGenerationOptions(
            ReadBool(node, "enabled"),
            ReadString(node, "baseUrl"),
            ReadString(node, "apiKey"),
            ReadString(node, "model"),
            ReadString(node, "size") ?? "1024x1024",
            ReadString(node, "style"),
            ReadBool(node, "asTool"),
            ReadBool(node, "supportsEdit"),
            ReadString(node, "format"),
            ReadString(node, "generationPath"),
            ReadString(node, "editPath"),
            ReadString(node, "providerType"),
            ReadString(node, "chatPath"),
            ReadStringMap(node, "customHeaders"));
    }

    private static PythonExecutionOptions? ReadPythonExecution(object raw)
    {
        var node = ReadValue(raw, "python") ?? ReadValue(raw, "python_execution");
        if (node is null) return null;

        if (node is bool enabled)
            return new PythonExecutionOptions(Enabled: enabled);

        if (node is JsonElement element
            && element.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return new PythonExecutionOptions(Enabled: element.ValueKind == JsonValueKind.True);
        }

        return new PythonExecutionOptions(
            ReadBool(node, "enabled"),
            ReadString(node, "executablePath"),
            ReadInt(node, "timeoutSeconds") is { } timeout ? Math.Clamp(timeout, 5, 300) : 60,
            ReadInt(node, "maxOutputCharacters") is { } maxOutput ? Math.Clamp(maxOutput, 2000, 100000) : 20000,
            ReadNullableBool(node, "allowNetwork") ?? false,
            ReadEnum(node, "permissionMode", PythonPermissionMode.Approval),
            ReadString(node, "allowedImports"),
            ReadString(node, "deniedImports"),
            ReadString(node, "allowedPathPrefixes"),
            ReadString(node, "deniedPathPrefixes"));
    }

    private static bool ReadBool(object raw, string name)
    {
        if (TryReadDictionaryValue(raw, name, out var dictionaryValue))
            return dictionaryValue is bool boolValue && boolValue;

        if (raw is JsonElement element)
        {
            return element.ValueKind == JsonValueKind.Object
                   && element.TryGetProperty(name, out var prop)
                   && prop.ValueKind == JsonValueKind.True;
        }

        var propInfo = raw.GetType().GetProperty(
            name,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.IgnoreCase);
        return propInfo?.GetValue(raw) is bool value && value;
    }

    private static bool? ReadNullableBool(object raw, string name)
    {
        if (TryReadDictionaryValue(raw, name, out var dictionaryValue))
            return dictionaryValue is bool boolValue ? boolValue : null;

        if (raw is JsonElement element)
        {
            if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var prop))
                return null;
            return prop.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null
            };
        }

        var propInfo = raw.GetType().GetProperty(
            name,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.IgnoreCase);
        return propInfo?.GetValue(raw) as bool?;
    }

    private static string? ReadString(object raw, string name)
    {
        if (TryReadDictionaryValue(raw, name, out var dictionaryValue))
            return dictionaryValue as string;

        if (raw is JsonElement element)
        {
            return element.ValueKind == JsonValueKind.Object
                   && element.TryGetProperty(name, out var prop)
                   && prop.ValueKind == JsonValueKind.String
                ? prop.GetString()
                : null;
        }

        var propInfo = raw.GetType().GetProperty(
            name,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.IgnoreCase);
        return propInfo?.GetValue(raw) as string;
    }

    private static IReadOnlyList<string>? ReadStringList(object raw, string name) =>
        ReadValue(raw, name) switch
        {
            IEnumerable<string> list => list.ToArray(),
            JsonElement { ValueKind: JsonValueKind.Array } array => array.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString()!)
                .ToArray(),
            _ => null
        };

    private static IReadOnlyDictionary<string, string>? ReadStringMap(object raw, string name) =>
        ReadValue(raw, name) switch
        {
            IReadOnlyDictionary<string, string> map => map,
            JsonElement { ValueKind: JsonValueKind.Object } obj => obj.EnumerateObject()
                .Where(item => item.Value.ValueKind == JsonValueKind.String)
                .ToDictionary(item => item.Name, item => item.Value.GetString()!, StringComparer.Ordinal),
            _ => null
        };

    private static object? ReadValue(object raw, string name)
    {
        if (TryReadDictionaryValue(raw, name, out var dictionaryValue))
            return dictionaryValue;

        if (raw is JsonElement element)
        {
            return element.ValueKind == JsonValueKind.Object
                   && element.TryGetProperty(name, out var prop)
                ? prop
                : null;
        }

        var propInfo = raw.GetType().GetProperty(
            name,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.IgnoreCase);
        return propInfo?.GetValue(raw);
    }

    private static int? ReadInt(object raw, string name)
    {
        if (TryReadDictionaryValue(raw, name, out var dictionaryValue))
            return dictionaryValue switch
            {
                int intValue => intValue,
                long longValue when longValue is >= int.MinValue and <= int.MaxValue => (int)longValue,
                JsonElement json when json.ValueKind == JsonValueKind.Number && json.TryGetInt32(out var jsonInt) => jsonInt,
                _ => null
            };

        if (raw is JsonElement element)
        {
            return element.ValueKind == JsonValueKind.Object
                   && element.TryGetProperty(name, out var prop)
                   && prop.ValueKind == JsonValueKind.Number
                   && prop.TryGetInt32(out var parsed)
                ? parsed
                : null;
        }

        var propInfo = raw.GetType().GetProperty(
            name,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.IgnoreCase);
        var rawValue = propInfo?.GetValue(raw);
        return rawValue is int value ? value : null;
    }

    private static TEnum ReadEnum<TEnum>(object raw, string name, TEnum fallback)
        where TEnum : struct, Enum
    {
        if (TryReadDictionaryValue(raw, name, out var dictionaryValue))
            return dictionaryValue switch
            {
                TEnum enumValue => enumValue,
                string text when Enum.TryParse<TEnum>(text, true, out var parsed) => parsed,
                JsonElement json when json.ValueKind == JsonValueKind.String
                                      && Enum.TryParse<TEnum>(json.GetString(), true, out var parsed) => parsed,
                JsonElement json when json.ValueKind == JsonValueKind.Number
                                      && json.TryGetInt32(out var rawInt)
                                      && Enum.IsDefined(typeof(TEnum), rawInt) => (TEnum)Enum.ToObject(typeof(TEnum), rawInt),
                _ => fallback
            };

        if (raw is JsonElement element)
        {
            if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var prop))
                return fallback;
            if (prop.ValueKind == JsonValueKind.String
                && Enum.TryParse<TEnum>(prop.GetString(), true, out var parsed))
                return parsed;
            if (prop.ValueKind == JsonValueKind.Number
                && prop.TryGetInt32(out var rawInt)
                && Enum.IsDefined(typeof(TEnum), rawInt))
                return (TEnum)Enum.ToObject(typeof(TEnum), rawInt);
            return fallback;
        }

        var propInfo = raw.GetType().GetProperty(
            name,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.IgnoreCase);
        var rawValue = propInfo?.GetValue(raw);
        return rawValue switch
        {
            TEnum enumValue => enumValue,
            string text when Enum.TryParse<TEnum>(text, true, out var parsed) => parsed,
            _ => fallback
        };
    }

    private static bool TryReadDictionaryValue(object raw, string name, out object? value)
    {
        if (raw is IReadOnlyDictionary<string, object?> readOnly)
        {
            foreach (var kv in readOnly)
            {
                if (string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = kv.Value;
                    return true;
                }
            }
        }

        if (raw is IDictionary<string, object?> dictionary)
        {
            foreach (var kv in dictionary)
            {
                if (string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = kv.Value;
                    return true;
                }
            }
        }

        value = null;
        return false;
    }
}

/// <summary>One configured MCP server.</summary>
/// <param name="Transport"><see cref="McpTransports.Http"/> connects to
/// <see cref="Url"/>; <see cref="McpTransports.Stdio"/> starts <see cref="Command"/>.</param>
/// <param name="Exposure">How the local agent reaches the server's tools; see
/// <see cref="McpExposures"/>. Other providers always declare every tool.</param>
public sealed record McpServerOptions(
    string Id,
    string Name,
    string Url,
    string Transport = McpTransports.Http,
    string HeaderName = "Authorization",
    string? Token = null,
    bool Enabled = true,
    string? Command = null,
    IReadOnlyList<string>? Arguments = null,
    string? WorkingDirectory = null,
    IReadOnlyDictionary<string, string>? Environment = null,
    string Exposure = McpExposures.Codemode)
{
    public bool IsStdio => string.Equals(Transport, McpTransports.Stdio, StringComparison.OrdinalIgnoreCase);
}

public static class McpTransports
{
    public const string Http = "http";
    public const string Stdio = "stdio";
}

/// <summary>Pi's tool exposures, as used for MCP servers.</summary>
public static class McpExposures
{
    /// <summary>Called from codemode scripts; not declared to the model.</summary>
    public const string Codemode = "codemode";

    /// <summary>Declared once <c>tool_search</c> finds them.</summary>
    public const string Deferred = "deferred";

    /// <summary>Declared to the model like any other tool.</summary>
    public const string Direct = "direct";

    public static string Normalize(string? value) => value switch
    {
        Deferred => Deferred,
        Direct => Direct,
        _ => Codemode,
    };
}

public sealed record VisionProxyOptions(
    bool Enabled = false,
    string? ProviderId = null,
    string? ModelId = null);

public sealed record ImageGenerationOptions(
    bool Enabled = false,
    string? BaseUrl = null,
    string? ApiKey = null,
    string? Model = null,
    string Size = "1024x1024",
    string? Style = null,
    bool AsTool = false,
    bool SupportsEdit = false,
    // Persisted names identify dedicated image and conversational image APIs.
    string? Format = null,
    // Explicit, user-editable endpoint paths (carry the version segment).
    // Null => format-specific default.
    string? GenerationPath = null,
    string? EditPath = null,
    string? ProviderType = null,
    string? ChatPath = null,
    IReadOnlyDictionary<string, string>? CustomHeaders = null);

public static class ImageApiFormat
{
    public const string OpenAiImages = "openai-images";
    public const string OpenAiChatImage = "openai-chat-image";

    public static bool IsChatImage(string? format) =>
        string.Equals(format, OpenAiChatImage, StringComparison.OrdinalIgnoreCase);

    public static string DefaultImagesPath(string? baseUrl) =>
        OpenRouterAttribution.IsOpenRouterHost(baseUrl) ? "v1/images" : "v1/images/generations";

    public static string DefaultChatPath(string? providerType) =>
        providerType == "gemini" ? "models/{model}:generateContent" : "v1/chat/completions";

    /// <summary>Models that only return images through the chat API. Keep in sync with
    /// the mobile client's <c>looksLikeChatImageModel</c>.</summary>
    public static bool LooksLikeChatImageModel(string id)
    {
        var value = id[(id.LastIndexOf('/') + 1)..].ToLowerInvariant();
        return value.Contains("nano-banana")
            || System.Text.RegularExpressions.Regex.IsMatch(value, @"gemini-.*image")
            || System.Text.RegularExpressions.Regex.IsMatch(value, @"^gpt-\d+(?:\.\d+)?-image")
            || System.Text.RegularExpressions.Regex.IsMatch(value, @"^(?:sora[-_]image|grok-\d+(?:\.\d+)?-image|gpt-4o-image)");
    }

    public static string Infer(string id) =>
        LooksLikeChatImageModel(id) ? OpenAiChatImage : OpenAiImages;
}

public sealed record PythonExecutionOptions(
    bool Enabled = false,
    string? ExecutablePath = null,
    int TimeoutSeconds = 60,
    int MaxOutputCharacters = 20000,
    bool AllowNetwork = false,
    PythonPermissionMode PermissionMode = PythonPermissionMode.Approval,
    string? AllowedImports = null,
    string? DeniedImports = null,
    string? AllowedPathPrefixes = null,
    string? DeniedPathPrefixes = null);

public enum PythonPermissionMode
{
    Approval,
    FullAccess,
    AutoReview
}
