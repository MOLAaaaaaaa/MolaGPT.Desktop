using MolaGPT.Core.Chat.LocalTools;
using MolaGPT.Core.Models;

namespace MolaGPT.Core.Chat.Tools;

public interface IChatToolHost
{
    Task<IReadOnlyList<object>> BuildToolDefinitionsAsync(
        ChatToolContext context,
        LocalToolOptions options,
        CancellationToken ct);

    Task<string> ExecuteAsync(
        string toolName,
        string argumentsJson,
        ChatToolContext context,
        LocalToolOptions options,
        CancellationToken ct);

    /// <summary>
    /// Executes a tool and optionally returns ephemeral visual observations
    /// (for example a window screenshot from Computer Use) separate from the
    /// persisted text output so base64 data never lands in session logs.
    /// </summary>
    async Task<ToolExecutionResult> ExecuteRichAsync(
        string toolName,
        string argumentsJson,
        ChatToolContext context,
        LocalToolOptions options,
        CancellationToken ct) =>
        new(await ExecuteAsync(toolName, argumentsJson, context, options, ct).ConfigureAwait(false));

    /// <summary>Presentation hints for the local agent, keyed by tool name. Tools
    /// without an entry are declared to the model directly.</summary>
    Task<IReadOnlyDictionary<string, AgentToolHints>> DescribeAgentToolsAsync(
        LocalToolOptions options,
        CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<string, AgentToolHints>>(
            new Dictionary<string, AgentToolHints>(StringComparer.Ordinal));
}

public sealed record ToolResultImage(string MimeType, string Base64Data);

public sealed record ToolExecutionResult(
    string Output,
    IReadOnlyList<ToolResultImage>? Images = null);

public sealed record ChatToolContext(
    ChatRequest Request,
    string ProviderId,
    string ModelId,
    bool ModelSupportsVision,
    IReadOnlyList<ProviderModel> ProviderModels,
    HttpClient? LocalHttpClient = null,
    Action<string>? ReportActivity = null,
    ComputerUse.ComputerUseTurn? DesktopTurn = null);
