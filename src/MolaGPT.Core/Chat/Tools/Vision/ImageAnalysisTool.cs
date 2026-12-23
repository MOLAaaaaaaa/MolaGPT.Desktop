using System.Security.Cryptography;
using System.Text.Json;
using MolaGPT.Core.Chat.Attachments;
using MolaGPT.Core.Chat.LocalTools;
using MolaGPT.Core.Models;

namespace MolaGPT.Core.Chat.Tools.Vision;

/// <summary>
/// Lets the model look at an image sitting in the conversation's working
/// directory by name — a figure <c>execute_python_code</c> pulled out of a PDF,
/// a plot it just rendered, a page it rasterised.
///
/// This is the other half of <see cref="VisionProxyTool"/>, not a replacement:
/// that one addresses images the <em>user</em> attached, by their <c>[图片#N]</c>
/// ordinal, and only exists when the main model is blind. This one addresses
/// files on disk, and stays useful even for a vision-capable main model, because
/// a file in the workspace is not in its context and there is no way to put it
/// there — a tool result is text.
///
/// Configuration is shared with the vision proxy (same provider, same model,
/// same permission mode): one "vision backend" setting, two ways to reach it.
/// </summary>
public sealed class ImageAnalysisTool
{
    public const string ToolName = "analyze_image";

    /// <summary>Answer budget. Roomier than the proxy's 300, because the calls
    /// that land here are "read the values off this chart", not "what is in this
    /// picture" — but still bounded, since the result is one tool message in a
    /// larger turn, not the answer itself.</summary>
    private const int MaxAnswerChineseChars = 600;

    private const int MaxCacheEntries = 16;

    private static readonly Lock CacheLock = new();
    private static readonly Dictionary<string, string> Cache = new(StringComparer.Ordinal);
    private static readonly LinkedList<string> CacheOrder = new();

    private readonly VisionBackend _backend;
    private readonly ImageNormalizer? _normalize;

    public ImageAnalysisTool(
        ProviderRegistry registry,
        Func<HttpClient> httpFactory,
        ImageNormalizer? normalizer = null)
    {
        _backend = new VisionBackend(registry, httpFactory);
        _normalize = normalizer;
    }

    /// <summary>
    /// Whether this turn should advertise the tool. Needs a configured vision
    /// backend <em>and</em> some way for images to get into the working
    /// directory in the first place — otherwise it is a tool that can only ever
    /// answer "there are no images here", which costs prompt tokens and invites
    /// wasted calls.
    /// </summary>
    public static bool IsAvailable(LocalToolOptions? options) =>
        options?.Vision?.Enabled == true
        && (options.Python?.Enabled == true || options.FileTools || options.ComputerUse?.Enabled == true);

    /// <summary>
    /// The file this call will read, for the permission layer to check against the
    /// workspace boundary before anything is uploaded.
    /// </summary>
    public static string? ResolveApprovalTarget(string argumentsJson, LocalToolOptions options) =>
        ResolveInput(argumentsJson, options).Path;

    internal static (string? Path, string? Query, string? Error) ResolveInput(string argumentsJson, LocalToolOptions options)
    {
        var (path, query) = ParseArguments(argumentsJson);
        // A relative name is tried in the project folder first, as it is for Python
        // and the file tools; anything else is one of the conversation's own images.
        if (options.ProjectRoot is { } project && WorkspaceImageResolver.InFolder(project, path) is { } inProject)
            path = inProject;
        var (target, error) = WorkspaceImageResolver.Locate(options.WorkspaceRoot, path);
        return (target, query, error);
    }

    public static object BuildOpenAiToolDefinition() => new
    {
        type = "function",
        function = new
        {
            name = ToolName,
            description =
                "Look at an image file in the current conversation's working directory and get back a "
                + "text description of it. Use this for figures extracted from an attached document, "
                + "plots produced by execute_python_code, screenshots taken by the browser tool, and "
                + "images the user uploaded — the inlined text of an attachment never includes its "
                + "images, and a file path alone tells you nothing about what the picture shows. "
                + "Uploaded images are listed with their path in the attachment section of the user's "
                + "message; never guess a file name. If you can already see a picture in the "
                + "conversation, call this only for detail you cannot resolve by looking (small text, "
                + "exact values off an axis, counting items). The file is sent to the user's "
                + "configured vision model.",
            parameters = new
            {
                type = "object",
                properties = new
                {
                    path = new
                    {
                        type = "string",
                        description =
                            "File name relative to the working directory, e.g. \"figure_3.png\" — the same path "
                            + "attachments are listed under and the same directory execute_python_code runs in. "
                            + "An absolute path elsewhere on the machine is also accepted, but the user is asked "
                            + "to approve it first, so prefer the working directory when the file is there."
                    },
                    query = new
                    {
                        type = "string",
                        description =
                            "Optional, but strongly recommended: the question to answer about the image, or the "
                            + "part of it to concentrate on — e.g. \"读出橙色曲线在 2024 年附近的取值\" or "
                            + "\"表格第三列的表头是什么\". A specific question gets a far more useful answer than "
                            + "the generic description you get without one."
                    }
                },
                required = new[] { "path" }
            }
        }
    };

    public Task<string> ExecuteAsync(
        string argumentsJson,
        LocalToolOptions options,
        CancellationToken ct)
    {
        if (options.Vision?.Enabled != true)
            return Task.FromResult(Error("Vision proxy is not enabled."));

        var (target, query, error) = ResolveInput(argumentsJson, options);
        return target is null ? Task.FromResult(Error(error!)) : ExecuteResolvedAsync(target, query, options, ct);
    }

    internal async Task<string> ExecuteResolvedAsync(
        string target,
        string? query,
        LocalToolOptions options,
        CancellationToken ct)
    {
        if (options.Vision?.Enabled != true)
            return Error("Vision proxy is not enabled.");

        var resolved = WorkspaceImageResolver.ReadLocated(options.WorkspaceRoot, target);
        if (!resolved.Success)
            return Error(resolved.Error!);

        var image = BuildAttachment(resolved);
        if (image.Error is not null)
            return Error(image.Error);

        var normalizedQuery = string.IsNullOrWhiteSpace(query) ? null : query!.Trim();
        // Keyed on content, never on the path: `plot.png` legitimately changes
        // every time the model re-runs its script, and answering the new picture
        // with the old description is the one failure this cache must not have.
        var cacheKey = Convert.ToHexString(SHA256.HashData(image.Attachment!.Bytes))
                       + "\0" + (normalizedQuery ?? string.Empty);
        if (TryGetCached(cacheKey, out var cached))
            return Success(resolved, cached, image.Attachment.Bytes.Length, model: null, cachedResult: true);

        var answer = await _backend.AskAsync(
            options.Vision,
            image.Attachment,
            BuildSystemPrompt(),
            BuildUserPrompt(resolved.RelativePath!, normalizedQuery),
            ct).ConfigureAwait(false);

        if (answer.Error is not null)
            return Error(answer.Error);

        var text = string.IsNullOrWhiteSpace(answer.Text) ? "(empty vision response)" : answer.Text!;
        Store(cacheKey, text);
        return Success(resolved, text, image.Attachment.Bytes.Length, answer.ModelId, cachedResult: false);
    }

    /// <summary>
    /// Wraps the resolved bytes as an attachment, downscaling through the host's
    /// normaliser when one was supplied. A workspace image can be a 6000px
    /// render; sending it untouched costs tokens and latency for detail the
    /// vision model discards anyway.
    /// </summary>
    private (Attachment? Attachment, string? Error) BuildAttachment(WorkspaceImageResolver.Resolution resolved)
    {
        var bytes = resolved.Bytes!;
        var mime = resolved.MimeType!;

        if (_normalize is not null)
        {
            var normalized = _normalize(bytes, mime, resolved.RelativePath);
            if (normalized.Failed) return (null, $"{resolved.RelativePath}：{normalized.Error}");
            bytes = normalized.Bytes;
            mime = normalized.MimeType;
        }

        return (new Attachment(AttachmentKind.Image, mime, bytes, FileName: resolved.RelativePath), null);
    }

    private static string BuildSystemPrompt() =>
        "你是一个图片分析工具，服务对象是另一个正在处理文件的模型。"
        + "只描述图片里确实存在的内容：坐标轴、图例、刻度、数值、文字、结构关系。"
        + "读不清的地方明确说读不清，不要猜测或补全。"
        + $"回答不超过 {MaxAnswerChineseChars} 个中文字符。";

    private static string BuildUserPrompt(string relativePath, string? query) =>
        string.IsNullOrWhiteSpace(query)
            ? $"这是工作目录中的文件 {relativePath}。请描述图片内容；"
              + "如果是图表，说明图表类型、坐标轴含义、图例，以及能读出的关键数值或趋势。"
            : $"这是工作目录中的文件 {relativePath}。请回答：{query}\n\n"
              + "只基于图片内容作答，读不出来的部分直接说明。";

    private static (string? Path, string? Query) ParseArguments(string argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson)) return (null, null);
        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (null, null);

            // `file`/`filename`/`image` are what models reach for when they have
            // not read the schema closely; accepting them costs one lookup and
            // saves a wasted round trip.
            var path = ReadString(root, "path")
                       ?? ReadString(root, "file")
                       ?? ReadString(root, "filename")
                       ?? ReadString(root, "file_path")
                       ?? ReadString(root, "image");
            var query = ReadString(root, "query") ?? ReadString(root, "prompt") ?? ReadString(root, "question");
            return (path, query);
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    private static string? ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var node) && node.ValueKind == JsonValueKind.String
            ? node.GetString()
            : null;

    private static string Success(
        WorkspaceImageResolver.Resolution resolved,
        string result,
        int bytes,
        string? model,
        bool cachedResult) => JsonSerializer.Serialize(new
        {
            success = true,
            source = "vision_proxy",
            path = resolved.RelativePath,
            mime = resolved.MimeType,
            bytes,
            model,
            cached = cachedResult ? true : (bool?)null,
            result
        });

    private static string Error(string message) => JsonSerializer.Serialize(new
    {
        success = false,
        error = message
    });

    private static bool TryGetCached(string key, out string result)
    {
        lock (CacheLock)
        {
            if (!Cache.TryGetValue(key, out var found))
            {
                result = string.Empty;
                return false;
            }
            CacheOrder.Remove(key);
            CacheOrder.AddFirst(key);
            result = found;
            return true;
        }
    }

    private static void Store(string key, string result)
    {
        lock (CacheLock)
        {
            if (Cache.ContainsKey(key)) CacheOrder.Remove(key);
            Cache[key] = result;
            CacheOrder.AddFirst(key);

            while (CacheOrder.Count > MaxCacheEntries)
            {
                var oldest = CacheOrder.Last!.Value;
                CacheOrder.RemoveLast();
                Cache.Remove(oldest);
            }
        }
    }

    internal static void ClearCacheForTests()
    {
        lock (CacheLock)
        {
            Cache.Clear();
            CacheOrder.Clear();
        }
    }
}
