using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using MolaGPT.Core.Auth;
using MolaGPT.Core.Net;

namespace MolaGPT.Core.Chat.LocalTools;

public static partial class LocalToolRegistry
{
    private const int MaxSearchQueries = 5;
    private const int MaxPageCharacters = 12000;

    /// <summary>How much of a page web_fetch reads before converting it to text.
    /// The text it returns is at most 30 000 characters; this bounds the HTML
    /// that gets there, compressed or not.</summary>
    private const int MaxPageBytes = 4 * 1024 * 1024;
    private static readonly TimeSpan PageFetchTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Per-result ceiling for the text a search hit carries back.
    ///
    /// Exa and Tavily can return the whole page body next to each hit, and one
    /// <c>search_web</c> call is up to <see cref="MaxSearchQueries"/> queries by
    /// <see cref="LocalToolOptions.SearchMaxResults"/> hits — so uncapped bodies
    /// turned a single call into ~500KB of tool result. Four of those in one turn
    /// pushed the context past 390K tokens and the turn died without an answer.
    /// A search hit is a lead, not a source: the model has <c>web_fetch</c> for
    /// when it actually wants to read one.
    /// </summary>
    private const int MaxSearchSnippetCharacters = 1500;
    private static readonly JsonSerializerOptions ToolResultJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static IReadOnlyList<object> BuildOpenAiToolDefinitions(LocalToolOptions options)
    {
        var tools = new List<object>();
        var searchProvider = NormalizeSearchProvider(options.SearchProvider);
        if (options.Network && BuiltinWebSearch.IsBuiltinProviderId(searchProvider))
        {
        }
        else if (options.Network && searchProvider == "molagpt")
        {
            tools.Add(BuildMolaSearchDefinition());
        }
        else if (options.Network)
        {
            tools.Add(new
            {
                type = "function",
                function = new
                {
                    name = "search_web",
                    description = searchProvider == "deepseek"
                        ? "在网络上搜索最新信息。一次可提交 1 到 5 个查询，每个查询最多 128 个 Unicode 字符。"
                        : "在网络上搜索最新信息。适合查新闻、实时资料、产品/库/文档状态、事实核验。一次可提交 1 到 5 个查询。",
                    parameters = new
                    {
                        type = "object",
                        properties = new
                        {
                            queries = new
                            {
                                type = "array",
                                description = "搜索查询列表，每项包含 query，可选 topic/news/general。",
                                minItems = 1,
                                maxItems = 5,
                                items = new
                                {
                                    type = "object",
                                    properties = new
                                    {
                                        query = new { type = "string", description = "搜索关键词" },
                                        topic = new { type = "string", @enum = new[] { "general", "news" }, description = "搜索主题" }
                                    },
                                    required = new[] { "query" }
                                }
                            },
                            query = new
                            {
                                type = "string",
                                description = "兼容旧格式：单个搜索关键词。优先使用 queries。"
                            }
                        }
                    }
                }
            });
        }

        if (options.WebPage)
        {
            tools.Add(new
            {
                type = "function",
                function = new
                {
                    name = "web_fetch",
                    description = "本地轻量网页访问工具。用于打开具体 URL 并提取页面标题、正文文本和链接。当前桌面客户端仅支持 action=scrape。",
                    parameters = new
                    {
                        type = "object",
                        properties = new
                        {
                            action = new
                            {
                                type = "string",
                                @enum = new[] { "scrape" },
                                description = "操作类型。当前支持 scrape。"
                            },
                            url = new { type = "string", description = "目标网页 URL，必须是 http 或 https。" },
                            options = new
                            {
                                type = "object",
                                description = "可选参数。maxCharacters 控制返回正文长度。",
                                properties = new
                                {
                                    maxCharacters = new { type = "integer", description = "最多返回多少字符，默认 12000。" }
                                }
                            }
                        },
                        required = new[] { "action", "url" }
                    }
                }
            });
        }

        if (options.FileTools)
        {
            tools.Add(new
            {
                type = "function",
                function = new
                {
                    name = "read_file",
                    description = "读取本地文件的文本内容。优先用本工具读取文本文件，而不是写 Python 代码去 open()。如果 path 是相对路径，会优先按当前对话工作目录（上传附件与 Python 工具共享的目录）解析；找不到再按应用当前目录解析。可选按行范围读取大文件。",
                    parameters = new
                    {
                        type = "object",
                        properties = new
                        {
                            path = new { type = "string", description = "文件的绝对路径或相对路径。上传附件可直接使用附件提示给出的相对路径，如 1.grd。" },
                            offset = new { type = "integer", description = "起始行号（1 基，可选）" },
                            limit = new { type = "integer", description = "读取行数（可选，默认整文件，最多 2000 行）" }
                        },
                        required = new[] { "path" }
                    }
                }
            });
            tools.Add(new
            {
                type = "function",
                function = new
                {
                    name = "glob_files",
                    description = "按通配模式查找文件（支持 ** 和 *，如 **/*.cs）。优先用本工具找文件，而不是写 Python 遍历目录。path 省略或为相对路径时，会优先使用当前对话工作目录。结果按修改时间倒序。",
                    parameters = new
                    {
                        type = "object",
                        properties = new
                        {
                            pattern = new { type = "string", description = "通配模式，如 **/*.md 或 src/**/*.cs" },
                            path = new { type = "string", description = "搜索根目录（可选，默认当前对话工作目录；没有工作目录时使用应用当前目录）" },
                            limit = new { type = "integer", description = "最多返回多少条（可选，默认 200）" }
                        },
                        required = new[] { "pattern" }
                    }
                }
            });
            tools.Add(new
            {
                type = "function",
                function = new
                {
                    name = "grep_files",
                    description = "在文件内容中按正则搜索（类似 grep/ripgrep）。优先用本工具搜内容，而不是写 Python。path 省略或为相对路径时，会优先使用当前对话工作目录。返回命中的文件、行号、行文本。",
                    parameters = new
                    {
                        type = "object",
                        properties = new
                        {
                            pattern = new { type = "string", description = "正则表达式" },
                            path = new { type = "string", description = "搜索根目录（可选，默认当前对话工作目录；没有工作目录时使用应用当前目录）" },
                            glob = new { type = "string", description = "限定文件名/路径的通配，如 *.cs（可选）" },
                            ignore_case = new { type = "boolean", description = "是否忽略大小写（可选）" },
                            literal = new { type = "boolean", description = "把 pattern 当作普通文本而非正则（可选）。搜索含 . ( ) [ ] 等符号的字符串时用它，避免转义出错。" },
                            context = new { type = "integer", description = "每条命中额外返回的上下文行数（可选，最多 10）" },
                            max_matches = new { type = "integer", description = "最多命中条数（可选，默认 100）" }
                        },
                        required = new[] { "pattern" }
                    }
                }
            });
        }

        return tools;
    }

    /// <summary>
    /// The same <c>search_web</c> contract MolaGPT's own backend offers its models. The
    /// server routes by language, topic and freshness, so the model is asked for those
    /// fields instead of a bare keyword — that is what the routing was tuned against.
    /// </summary>
    private static object BuildMolaSearchDefinition() => new
    {
        type = "function",
        function = new
        {
            name = "search_web",
            description = "在网络上并行搜索资料，支持一次提交 1 至 5 组查询（可混合中英文）。适合查新闻、实时资料、产品/库/文档状态、事实核验。"
                          + "topic 用于区分通用网页、新闻、金融、论文和技术资料。可选 time_range 和 country；country 仅在 general 时生效，只是地域偏好。"
                          + "需要图片或视觉比对时设置 include_images 为 true。",
            parameters = new
            {
                type = "object",
                properties = new
                {
                    queries = new
                    {
                        type = "array",
                        description = "一组 1~5 个搜索对象。每项必须包含 query 和 topic。",
                        minItems = 1,
                        maxItems = 5,
                        items = new
                        {
                            type = "object",
                            properties = new
                            {
                                query = new { type = "string", description = "搜索关键词" },
                                topic = new
                                {
                                    type = "string",
                                    @enum = new[] { "general", "news", "finance", "paper", "technology" },
                                    description = "**必填**。根据查询内容选择最合适的分类：\n"
                                                  + "- paper：学术论文/研究/综述/学位论文/会议论文等学术内容\n"
                                                  + "- technology：编程问题/技术原理/API用法/安全研究/源码分析/库文档等技术内容\n"
                                                  + "- news：新闻/时事/最新动态/突发事件\n"
                                                  + "- finance：股票/财报/经济数据/金融市场\n"
                                                  + "- general：日常生活/百科知识/事实查询/购物/旅游等其他通用查询"
                                },
                                time_range = new
                                {
                                    type = "string",
                                    @enum = new[] { "day", "week", "month", "year" },
                                    description = "时间范围过滤。day=24h；week=7天；month=30天；year=1年"
                                },
                                include_images = new { type = "boolean", description = "需要图片或视觉比对时设为 true。" },
                                country = new
                                {
                                    type = "string",
                                    description = "优先返回特定国家的结果，仅在 topic=general 时使用；填英文国家名小写（如 china、united states、japan）"
                                }
                            },
                            required = new[] { "query", "topic" }
                        }
                    }
                },
                required = new[] { "queries" }
            }
        }
    };

    public static Task<string> ExecuteAsync(
        string toolName,
        string argumentsJson,
        LocalToolOptions options,
        HttpClient http,
        CancellationToken ct,
        MolaAccountSearchClient? accountSearch = null) =>
        ExecuteAsync(toolName, argumentsJson, options, http, ct, accountSearch, approvedPath: null);

    internal static async Task<string> ExecuteAsync(
        string toolName,
        string argumentsJson,
        LocalToolOptions options,
        HttpClient http,
        CancellationToken ct,
        MolaAccountSearchClient? accountSearch,
        string? approvedPath)
    {
        try
        {
            return toolName switch
            {
                "search_web" => await SearchWebAsync(argumentsJson, options, http, ct, accountSearch).ConfigureAwait(false),
                "web_fetch" => await ScrapeWebPageAsync(argumentsJson, options, http, ct).ConfigureAwait(false),
                "read_file" => await Task.Run(() => ExecuteReadFile(argumentsJson, options, approvedPath, ct), ct).ConfigureAwait(false),
                "glob_files" => await Task.Run(() => ExecuteGlob(argumentsJson, options, approvedPath, ct), ct).ConfigureAwait(false),
                "grep_files" => await Task.Run(() => ExecuteGrep(argumentsJson, options, approvedPath, ct), ct).ConfigureAwait(false),
                _ => SerializeToolResult(new
                {
                    success = false,
                    error = $"Unknown local tool: {toolName}"
                })
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return SerializeToolResult(new
            {
                success = false,
                error = ex.Message
            });
        }
    }

    /// <summary>
    /// Where a file-tool call will land on disk, for the permission layer to judge
    /// before the call runs. Null for tools that do not take a path.
    /// </summary>
    public static string? ResolveApprovalTarget(string toolName, string argumentsJson, LocalToolOptions options)
    {
        using var doc = ParseArgs(argumentsJson);
        return FileToolset.ResolveApprovalTarget(
            toolName, ReadArgString(doc?.RootElement, "path"), options.WorkspaceRoot);
    }

    private static string ExecuteReadFile(string argumentsJson, LocalToolOptions options, string? approvedPath, CancellationToken ct)
    {
        using var doc = ParseArgs(argumentsJson);
        var root = doc?.RootElement;
        var path = ReadArgString(root, "path");
        var offset = ReadArgInt(root, "offset");
        var limit = ReadArgInt(root, "limit");
        return SerializeToolResult(FileToolset.ReadFile(path, offset, limit, options.DeniedPathPrefixList, options.WorkspaceRoot, ct, approvedPath));
    }

    private static string ExecuteGlob(string argumentsJson, LocalToolOptions options, string? approvedPath, CancellationToken ct)
    {
        using var doc = ParseArgs(argumentsJson);
        var root = doc?.RootElement;
        var pattern = ReadArgString(root, "pattern");
        var path = ReadArgString(root, "path");
        var limit = ReadArgInt(root, "limit");
        return SerializeToolResult(FileToolset.Glob(pattern, path, limit, options.DeniedPathPrefixList, options.WorkspaceRoot, ct, approvedPath));
    }

    private static string ExecuteGrep(string argumentsJson, LocalToolOptions options, string? approvedPath, CancellationToken ct)
    {
        using var doc = ParseArgs(argumentsJson);
        var root = doc?.RootElement;
        var pattern = ReadArgString(root, "pattern");
        var path = ReadArgString(root, "path");
        var glob = ReadArgString(root, "glob");
        var ignoreCase = ReadArgBool(root, "ignore_case");
        var max = ReadArgInt(root, "max_matches");
        var literal = ReadArgBool(root, "literal");
        var context = ReadArgInt(root, "context");
        return SerializeToolResult(FileToolset.Grep(
            pattern, path, glob, ignoreCase, max, options.DeniedPathPrefixList, options.WorkspaceRoot, ct,
            literal, context, approvedPath));
    }

    private static JsonDocument? ParseArgs(string argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson)) return null;
        try { return JsonDocument.Parse(argumentsJson); }
        catch (JsonException) { return null; }
    }

    private static string? ReadArgString(JsonElement? root, string name) =>
        root is { ValueKind: JsonValueKind.Object } e
        && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static int? ReadArgInt(JsonElement? root, string name) =>
        root is { ValueKind: JsonValueKind.Object } e
        && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
        && v.TryGetInt32(out var i)
            ? i
            : null;

    private static bool ReadArgBool(JsonElement? root, string name) =>
        root is { ValueKind: JsonValueKind.Object } e
        && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static readonly HashSet<string> MolaTopics = ["general", "news", "finance", "paper", "technology"];
    private static readonly HashSet<string> MolaTimeRanges = ["day", "week", "month", "year"];

    private static IReadOnlyList<MolaSearchQuery> ParseMolaSearchQueries(string argumentsJson)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
        var root = doc.RootElement;
        var queries = new List<MolaSearchQuery>();

        static string? Pick(string? value, HashSet<string> allowed) =>
            value?.Trim().ToLowerInvariant() is { } v && allowed.Contains(v) ? v : null;

        if (root.TryGetProperty("queries", out var array) && array.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    if (!string.IsNullOrWhiteSpace(item.GetString()))
                        queries.Add(new MolaSearchQuery(item.GetString()!.Trim(), null, null, null, false));
                }
                else if (item.ValueKind == JsonValueKind.Object && ReadString(item, "query") is { } query
                         && !string.IsNullOrWhiteSpace(query))
                {
                    var country = ReadString(item, "country")?.Trim().ToLowerInvariant();
                    queries.Add(new MolaSearchQuery(
                        query.Trim(),
                        Pick(ReadString(item, "topic"), MolaTopics),
                        Pick(ReadString(item, "time_range"), MolaTimeRanges),
                        string.IsNullOrEmpty(country) ? null : country,
                        item.TryGetProperty("include_images", out var images) && images.ValueKind == JsonValueKind.True));
                }

                if (queries.Count >= MaxSearchQueries) break;
            }
        }

        if (queries.Count == 0 && ReadString(root, "query") is { } legacy && !string.IsNullOrWhiteSpace(legacy))
            queries.Add(new MolaSearchQuery(legacy.Trim(), null, null, null, false));

        if (queries.Count == 0)
            throw new InvalidOperationException("search_web requires queries[0].query or query.");

        return queries.DistinctBy(q => q.Query, StringComparer.OrdinalIgnoreCase).Take(MaxSearchQueries).ToArray();
    }

    /// <summary>
    /// Runs the call through MolaGPT's account search and hands back the same shape the
    /// other providers produce, so citation numbering and the search cards work unchanged.
    /// Signed out, expired and out-of-allowance all come back as a tool error whose text
    /// tells the user what to do — the model relays it instead of retrying.
    /// </summary>
    private static async Task<string> SearchMolaAccountAsync(
        string argumentsJson,
        LocalToolOptions options,
        MolaAccountSearchClient? client,
        CancellationToken ct)
    {
        if (client is null || !client.IsSignedIn)
            return SerializeToolResult(new { success = false, error = MolaAccountSearchClient.NotSignedInMessage });

        var queries = ParseMolaSearchQueries(argumentsJson);
        var snippetMax = options.SearchSnippetMaxCharacters > 0
            ? options.SearchSnippetMaxCharacters
            : MaxSearchSnippetCharacters;
        MolaAccountSearchResponse response;
        try
        {
            response = await client.SearchAsync(queries, Math.Clamp(options.SearchMaxResults, 1, 6), snippetMax, ct)
                .ConfigureAwait(false);
        }
        catch (MolaSearchException ex)
        {
            return SerializeToolResult(new { success = false, error = ex.Message });
        }

        var mapped = new List<object>();
        var allQueriesFailed = true;
        foreach (var query in response.Queries.EnumerateArray())
        {
            var results = new List<object>();
            if (query.TryGetProperty("results", out var hits) && hits.ValueKind == JsonValueKind.Array)
            {
                foreach (var hit in hits.EnumerateArray())
                {
                    var url = ReadString(hit, "url");
                    if (string.IsNullOrWhiteSpace(url)) continue;
                    var entry = new Dictionary<string, object?>
                    {
                        ["title"] = ReadString(hit, "title") ?? url,
                        ["url"] = url,
                        ["snippet"] = TrimSnippet(ReadString(hit, "snippet"), options)
                    };
                    if (ReadString(hit, "published_date") is { Length: > 0 } published)
                        entry["published_date"] = published;
                    results.Add(entry);
                }
            }

            var item = new Dictionary<string, object?>
            {
                ["query"] = ReadString(query, "query") ?? string.Empty,
                ["provider"] = "molagpt",
                ["results"] = results
            };
            if (query.TryGetProperty("images", out var images) && images.ValueKind == JsonValueKind.Array)
                item["images"] = images.Clone();
            var error = ReadString(query, "error");
            if (!string.IsNullOrWhiteSpace(error))
                item["error"] = error;
            if (string.IsNullOrWhiteSpace(error) || results.Count > 0)
                allQueriesFailed = false;
            mapped.Add(item);
        }

        return SerializeToolResult(new
        {
            success = !(mapped.Count > 0 && allQueriesFailed),
            error = mapped.Count > 0 && allQueriesFailed ? "搜索服务暂时不可用，请稍后重试。" : null,
            source = "local_search_web",
            provider = "molagpt",
            queries = mapped
        });
    }

    private static async Task<string> SearchWebAsync(
        string argumentsJson,
        LocalToolOptions options,
        HttpClient http,
        CancellationToken ct,
        MolaAccountSearchClient? accountSearch = null)
    {
        if (NormalizeSearchProvider(options.SearchProvider) == "molagpt")
            return await SearchMolaAccountAsync(argumentsJson, options, accountSearch, ct).ConfigureAwait(false);

        if (BuiltinWebSearch.TryParseProviderId(options.SearchProvider, out _))
            return SerializeToolResult(new
            {
                success = false,
                source = "local_search_web",
                error = "已启用模型内置搜索，无法使用其他搜索服务。"
            });

        var queries = ParseSearchQueries(argumentsJson);
        var provider = NormalizeSearchProvider(options.SearchProvider);

        // Provider-specific concurrency budgets (see research notes):
        //   tavily/exa: 5 in flight is well within published per-minute caps.
        //   duckduckgo: HTML scraping; community consensus is ~5-10 req/min before
        //   IP throttling kicks in, so we serialize and stagger.
        var maxConcurrency = provider switch
        {
            "tavily" or "exa" or "deepseek" => Math.Min(5, queries.Count),
            _ => 1
        };
        var interQueryDelay = provider == "duckduckgo" && queries.Count > 1
            ? TimeSpan.FromMilliseconds(1500)
            : TimeSpan.Zero;

        using var gate = new SemaphoreSlim(maxConcurrency, maxConcurrency);
        var tasks = new Task<object>[queries.Count];
        for (var i = 0; i < queries.Count; i++)
        {
            var index = i;
            var query = queries[i];
            tasks[i] = RunOneSearchAsync(index, query, provider, options, http, gate, interQueryDelay, ct);
        }

        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        return SerializeToolResult(new
        {
            success = true,
            source = "local_search_web",
            provider,
            queries = results
        });
    }

    private static async Task<object> RunOneSearchAsync(
        int index,
        string query,
        string provider,
        LocalToolOptions options,
        HttpClient http,
        SemaphoreSlim gate,
        TimeSpan interQueryDelay,
        CancellationToken ct)
    {
        // Stagger the start of each DDG request so we don't fire two HTTP
        // connections in the same 100ms window — even with a semaphore of 1
        // the requests would otherwise back up tightly when the previous one
        // finishes.
        if (interQueryDelay > TimeSpan.Zero && index > 0)
        {
            try { await Task.Delay(interQueryDelay * index, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
        }

        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var hits = await SearchWithConfiguredProviderAsync(query, options, http, ct).ConfigureAwait(false);
            return new
            {
                query,
                provider,
                results = hits
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new
            {
                query,
                provider,
                results = Array.Empty<object>(),
                error = ex.Message
            };
        }
        finally
        {
            gate.Release();
        }
    }

    private static async Task<string> ScrapeWebPageAsync(
        string argumentsJson,
        LocalToolOptions localOptions,
        HttpClient http,
        CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
        var root = doc.RootElement;
        var action = ReadString(root, "action") ?? "scrape";
        if (!action.Equals("scrape", StringComparison.OrdinalIgnoreCase))
        {
            return SerializeToolResult(new
            {
                success = false,
                error = "Local BYOK web_fetch currently supports only action=scrape."
            });
        }

        var rawUrl = ReadString(root, "url");
        if (string.IsNullOrWhiteSpace(rawUrl)
            || !Uri.TryCreate(rawUrl, UriKind.Absolute, out var url)
            || url.Scheme is not ("http" or "https"))
        {
            return SerializeToolResult(new
            {
                success = false,
                error = "A valid http/https url is required."
            });
        }

        var maxChars = localOptions.WebPageMaxCharacters > 0
            ? localOptions.WebPageMaxCharacters
            : MaxPageCharacters;
        if (root.TryGetProperty("options", out var options)
            && options.ValueKind == JsonValueKind.Object
            && options.TryGetProperty("maxCharacters", out var maxNode)
            && maxNode.ValueKind == JsonValueKind.Number
            && maxNode.TryGetInt32(out var parsed))
        {
            maxChars = Math.Clamp(parsed, 1000, 30000);
        }

        var fetchProvider = localOptions.FetchProvider?.Trim().ToLowerInvariant();
        if (fetchProvider == "deepseek")
            return await FetchDeepSeekAsync(url, maxChars, localOptions, http, ct).ConfigureAwait(false);
        if (fetchProvider == "tavily")
            return await FetchTavilyAsync(url, maxChars, localOptions, http, ct).ConfigureAwait(false);
        if (fetchProvider == "exa")
            return await FetchExaAsync(url, maxChars, localOptions, http, ct).ConfigureAwait(false);

        string html;
        bool cut;
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            timeout.CancelAfter(PageFetchTimeout);
            try
            {
                using var resp = await PublicHttp.GetAsync(url, req =>
                {
                    req.Headers.TryAddWithoutValidation("User-Agent", UserAgentProvider.FixedUa);
                    req.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,text/plain;q=0.9,*/*;q=0.8");
                }, timeout.Token).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                (html, cut) = await PublicHttp.ReadTextAsync(resp.Content, MaxPageBytes, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return SerializeToolResult(new
                {
                    success = false,
                    error = $"读取网页超时（{(int)PageFetchTimeout.TotalSeconds} 秒）。"
                });
            }
        }
        var title = ExtractTitle(html);
        var links = ExtractLinks(html, url).Take(20).ToArray();
        var text = HtmlToText(html);
        if (text.Length > maxChars || cut)
            text = text[..Math.Min(text.Length, maxChars)] + "\n[content truncated]";

        return SerializeToolResult(new
        {
            success = true,
            source = "local_web_fetch",
            action = "scrape",
            url = url.ToString(),
            title,
            content = text,
            links
        });
    }

    private static async Task<string> SendTextAsync(HttpClient http, HttpRequestMessage req, CancellationToken ct)
    {
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<object>> SearchWithConfiguredProviderAsync(
        string query,
        LocalToolOptions options,
        HttpClient http,
        CancellationToken ct)
    {
        return NormalizeSearchProvider(options.SearchProvider) switch
        {
            "tavily" => await SearchTavilyAsync(query, options, http, ct).ConfigureAwait(false),
            "exa" => await SearchExaAsync(query, options, http, ct).ConfigureAwait(false),
            "deepseek" => await SearchDeepSeekAsync(query, options, http, ct).ConfigureAwait(false),
            _ => await SearchDuckDuckGoAsync(query, options, http, ct).ConfigureAwait(false)
        };
    }

    private static async Task<IReadOnlyList<object>> SearchDuckDuckGoAsync(
        string query,
        LocalToolOptions options,
        HttpClient http,
        CancellationToken ct)
    {
        var url = "https://html.duckduckgo.com/html/?q=" + Uri.EscapeDataString(query);
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgentProvider.FixedUa);
        req.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml");
        var html = await SendTextAsync(http, req, ct).ConfigureAwait(false);
        return ParseDuckDuckGoResults(html).Take(options.SearchMaxResults).ToArray();
    }

    private static async Task<IReadOnlyList<object>> SearchTavilyAsync(
        string query,
        LocalToolOptions options,
        HttpClient http,
        CancellationToken ct)
    {
        var apiKey = RequireApiKey(options, "Tavily");
        var endpoint = CombineEndpoint(options.SearchBaseUrl, "https://api.tavily.com", "search");
        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
        req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + apiKey);
        req.Content = JsonContent.Create(new
        {
            query,
            search_depth = "basic",
            max_results = options.SearchMaxResults,
            include_answer = false,
            include_raw_content = false
        });

        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
        if (!doc.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
            return Array.Empty<object>();

        return results.EnumerateArray()
            .Take(options.SearchMaxResults)
            .Select(result => new
            {
                title = ReadString(result, "title") ?? ReadString(result, "url") ?? "Untitled",
                url = ReadString(result, "url") ?? string.Empty,
                snippet = TrimSnippet(ReadString(result, "content"), options),
                // Only the news topic carries one; null is normal, not a parse failure.
                published_date = ReadString(result, "published_date")
            })
            .Where(item => !string.IsNullOrWhiteSpace(item.url))
            .Cast<object>()
            .ToArray();
    }

    private static async Task<IReadOnlyList<object>> SearchExaAsync(
        string query,
        LocalToolOptions options,
        HttpClient http,
        CancellationToken ct)
    {
        var apiKey = RequireApiKey(options, "Exa");
        var endpoint = CombineEndpoint(options.SearchBaseUrl, "https://api.exa.ai", "search");
        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
        req.Headers.TryAddWithoutValidation("x-api-key", apiKey);
        req.Content = JsonContent.Create(new
        {
            query,
            numResults = options.SearchMaxResults,
            contents = new { text = true }
        });

        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
        if (!doc.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
            return Array.Empty<object>();

        return results.EnumerateArray()
            .Take(options.SearchMaxResults)
            .Select(result => new
            {
                title = ReadString(result, "title") ?? ReadString(result, "url") ?? "Untitled",
                url = ReadString(result, "url") ?? string.Empty,
                snippet = TrimSnippet(ReadString(result, "text"), options),
                published_date = ReadString(result, "publishedDate")
            })
            .Where(item => !string.IsNullOrWhiteSpace(item.url))
            .Cast<object>()
            .ToArray();
    }

    /// <summary>
    /// DeepSeek 的 <c>POST /v1/tools/search</c>：一条查询一次请求，服务端已把结果
    /// rerank 好并写好 <c>summary</c>。按成功请求计费（5 元 / 1000 次），
    /// <c>count</c> 只影响一次请求带回几条，不额外加价。
    /// </summary>
    private static async Task<IReadOnlyList<object>> SearchDeepSeekAsync(
        string query,
        LocalToolOptions options,
        HttpClient http,
        CancellationToken ct)
    {
        var queryLength = 0;
        foreach (var _ in query.EnumerateRunes())
            if (++queryLength > 128)
                throw new InvalidOperationException("搜索词不能超过 128 个字符。");
        var apiKey = RequireApiKey(options, "DeepSeek");
        using var req = new HttpRequestMessage(HttpMethod.Post, DeepSeekToolEndpoint(options.SearchBaseUrl, "search"));
        req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + apiKey);
        req.Content = JsonContent.Create(new
        {
            query,
            count = options.SearchMaxResults,
            // 正文留给 web_fetch：这里带回全文会把一轮上下文塞满。
            need_content = false
        });

        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        await EnsureDeepSeekSuccessAsync(resp, ct).ConfigureAwait(false);
        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
        if (!doc.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
            return Array.Empty<object>();

        return results.EnumerateArray()
            .Take(options.SearchMaxResults)
            .Select(result => new
            {
                title = ReadString(result, "title") ?? ReadString(result, "url") ?? "Untitled",
                url = ReadString(result, "url") ?? string.Empty,
                // summary 是服务端写好的摘要，比截断的 snippet 更适合直接读。
                snippet = TrimSnippet(ReadString(result, "summary") ?? ReadString(result, "snippet"), options),
                published_date = ReadString(result, "date"),
                site_name = ReadString(result, "site_name")
            })
            .Where(item => !string.IsNullOrWhiteSpace(item.url))
            .Cast<object>()
            .ToArray();
    }

    /// <summary>
    /// DeepSeek 的 <c>POST /v1/tools/fetch</c>：服务端取页并转成 Markdown。
    /// 返回结构和本机抓取保持一致，调用方（工具桥、转录里的工具卡片）不用改。
    /// </summary>
    private static async Task<string> FetchDeepSeekAsync(
        Uri url,
        int maxChars,
        LocalToolOptions options,
        HttpClient http,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(options.FetchApiKey))
            throw new InvalidOperationException("未配置 DeepSeek API Key，无法读取网页。");

        using var req = new HttpRequestMessage(HttpMethod.Post, DeepSeekToolEndpoint(options.FetchBaseUrl, "fetch"));
        req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + options.FetchApiKey);
        req.Content = JsonContent.Create(new { url = url.ToString() });

        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        await EnsureDeepSeekSuccessAsync(resp, ct).ConfigureAwait(false);
        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);

        var title = ReadString(doc.RootElement, "title") ?? url.ToString();
        var content = ReadString(doc.RootElement, "content") ?? string.Empty;
        if (content.Length > maxChars)
            content = content[..maxChars] + "\n[content truncated]";

        return SerializeToolResult(new
        {
            success = true,
            source = "local_web_fetch",
            action = "scrape",
            url = url.ToString(),
            title,
            content,
            // 服务端只回正文，不回链接清单；空数组比缺字段更容易让模型理解。
            links = Array.Empty<string>()
        });
    }

    private static async Task<string> FetchTavilyAsync(
        Uri url,
        int maxChars,
        LocalToolOptions options,
        HttpClient http,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(options.FetchApiKey))
            throw new InvalidOperationException("未配置 Tavily API Key，无法读取网页。");

        var endpoint = CombineEndpoint(options.FetchBaseUrl, "https://api.tavily.com", "extract");
        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
        req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + options.FetchApiKey);
        req.Content = JsonContent.Create(new
        {
            urls = url.ToString(),
            extract_depth = "basic",
            format = "markdown"
        });

        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        await EnsureExternalFetchSuccessAsync(resp, "Tavily", ct).ConfigureAwait(false);
        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);

        if (doc.RootElement.TryGetProperty("results", out var results)
            && results.ValueKind == JsonValueKind.Array
            && results.GetArrayLength() > 0)
        {
            var first = results[0];
            var content = ReadString(first, "raw_content") ?? string.Empty;
            var title = ReadString(first, "title") ?? ExtractMarkdownHeading(content) ?? url.ToString();
            if (content.Length > maxChars)
                content = content[..maxChars] + "\n[content truncated]";

            return SerializeToolResult(new
            {
                success = true,
                source = "local_web_fetch",
                action = "scrape",
                url = url.ToString(),
                title,
                content,
                links = Array.Empty<string>()
            });
        }

        string? failedReason = null;
        if (doc.RootElement.TryGetProperty("failed_results", out var failed)
            && failed.ValueKind == JsonValueKind.Array
            && failed.GetArrayLength() > 0)
        {
            failedReason = ReadString(failed[0], "error");
        }

        throw new InvalidOperationException(string.IsNullOrWhiteSpace(failedReason)
            ? "页面无法读取。"
            : $"页面无法读取：{failedReason}");
    }

    private static async Task<string> FetchExaAsync(
        Uri url,
        int maxChars,
        LocalToolOptions options,
        HttpClient http,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(options.FetchApiKey))
            throw new InvalidOperationException("未配置 Exa API Key，无法读取网页。");

        var endpoint = CombineEndpoint(options.FetchBaseUrl, "https://api.exa.ai", "contents");
        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
        req.Headers.TryAddWithoutValidation("x-api-key", options.FetchApiKey);
        req.Content = JsonContent.Create(new
        {
            urls = new[] { url.ToString() },
            text = new { maxCharacters = maxChars }
        });

        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        await EnsureExternalFetchSuccessAsync(resp, "Exa", ct).ConfigureAwait(false);
        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);

        if (doc.RootElement.TryGetProperty("results", out var results)
            && results.ValueKind == JsonValueKind.Array
            && results.GetArrayLength() > 0)
        {
            var first = results[0];
            var content = ReadString(first, "text") ?? string.Empty;
            if (!string.IsNullOrEmpty(content))
            {
                var title = ReadString(first, "title") ?? url.ToString();
                if (content.Length > maxChars)
                    content = content[..maxChars] + "\n[content truncated]";

                return SerializeToolResult(new
                {
                    success = true,
                    source = "local_web_fetch",
                    action = "scrape",
                    url = url.ToString(),
                    title,
                    content,
                    links = Array.Empty<string>()
                });
            }
        }

        string? errorTag = null;
        if (doc.RootElement.TryGetProperty("statuses", out var statuses)
            && statuses.ValueKind == JsonValueKind.Array
            && statuses.GetArrayLength() > 0
            && statuses[0].TryGetProperty("error", out var errorObj)
            && errorObj.ValueKind == JsonValueKind.Object)
        {
            errorTag = ReadString(errorObj, "tag");
        }

        var message = errorTag?.Trim().ToUpperInvariant() switch
        {
            "CRAWL_NOT_FOUND" or "SOURCE_NOT_AVAILABLE" => "页面无法访问（可能已删除或需要登录）。",
            "CRAWL_TIMEOUT" or "CRAWL_LIVECRAWL_TIMEOUT" => "读取超时，请稍后重试。",
            "UNSUPPORTED_URL" => "不支持读取该链接。",
            _ => "页面无法读取。"
        };
        throw new InvalidOperationException(message);
    }

    private static string? ExtractMarkdownHeading(string markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return null;
        foreach (var rawLine in markdown.AsSpan().EnumerateLines())
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith("# ", StringComparison.Ordinal))
            {
                var heading = line[2..].Trim();
                return heading.Length > 0 ? heading.ToString() : null;
            }
            break;
        }
        return null;
    }

    private static async Task EnsureExternalFetchSuccessAsync(
        HttpResponseMessage resp,
        string providerName,
        CancellationToken ct)
    {
        if (resp.IsSuccessStatusCode) return;

        string? detail = null;
        try
        {
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(body))
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("error", out var err))
                {
                    detail = err.ValueKind == JsonValueKind.String
                        ? err.GetString()
                        : err.ValueKind == JsonValueKind.Object ? ReadString(err, "message") : null;
                }
                else if (doc.RootElement.TryGetProperty("detail", out var d))
                {
                    detail = d.ValueKind == JsonValueKind.String
                        ? d.GetString()
                        : d.ValueKind == JsonValueKind.Object ? ReadString(d, "error") : null;
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
        }

        var status = (int)resp.StatusCode;
        var hint = status switch
        {
            401 => $"{providerName} API Key 无效。",
            402 or 432 or 433 => $"{providerName} 账户额度不足。",
            429 => "请求过于频繁，请稍后重试。",
            >= 500 => $"{providerName} 服务异常，请稍后重试。",
            _ => $"{providerName} 接口返回错误。"
        };

        throw new InvalidOperationException(string.IsNullOrWhiteSpace(detail)
            ? $"{hint}（HTTP {status}）"
            : $"{hint}（HTTP {status}）{detail}");
    }

    /// <summary>
    /// DeepSeek 的工具接口在 <c>/v1/tools/</c> 下。用户把 Base URL 填成
    /// <c>https://api.deepseek.com</c> 或带上 <c>/v1</c> 都该能用，所以这里不让
    /// <c>v1</c> 出现两次。
    /// </summary>
    private static Uri DeepSeekToolEndpoint(string? baseUrl, string tool)
    {
        var root = (string.IsNullOrWhiteSpace(baseUrl) ? "https://api.deepseek.com" : baseUrl.Trim()).TrimEnd('/');
        return new Uri(root.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
            ? $"{root}/tools/{tool}"
            : $"{root}/v1/tools/{tool}");
    }

    /// <summary>
    /// 把 DeepSeek 的 OpenAI 风格错误摊平成一句中文：抓取失败大多是「站点不允许」
    /// 或「页面打不开」，带着状态码的一整段 JSON 对模型没有帮助。
    /// </summary>
    private static async Task EnsureDeepSeekSuccessAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        if (resp.IsSuccessStatusCode) return;

        string? message = null;
        string? code = null;
        try
        {
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(body))
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
                {
                    message = ReadString(error, "message");
                    code = ReadString(error, "code");
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            // 非 JSON 的错误页：状态码本身已经足够说明问题。
        }

        var status = (int)resp.StatusCode;
        var hint = code?.Trim().ToLowerInvariant() switch
        {
            "url_not_allowed" => "该网站不允许读取。",
            "url_not_accessible" => "页面无法访问（可能已删除或需要登录）。",
            "unavailable" => "DeepSeek 暂时不可用，请稍后重试。",
            _ => status switch
            {
                401 => "DeepSeek API Key 无效。",
                402 => "DeepSeek 账户余额不足。",
                403 => "该网站不允许读取。",
                404 => "页面无法访问（可能已删除或需要登录）。",
                408 => "读取超时，请稍后重试。",
                413 => "页面过大，无法读取。",
                429 => "请求过于频繁，请稍后重试。",
                >= 500 => "DeepSeek 服务异常，请稍后重试。",
                _ => "DeepSeek 接口返回错误。"
            }
        };

        throw new InvalidOperationException(string.IsNullOrWhiteSpace(message)
            ? $"{hint}（HTTP {status}）"
            : $"{hint}（HTTP {status}）{message}");
    }

    /// <summary>
    /// Cuts a search hit's text down to <see cref="MaxSearchSnippetCharacters"/>
    /// (or whatever the turn configured). The marker is left in on purpose: the
    /// model needs to see that there is more behind the URL, or it will treat a
    /// clipped page as the whole story.
    /// </summary>
    private static string TrimSnippet(string? text, LocalToolOptions options)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;

        var max = options.SearchSnippetMaxCharacters > 0
            ? options.SearchSnippetMaxCharacters
            : MaxSearchSnippetCharacters;
        return text.Length <= max
            ? text
            : text[..max] + "\n[snippet truncated — use web_fetch on this url to read the full page]";
    }

    private static string RequireApiKey(LocalToolOptions options, string providerName)
    {
        if (!string.IsNullOrWhiteSpace(options.SearchApiKey))
            return options.SearchApiKey!;

        throw new InvalidOperationException($"{providerName} search requires an API key in Settings > Web Search.");
    }

    private static Uri CombineEndpoint(string? baseUrl, string defaultBaseUrl, string relative)
    {
        var root = string.IsNullOrWhiteSpace(baseUrl) ? defaultBaseUrl : baseUrl.Trim();
        if (!root.EndsWith("/", StringComparison.Ordinal)) root += "/";
        return new Uri(new Uri(root), relative);
    }

    private static string NormalizeSearchProvider(string? provider) =>
        string.IsNullOrWhiteSpace(provider)
            ? "duckduckgo"
            : BuiltinWebSearch.TryParseProviderId(provider, out var builtin)
                ? BuiltinWebSearch.ProviderId(builtin)
                : provider.Trim().ToLowerInvariant() switch
                {
                    "molagpt" => "molagpt",
                    "tavily" => "tavily",
                    "exa" => "exa",
                    "deepseek" => "deepseek",
                    _ => "duckduckgo"
                };

    private static IReadOnlyList<string> ParseSearchQueries(string argumentsJson)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
        var root = doc.RootElement;
        var queries = new List<string>();

        if (root.TryGetProperty("queries", out var queryArray) && queryArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in queryArray.EnumerateArray())
            {
                var query = item.ValueKind == JsonValueKind.String
                    ? item.GetString()
                    : ReadString(item, "query");
                if (!string.IsNullOrWhiteSpace(query))
                    queries.Add(query!.Trim());
                if (queries.Count >= MaxSearchQueries) break;
            }
        }

        if (queries.Count == 0)
        {
            var legacy = ReadString(root, "query");
            if (!string.IsNullOrWhiteSpace(legacy))
                queries.Add(legacy!.Trim());
        }

        if (queries.Count == 0)
            throw new InvalidOperationException("search_web requires queries[0].query or query.");

        return queries.Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxSearchQueries).ToArray();
    }

    private static IReadOnlyList<object> ParseDuckDuckGoResults(string html)
    {
        var list = new List<object>();
        foreach (Match match in DuckResultRegex().Matches(html))
        {
            var href = WebUtility.HtmlDecode(match.Groups["href"].Value);
            var title = CleanInlineText(match.Groups["title"].Value);
            var snippet = CleanInlineText(match.Groups["snippet"].Value);
            var url = NormalizeDuckDuckGoUrl(href);
            if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(title)) continue;
            list.Add(new { title, url, snippet });
        }
        return list;
    }

    private static string NormalizeDuckDuckGoUrl(string href)
    {
        // Protocol-relative first. DDG hands back "//duckduckgo.com/l/?uddg=<target>",
        // which is not an absolute URI, so the redirect unwrapping below never ran and
        // every hit came back carrying a duckduckgo.com link. That was survivable while
        // the results were only prose for the model to read; it is not survivable as a
        // citation, where it would give every source the same site name and favicon.
        if (href.StartsWith("//", StringComparison.Ordinal)) href = "https:" + href;

        if (Uri.TryCreate(href, UriKind.Absolute, out var absolute)
            && absolute.Host.Contains("duckduckgo.com", StringComparison.OrdinalIgnoreCase))
        {
            var query = absolute.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
            foreach (var part in query)
            {
                var pieces = part.Split('=', 2);
                if (pieces.Length == 2 && pieces[0] == "uddg")
                    return Uri.UnescapeDataString(pieces[1].Replace('+', ' '));
            }
        }

        return href;
    }

    private static string ExtractTitle(string html)
    {
        var match = TitleRegex().Match(html);
        return match.Success ? CleanInlineText(match.Groups["title"].Value) : string.Empty;
    }

    private static IReadOnlyList<object> ExtractLinks(string html, Uri baseUri)
    {
        var links = new List<object>();
        foreach (Match match in LinkRegex().Matches(html))
        {
            var href = WebUtility.HtmlDecode(match.Groups["href"].Value);
            if (!Uri.TryCreate(baseUri, href, out var url)) continue;
            if (url.Scheme is not ("http" or "https")) continue;
            var label = CleanInlineText(match.Groups["label"].Value);
            if (string.IsNullOrWhiteSpace(label)) label = url.Host;
            links.Add(new { text = label, url = url.ToString() });
        }
        return links;
    }

    private static string HtmlToText(string html)
    {
        var text = ScriptStyleRegex().Replace(html, " ");
        text = TagRegex().Replace(text, " ");
        text = WebUtility.HtmlDecode(text);
        return DecodeUnicodeEscapes(WhitespaceRegex().Replace(text, " ").Trim());
    }

    private static string CleanInlineText(string value)
    {
        var text = TagRegex().Replace(value, " ");
        text = WebUtility.HtmlDecode(text);
        return DecodeUnicodeEscapes(WhitespaceRegex().Replace(text, " ").Trim());
    }

    private static string SerializeToolResult<T>(T value) =>
        JsonSerializer.Serialize(value, ToolResultJsonOptions);

    private static string DecodeUnicodeEscapes(string text)
    {
        if (string.IsNullOrEmpty(text)
            || (!text.Contains(@"\u", StringComparison.Ordinal)
                && !text.Contains(@"\U", StringComparison.Ordinal)))
        {
            return text;
        }

        return UnicodeEscapeRegex().Replace(text, match =>
        {
            var isLong = match.Groups["long"].Success;
            var hex = isLong ? match.Groups["long"].Value : match.Groups["short"].Value;
            try
            {
                var value = Convert.ToInt32(hex, 16);
                return isLong ? char.ConvertFromUtf32(value) : ((char)value).ToString();
            }
            catch (ArgumentException)
            {
                return match.Value;
            }
            catch (OverflowException)
            {
                return match.Value;
            }
            catch (FormatException)
            {
                return match.Value;
            }
        });
    }

    private static string? ReadString(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object
        && obj.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    [GeneratedRegex(@"<(script|style|noscript)\b[\s\S]*?</\1>", RegexOptions.IgnoreCase)]
    private static partial Regex ScriptStyleRegex();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex TagRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"\\(?:u(?<short>[0-9a-fA-F]{4})|U(?<long>[0-9a-fA-F]{8}))", RegexOptions.CultureInvariant)]
    private static partial Regex UnicodeEscapeRegex();

    [GeneratedRegex("<title[^>]*>(?<title>[\\s\\S]*?)</title>", RegexOptions.IgnoreCase)]
    private static partial Regex TitleRegex();

    [GeneratedRegex("<a[^>]+href=[\"'](?<href>[^\"']+)[\"'][^>]*>(?<label>[\\s\\S]*?)</a>", RegexOptions.IgnoreCase)]
    private static partial Regex LinkRegex();

    [GeneratedRegex("<a[^>]+class=[\"'][^\"']*result__a[^\"']*[\"'][^>]+href=[\"'](?<href>[^\"']+)[\"'][^>]*>(?<title>[\\s\\S]*?)</a>[\\s\\S]*?(?:<a[^>]+class=[\"'][^\"']*result__snippet[^\"']*[\"'][^>]*>|<div[^>]+class=[\"'][^\"']*result__snippet[^\"']*[\"'][^>]*>)(?<snippet>[\\s\\S]*?)(?:</a>|</div>)", RegexOptions.IgnoreCase)]
    private static partial Regex DuckResultRegex();
}
