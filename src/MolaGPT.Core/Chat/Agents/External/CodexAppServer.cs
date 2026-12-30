using DiagnosticLog = MolaGPT.Desktop.Services.DiagnosticLog;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MolaGPT.Core.Chat.Agents.External;

/// <summary>The JSON-RPC connection to one <c>codex app-server</c> process.</summary>
internal sealed class CodexAppServer : JsonRpcProcess
{
    public const string ClientName = "molagpt";

    private CodexAppServer(Process process, Action<string, JsonElement> onNotification,
        Func<string, JsonElement, CancellationToken, Task<JsonNode>> onRequest)
        : base("Codex", "codex", false, process, onNotification, onRequest) { }

    public string? Version { get; private set; }

    public static async Task<CodexAppServer> StartAsync(
        string executable,
        Action<string, JsonElement> onNotification,
        Func<string, JsonElement, CancellationToken, Task<JsonNode>> onRequest,
        CancellationToken ct)
    {
        var process = Process.Start(ExternalAgentLocator.StartInfo(executable, null, "app-server"))
            ?? throw new ExternalAgentException("无法启动 Codex。");
        DiagnosticLog.Write("codex", $"started pid={process.Id}");
        var server = new CodexAppServer(process, onNotification, onRequest);
        try
        {
            var hello = await server.CallAsync("initialize", new JsonObject
            {
                ["clientInfo"] = new JsonObject { ["name"] = ClientName, ["title"] = "MolaGPT", ["version"] = "1" },
                ["capabilities"] = new JsonObject { ["experimentalApi"] = true }
            }, ct).ConfigureAwait(false);
            // "molagpt/0.177.3 (Windows 11; x86_64) …"
            server.Version = hello.Str("userAgent")?.Split('/', 2).ElementAtOrDefault(1)?.Split(' ')[0];
            await server.WriteAsync(new JsonObject { ["method"] = "initialized" }).ConfigureAwait(false);
            return server;
        }
        catch
        {
            await server.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

}
