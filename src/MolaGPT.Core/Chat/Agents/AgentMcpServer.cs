using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace MolaGPT.Core.Chat.Agents;

public sealed class AgentMcpEndpoint(string url, string token)
{
    private readonly Lock _gate = new();
    private AgentDispatch? _active;
    private TaskCompletionSource<AgentDispatch?>? _pending;
    public string Url => url;
    public IReadOnlyList<string> Tools { get; private set; } = [];
    public JsonObject Headers => new() { ["Authorization"] = "Bearer " + token };

    internal void Bind(AgentDispatch dispatch)
    {
        lock (_gate)
        {
            _active = dispatch;
            Tools = dispatch.Tools.Select(t => t.Name).ToArray();
            _pending?.TrySetResult(dispatch);
            _pending = null;
        }
    }

    internal void ApprovePlan(AgentDispatch? expected = null)
    {
        lock (_gate)
        {
            if (_active is not { } dispatch || expected is not null && dispatch != expected) return;
            dispatch.ApprovePlan();
            Tools = dispatch.Tools.Select(t => t.Name).ToArray();
        }
    }

    // The CLI has already started speaking. Hold calls until the UI attaches
    // the new turn, without ever sending them through its predecessor.
    internal void BeginReply(CancellationToken ct)
    {
        lock (_gate)
        {
            _active = null;
            _pending?.TrySetResult(null);
            var pending = _pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ct.Register(() => pending.TrySetResult(null));
        }
    }

    internal void Unbind(AgentDispatch? expected)
    {
        lock (_gate)
        {
            if (expected is not null && _active != expected) return;
            _active = null;
            _pending?.TrySetResult(null);
            _pending = null;
        }
    }

    internal ValueTask<AgentDispatch?> ResolveAsync()
    {
        lock (_gate) return _pending is { } pending ? new(pending.Task) : ValueTask.FromResult(_active);
    }
}

/// <summary>One loopback listener. A warm CLI keeps its token, but only an active turn can use it.</summary>
public sealed class AgentMcpServer : IDisposable
{
    private HttpListener? _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly Dictionary<string, AgentMcpEndpoint> _endpoints = new();
    private readonly ConcurrentDictionary<string, AgentMcpEndpoint> _tokens = new();
    private string? _url;

    public AgentMcpEndpoint Bind(string conversation, AgentDispatch dispatch)
    {
        if (_url is null)
        {
            using var socket = new TcpListener(IPAddress.Loopback, 0);
            socket.Start();
            var port = ((IPEndPoint)socket.LocalEndpoint).Port;
            socket.Stop();
            var url = $"http://127.0.0.1:{port}/mcp/";
            var listener = new HttpListener();
            listener.Prefixes.Add(url);
            try { listener.Start(); }
            catch { listener.Close(); throw; }
            _listener = listener;
            _url = url;
            _ = ListenAsync(listener, _stop.Token);
        }
        if (!_endpoints.TryGetValue(conversation, out var endpoint))
        {
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            _endpoints[conversation] = _tokens[token] = endpoint = new(_url, token);
        }
        endpoint.Bind(dispatch);
        return endpoint;
    }

    public void Unbind(string conversation, AgentDispatch? expected = null)
    {
        if (_endpoints.TryGetValue(conversation, out var endpoint)) endpoint.Unbind(expected);
    }

    private async Task ListenAsync(HttpListener listener, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
                _ = HandleAsync(await listener.GetContextAsync().ConfigureAwait(false), ct);
        }
        catch (Exception ex) when (ct.IsCancellationRequested && ex is HttpListenerException or ObjectDisposedException) { }
    }

    private async Task HandleAsync(HttpListenerContext context, CancellationToken ct)
    {
        var request = context.Request;
        using var response = context.Response;
        if (request.Headers["Origin"] is not null || request.Url?.AbsolutePath != "/mcp/" ||
            request.Headers["Authorization"] is not { } auth || !auth.StartsWith("Bearer ", StringComparison.Ordinal)
            || !_tokens.TryGetValue(auth[7..], out var endpoint)
            || await endpoint.ResolveAsync().ConfigureAwait(false) is not { } dispatch)
        {
            response.StatusCode = 403;
            return;
        }
        if (request.HttpMethod != "POST") { response.StatusCode = 405; return; }
        if (request.ContentLength64 > 1024 * 1024) { response.StatusCode = 413; return; }

        try
        {
            var message = await JsonSerializer.DeserializeAsync<JsonRpcMessage>(request.InputStream, McpJsonUtilities.DefaultOptions, ct)
                .ConfigureAwait(false);
            if (message is JsonRpcNotification) { response.StatusCode = 202; return; }
            if (message is not JsonRpcRequest) { response.StatusCode = 400; return; }

            await using var transport = new StreamableHttpServerTransport { Stateless = true };
            await using var server = McpServer.Create(transport, new McpServerOptions
            {
                ServerInfo = new() { Name = "molagpt", Version = "1" },
                ServerInstructions = dispatch.ServerInstructions,
                Handlers = new()
                {
                    ListToolsHandler = (_, _) => ValueTask.FromResult(new ListToolsResult
                    {
                        Tools = dispatch.ListedTools.Select(t => new Tool
                        {
                            Name = t.Name, Description = t.Description, InputSchema = t.Schema,
                            Annotations = new() { ReadOnlyHint = t.ReadOnly },
                            Meta = t.Name is "delegate_task" or "send_message" or "skill_lookup"
                                ? new JsonObject { ["anthropic/alwaysLoad"] = true } : null
                        }).ToList()
                    }),
                    CallToolHandler = async (call, token) =>
                    {
                        var p = call.Params!;
                        var result = await dispatch.CallAsync(p.Name, JsonSerializer.Serialize(p.Arguments ?? new Dictionary<string, JsonElement>()), token)
                            .ConfigureAwait(false);
                        return new CallToolResult
                        {
                            IsError = result.StartsWith("{\"error\":", StringComparison.Ordinal),
                            Content = [new TextContentBlock { Text = result }]
                        };
                    }
                }
            });
            response.ContentType = "text/event-stream";
            response.SendChunked = true;
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var run = server.RunAsync(lifetime.Token);
            try { await transport.HandlePostRequestAsync(message, response.OutputStream, lifetime.Token).ConfigureAwait(false); }
            finally
            {
                await lifetime.CancelAsync().ConfigureAwait(false);
                await run.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
        catch (Exception ex) when (ex is IOException or HttpListenerException or OperationCanceledException) { response.Abort(); }
        catch (Exception ex)
        {
            if (ex is not JsonException) Trace.TraceError("Agent MCP: {0}", ex);
            try { response.StatusCode = ex is JsonException ? 400 : 500; }
            catch (InvalidOperationException) { response.Abort(); }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener?.Close();
        _stop.Dispose();
        foreach (var endpoint in _endpoints.Values) endpoint.Unbind(null);
        _endpoints.Clear();
        _tokens.Clear();
    }
}
