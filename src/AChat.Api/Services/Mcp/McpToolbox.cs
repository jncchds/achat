using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using AChat.Core.Models;
using AChat.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace AChat.Api.Services.Mcp;

/// <summary>
/// Which MCP connections and tools a chat turn may use (docs/mcp-book.md §3.1), and the
/// per-turn object that runs the calls.
/// </summary>
public sealed partial class McpToolbox(
    AppDbContext db, IMcpGateway gateway, McpSecretProtector secrets,
    IConfiguration config, ILogger<McpToolbox> log)
{
    public int MaxToolRounds => Math.Max(0, config.GetValue("Mcp:MaxToolRounds", 3));
    private TimeSpan ToolTimeout => TimeSpan.FromSeconds(Math.Max(1, config.GetValue("Mcp:ToolTimeoutSeconds", 20)));
    private int MaxResultChars => Math.Max(200, config.GetValue("Mcp:MaxToolResultChars", 8000));

    /// <summary>
    /// True when a connection is in scope for <paramref name="userId"/>'s conversation with
    /// <paramref name="bot"/>: their own conversation-level connection, or a bot-level one
    /// when they are the owner or the owner opened it to others.
    /// </summary>
    public static bool InScope(McpConnection c, Bot bot, int userId) =>
        c.IsEnabled && c.BotId == bot.Id
        && (c.UserId == userId
            || (c.UserId is null && (bot.OwnerId == userId || c.AvailableToNonOwners)));

    /// <summary>
    /// The tools of a connection the model may call in this conversation: allowed by the
    /// connection, still listed by the server, and — on a bot-level connection used by
    /// someone other than the owner — never destructive.
    /// </summary>
    public static List<McpToolInfo> OfferedTools(McpConnection c, Bot bot, int userId)
    {
        var listed = ParseTools(c.ToolsJson);
        var nonOwnerOnBotLevel = c.UserId is null && bot.OwnerId != userId;
        return listed
            .Where(t => c.AllowedTools.Contains(t.Name))
            .Where(t => !(nonOwnerOnBotLevel && t.Destructive))
            .ToList();
    }

    public static List<McpToolInfo> ParseTools(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<List<McpToolInfo>>(json, JsonOptions) ?? []; }
        catch (JsonException) { return []; }
    }

    public static string SerializeTools(IEnumerable<McpToolInfo> tools) => JsonSerializer.Serialize(tools, JsonOptions);

    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>A function name every provider accepts (^[a-zA-Z0-9_-]{1,64}$).</summary>
    public static string SafeName(string name)
    {
        var s = UnsafeChars().Replace(name, "_");
        if (s.Length == 0) s = "tool";
        return s.Length <= 64 ? s : s[..64];
    }

    [GeneratedRegex("[^a-zA-Z0-9_-]")]
    private static partial Regex UnsafeChars();

    /// <summary>
    /// The tools for one turn, or null when nothing is in scope. Never throws: a connection
    /// whose headers can't be decrypted is skipped and noted.
    /// </summary>
    public async Task<McpTurnTools?> ForTurnAsync(Bot bot, int userId, List<string> notes, CancellationToken ct)
    {
        if (MaxToolRounds == 0) return null;
        var connections = await db.McpConnections.AsNoTracking()
            .Where(c => c.BotId == bot.Id && c.IsEnabled
                && (c.UserId == userId || (c.UserId == null && (bot.OwnerId == userId || c.AvailableToNonOwners))))
            .OrderBy(c => c.Id)
            .ToListAsync(ct);

        var entries = new List<McpTurnTools.Entry>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in connections.Where(c => InScope(c, bot, userId)))
        {
            var tools = OfferedTools(c, bot, userId);
            if (tools.Count == 0) continue;
            Dictionary<string, string>? headers;
            try { headers = secrets.Unprotect(c.HeadersEncrypted); }
            catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or JsonException)
            {
                notes.Add($"McpSkipped: '{c.Name}' headers could not be decrypted — re-enter them");
                continue;
            }
            foreach (var t in tools)
            {
                var name = SafeName(t.Name);
                if (!used.Add(name)) // two servers with the same tool name: prefix the later one
                {
                    name = SafeName($"c{c.Id}_{t.Name}");
                    if (!used.Add(name)) continue;
                }
                entries.Add(new McpTurnTools.Entry(name, c, headers, t));
            }
        }
        return entries.Count == 0 ? null : new McpTurnTools(entries, gateway, ToolTimeout, MaxResultChars, log);
    }
}

/// <summary>One call as recorded on the interaction (docs/mcp-book.md §3.3).</summary>
public sealed record McpToolCallRecord(
    int Round, int ConnectionId, string Connection, string Tool, string Arguments,
    int ResultChars, string? Result, string? Error, long Ms);

/// <summary>
/// The tools of one chat turn: the definitions offered to the model, and the calls. Sessions
/// are opened on first use and closed with the turn.
/// </summary>
public sealed class McpTurnTools : IAsyncDisposable
{
    public sealed record Entry(string Name, McpConnection Connection, IReadOnlyDictionary<string, string>? Headers, McpToolInfo Tool);

    private readonly Dictionary<string, Entry> _byName;
    private readonly Dictionary<int, IMcpSession> _sessions = new();
    private readonly IMcpGateway _gateway;
    private readonly TimeSpan _timeout;
    private readonly int _maxResultChars;
    private readonly ILogger _log;

    public IReadOnlyList<LlmToolDefinition> Definitions { get; }
    public List<McpToolCallRecord> Calls { get; } = [];

    internal McpTurnTools(List<Entry> entries, IMcpGateway gateway, TimeSpan timeout, int maxResultChars, ILogger log)
    {
        _byName = entries.ToDictionary(e => e.Name);
        _gateway = gateway;
        _timeout = timeout;
        _maxResultChars = maxResultChars;
        _log = log;
        Definitions = entries.Select(e => new LlmToolDefinition(
            e.Name,
            Describe(e),
            e.Tool.InputSchema.ValueKind == JsonValueKind.Object
                ? e.Tool.InputSchema
                : JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement.Clone()))
            .ToList();
    }

    private static string Describe(Entry e)
    {
        var d = string.IsNullOrWhiteSpace(e.Tool.Description) ? e.Tool.Name : e.Tool.Description.Trim();
        return $"{d} (from {e.Connection.Name})";
    }

    /// <summary>The connection name for a status line ("Looking at …").</summary>
    public string? ConnectionOf(string name) => _byName.GetValueOrDefault(name)?.Connection.Name;

    /// <summary>
    /// Runs one call. Never throws for a tool problem — the model gets an error result and
    /// the turn goes on; only a user stop propagates.
    /// </summary>
    public async Task<(string Content, bool IsError)> CallAsync(LlmToolCall call, int round, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        if (!_byName.TryGetValue(call.Name, out var entry))
            return Record(round, null, call, sw, null, $"There is no tool named {call.Name}.");
        if (call.Arguments is not { } args)
            return Record(round, entry, call, sw, null, $"The arguments of {call.Name} are not valid JSON. Call it again with a JSON object.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_timeout);
        try
        {
            if (!_sessions.TryGetValue(entry.Connection.Id, out var session))
            {
                session = await _gateway.ConnectAsync(entry.Connection.Url, entry.Headers, timeout.Token);
                _sessions[entry.Connection.Id] = session;
            }
            var outcome = await session.CallToolAsync(entry.Tool.Name, args, timeout.Token);
            var text = Clip(outcome.Content);
            return outcome.IsError
                ? Record(round, entry, call, sw, text, "The tool reported an error.")
                : Record(round, entry, call, sw, text, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return Record(round, entry, call, sw, null, $"{call.Name} timed out after {(int)_timeout.TotalSeconds} s.");
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "MCP tool {Tool} on connection {Connection} failed", entry.Tool.Name, entry.Connection.Id);
            return Record(round, entry, call, sw, null, $"{call.Name} failed: {ex.Message}");
        }
    }

    private string Clip(string text) =>
        text.Length <= _maxResultChars ? text : text[.._maxResultChars] + $"\n[… cut: {text.Length - _maxResultChars} more characters]";

    private (string, bool) Record(int round, Entry? entry, LlmToolCall call, Stopwatch sw, string? result, string? error)
    {
        Calls.Add(new McpToolCallRecord(
            round, entry?.Connection.Id ?? 0, entry?.Connection.Name ?? "", entry?.Tool.Name ?? call.Name,
            call.ArgumentsJson, result?.Length ?? 0, result, error, sw.ElapsedMilliseconds));
        // What the model sees: the result, or the error (with the result when the tool sent one).
        if (error is null) return (result ?? "", false);
        return (result is { Length: > 0 } ? $"{error}\n{result}" : error, true);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var s in _sessions.Values)
        {
            try { await s.DisposeAsync(); }
            catch (Exception ex) { _log.LogDebug(ex, "Closing an MCP session failed"); }
        }
        _sessions.Clear();
    }
}
