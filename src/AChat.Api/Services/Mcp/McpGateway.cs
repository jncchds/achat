using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace AChat.Api.Services.Mcp;

/// <summary>A tool as the server lists it (docs/mcp-book.md §3.2).</summary>
public sealed record McpToolInfo(
    string Name, string? Description, JsonElement InputSchema, bool ReadOnly, bool Destructive);

/// <summary>What a tool call returned: its text, and whether the server marked it an error.</summary>
public sealed record McpCallOutcome(string Content, bool IsError);

/// <summary>One open session with an MCP server. Dispose to close it.</summary>
public interface IMcpSession : IAsyncDisposable
{
    Task<IReadOnlyList<McpToolInfo>> ListToolsAsync(CancellationToken ct);
    Task<McpCallOutcome> CallToolAsync(string tool, JsonElement arguments, CancellationToken ct);
}

/// <summary>
/// Opens MCP client sessions. The only place AChat speaks MCP: an interface so tests use
/// an in-process fake instead of a server.
/// </summary>
public interface IMcpGateway
{
    Task<IMcpSession> ConnectAsync(string url, IReadOnlyDictionary<string, string>? headers, CancellationToken ct);
}

/// <summary>The official MCP C# SDK over HTTP (Streamable HTTP, falling back to SSE).</summary>
public sealed class McpGateway(ILoggerFactory loggers) : IMcpGateway
{
    public async Task<IMcpSession> ConnectAsync(
        string url, IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(url),
            Name = "achat",
            TransportMode = HttpTransportMode.AutoDetect,
            AdditionalHeaders = headers is { Count: > 0 } ? new Dictionary<string, string>(headers) : null,
            ConnectionTimeout = TimeSpan.FromSeconds(15),
        }, loggers);
        var client = await McpClient.CreateAsync(transport, new McpClientOptions
        {
            ClientInfo = new Implementation { Name = "achat", Version = "1.0" },
        }, loggers, ct);
        return new Session(client);
    }

    private sealed class Session(McpClient client) : IMcpSession
    {
        public async Task<IReadOnlyList<McpToolInfo>> ListToolsAsync(CancellationToken ct)
        {
            var tools = await client.ListToolsAsync(cancellationToken: ct);
            return tools.Select(t => t.ProtocolTool).Select(t => new McpToolInfo(
                t.Name,
                t.Description,
                t.InputSchema,
                t.Annotations?.ReadOnlyHint ?? false,
                // MCP's default for a tool without annotations is "may be destructive" unless read-only.
                !(t.Annotations?.ReadOnlyHint ?? false) && (t.Annotations?.DestructiveHint ?? true)))
                .ToList();
        }

        public async Task<McpCallOutcome> CallToolAsync(string tool, JsonElement arguments, CancellationToken ct)
        {
            var args = new Dictionary<string, object?>();
            if (arguments.ValueKind == JsonValueKind.Object)
                foreach (var p in arguments.EnumerateObject()) args[p.Name] = p.Value.Clone();
            var result = await client.CallToolAsync(tool, args, cancellationToken: ct);
            return new McpCallOutcome(RenderContent(result), result.IsError ?? false);
        }

        public ValueTask DisposeAsync() => client.DisposeAsync();
    }

    /// <summary>Text blocks as they are; other kinds as a short marker; structured content when there is no text.</summary>
    internal static string RenderContent(CallToolResult result)
    {
        var parts = new List<string>();
        foreach (var block in result.Content)
        {
            parts.Add(block switch
            {
                TextContentBlock t => t.Text,
                EmbeddedResourceBlock { Resource: TextResourceContents r } => r.Text,
                ImageContentBlock => "[image]",
                AudioContentBlock => "[audio]",
                ResourceLinkBlock l => $"[resource {l.Uri}]",
                _ => $"[{block.Type}]",
            });
        }
        if (parts.Count == 0 && result.StructuredContent is { } structured)
            parts.Add(structured.ToString());
        return string.Join("\n", parts);
    }
}
