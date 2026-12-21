using AChat.Api.Dtos;
using AChat.Api.Services.Mcp;
using AChat.Core.Models;
using AChat.Infrastructure.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AChat.Api.Controllers;

/// <summary>
/// MCP connections (docs/mcp-book.md §3). Bot-level connections belong to the bot's owner;
/// conversation-level ones to the user whose conversation they serve. Anyone who can talk
/// to the bot sees their own connections and the bot-level ones open to them (without URL
/// or headers); nobody ever gets header values back.
/// </summary>
[ApiController]
[Authorize]
public class McpController(
    AppDbContext db, IMcpGateway gateway, McpSecretProtector secrets, IConfiguration config,
    ILogger<McpController> log) : ControllerBase
{
    private int _userId => int.Parse(User.FindFirst("sub")!.Value);
    private bool ConversationConnectionsAllowed => config.GetValue("Mcp:AllowConversationConnections", true);

    [HttpGet("api/bots/{botId:int}/mcp")]
    public async Task<ActionResult<McpConnectionsDto>> List(int botId, CancellationToken ct)
    {
        var bot = await UsableBotAsync(botId, ct);
        if (bot is null) return NotFound();
        var owner = bot.OwnerId == _userId;
        var rows = await db.McpConnections.AsNoTracking()
            .Where(c => c.BotId == botId
                && (c.UserId == _userId || (c.UserId == null && (owner || (c.AvailableToNonOwners && c.IsEnabled)))))
            .OrderBy(c => c.UserId != null).ThenBy(c => c.Id)
            .ToListAsync(ct);
        return Ok(new McpConnectionsDto(owner, ConversationConnectionsAllowed, rows.Select(c => ToDto(c, bot)).ToList()));
    }

    [HttpPost("api/bots/{botId:int}/mcp")]
    public async Task<ActionResult<McpConnectionDto>> Create(int botId, McpConnectionCreateRequest req, CancellationToken ct)
    {
        var bot = await UsableBotAsync(botId, ct);
        if (bot is null) return NotFound();
        var botLevel = req.Scope switch
        {
            "bot" => true,
            "conversation" => false,
            _ => (bool?)null,
        };
        if (botLevel is null) return BadRequest(new { message = "Scope must be \"bot\" or \"conversation\"." });
        if (botLevel.Value && bot.OwnerId != _userId)
            return BadRequest(new { message = "Only the bot's owner can add a connection for every conversation." });
        if (!botLevel.Value && !ConversationConnectionsAllowed)
            return BadRequest(new { message = "Connections for your own conversation are turned off on this server." });
        if (Validate(req.Name, req.Url, req.Headers) is { } problem) return BadRequest(new { message = problem });

        var now = DateTime.UtcNow;
        var c = new McpConnection
        {
            BotId = botId,
            UserId = botLevel.Value ? null : _userId,
            CreatedByUserId = _userId,
            Name = req.Name.Trim(),
            Url = req.Url.Trim(),
            HeadersEncrypted = secrets.Protect(CleanHeaders(req.Headers)),
            AvailableToNonOwners = botLevel.Value && req.AvailableToNonOwners,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.McpConnections.Add(c);
        await db.SaveChangesAsync(ct);
        // Try to list the tools straight away; a failure is shown on the connection, not an error.
        await RefreshToolsAsync(c, ct);
        return Ok(ToDto(c, bot));
    }

    [HttpPut("api/mcp/{id:int}")]
    public async Task<ActionResult<McpConnectionDto>> Update(int id, McpConnectionUpdateRequest req, CancellationToken ct)
    {
        var (c, bot) = await EditableAsync(id, ct);
        if (c is null || bot is null) return NotFound();
        var name = req.Name ?? c.Name;
        var url = req.Url ?? c.Url;
        if (Validate(name, url, req.Headers) is { } problem) return BadRequest(new { message = problem });

        var urlChanged = !string.Equals(url.Trim(), c.Url, StringComparison.Ordinal);
        c.Name = name.Trim();
        c.Url = url.Trim();
        if (req.Headers is not null) c.HeadersEncrypted = secrets.Protect(CleanHeaders(req.Headers));
        if (req.AvailableToNonOwners is { } open && c.UserId is null) c.AvailableToNonOwners = open;
        if (req.IsEnabled is { } enabled) c.IsEnabled = enabled;
        c.UpdatedAt = DateTime.UtcNow;
        if (urlChanged)
        {
            // Another server: its tools are unknown until listed, and nothing stays allowed.
            c.ToolsJson = null;
            c.AllowedTools = [];
            c.RefreshedAt = null;
        }
        await db.SaveChangesAsync(ct);
        if (urlChanged || req.Headers is not null) await RefreshToolsAsync(c, ct);
        return Ok(ToDto(c, bot));
    }

    [HttpDelete("api/mcp/{id:int}")]
    public async Task<IActionResult> Delete(int id, CancellationToken ct)
    {
        var (c, _) = await EditableAsync(id, ct);
        if (c is null) return NotFound();
        db.McpConnections.Remove(c);
        await db.SaveChangesAsync(ct);
        return NoContent();
    }

    /// <summary>Re-reads the server's tool list. Tools that disappeared are no longer allowed; new ones arrive disallowed.</summary>
    [HttpPost("api/mcp/{id:int}/refresh")]
    public async Task<ActionResult<McpConnectionDto>> Refresh(int id, CancellationToken ct)
    {
        var (c, bot) = await EditableAsync(id, ct);
        if (c is null || bot is null) return NotFound();
        var ok = await RefreshToolsAsync(c, ct);
        if (!ok) return BadRequest(new { message = c.LastError ?? "The server could not be reached." });
        return Ok(ToDto(c, bot));
    }

    [HttpPut("api/mcp/{id:int}/tools")]
    public async Task<ActionResult<McpConnectionDto>> SetTools(int id, McpToolsRequest req, CancellationToken ct)
    {
        var (c, bot) = await EditableAsync(id, ct);
        if (c is null || bot is null) return NotFound();
        var listed = McpToolbox.ParseTools(c.ToolsJson).Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        var unknown = req.Allowed.Where(n => !listed.Contains(n)).ToList();
        if (unknown.Count > 0)
            return BadRequest(new { message = $"The server doesn't list: {string.Join(", ", unknown)}. Refresh the tools first." });
        c.AllowedTools = req.Allowed.Distinct(StringComparer.Ordinal).ToList();
        c.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return Ok(ToDto(c, bot));
    }

    // ── helpers ──────────────────────────────────────────────────────────────────

    /// <summary>The bot, when the caller is its owner or an approved user (§2.5); otherwise null (→ 404).</summary>
    private Task<Bot?> UsableBotAsync(int botId, CancellationToken ct) =>
        db.Bots.AsNoTracking().FirstOrDefaultAsync(b => b.Id == botId
            && (b.OwnerId == _userId || db.BotAccesses.Any(a => a.BotId == b.Id && a.UserId == _userId)), ct);

    /// <summary>A connection the caller may change: bot-level → the bot's owner; conversation-level → its user (who still has access).</summary>
    private async Task<(McpConnection?, Bot?)> EditableAsync(int id, CancellationToken ct)
    {
        var c = await db.McpConnections.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (c is null) return (null, null);
        var bot = await UsableBotAsync(c.BotId, ct);
        if (bot is null) return (null, null);
        var canEdit = c.UserId is null ? bot.OwnerId == _userId : c.UserId == _userId;
        return canEdit ? (c, bot) : (null, null);
    }

    private static string? Validate(string? name, string? url, Dictionary<string, string>? headers)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Give the connection a name.";
        if (name.Trim().Length > 100) return "The name is too long (100 characters at most).";
        if (string.IsNullOrWhiteSpace(url)
            || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return "The URL must be an http:// or https:// address of an MCP server.";
        if (url.Trim().Length > 1000) return "The URL is too long.";
        if (headers is not null)
            foreach (var (k, v) in headers)
            {
                if (string.IsNullOrWhiteSpace(k) || k.Any(ch => ch <= ' ' || ch == ':' || ch > '~'))
                    return $"'{k}' is not a valid header name.";
                if (v.Contains('\r') || v.Contains('\n')) return $"The value of '{k}' contains a line break.";
            }
        return null;
    }

    private static Dictionary<string, string>? CleanHeaders(Dictionary<string, string>? headers) =>
        headers?.Where(h => !string.IsNullOrWhiteSpace(h.Key))
            .ToDictionary(h => h.Key.Trim(), h => h.Value.Trim());

    /// <summary>Lists the server's tools and stores them; keeps only allowed tools the server still lists.</summary>
    private async Task<bool> RefreshToolsAsync(McpConnection c, CancellationToken ct)
    {
        try
        {
            var headers = secrets.Unprotect(c.HeadersEncrypted);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(5, config.GetValue("Mcp:RefreshTimeoutSeconds", 30))));
            await using var session = await gateway.ConnectAsync(c.Url, headers, timeout.Token);
            var tools = await session.ListToolsAsync(timeout.Token);
            var names = tools.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
            c.ToolsJson = McpToolbox.SerializeTools(tools);
            c.AllowedTools = c.AllowedTools.Where(names.Contains).ToList();
            c.RefreshedAt = DateTime.UtcNow;
            c.LastError = null;
            c.LastErrorAt = null;
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogInformation(ex, "Listing tools of MCP connection {Id} failed", c.Id);
            c.LastError = ex switch
            {
                System.Security.Cryptography.CryptographicException => "The stored headers could not be decrypted — enter them again.",
                OperationCanceledException => "The server did not answer in time.",
                _ => Truncate(ex.Message, 1000),
            };
            c.LastErrorAt = DateTime.UtcNow;
            await db.SaveChangesAsync(CancellationToken.None);
            return false;
        }
    }

    private McpConnectionDto ToDto(McpConnection c, Bot bot)
    {
        var owner = bot.OwnerId == _userId;
        var mine = c.UserId is null ? owner : c.UserId == _userId;
        var tools = McpToolbox.ParseTools(c.ToolsJson);
        if (!mine) tools = McpToolbox.OfferedTools(c, bot, _userId); // others see only what they can use
        IReadOnlyList<string> headerNames = [];
        if (mine)
        {
            try { headerNames = secrets.Unprotect(c.HeadersEncrypted)?.Keys.ToList() ?? []; }
            catch (System.Security.Cryptography.CryptographicException) { headerNames = ["(unreadable — enter again)"]; }
        }
        return new McpConnectionDto
        {
            Id = c.Id,
            BotId = c.BotId,
            Scope = c.UserId is null ? "bot" : "conversation",
            Name = c.Name,
            Url = mine ? c.Url : null,
            HeaderNames = headerNames,
            AvailableToNonOwners = c.AvailableToNonOwners,
            IsEnabled = c.IsEnabled,
            CanEdit = mine,
            Tools = tools.Select(t => new McpToolDto(t.Name, t.Description, t.ReadOnly, t.Destructive,
                c.AllowedTools.Contains(t.Name))).ToList(),
            RefreshedAt = c.RefreshedAt,
            LastError = mine ? c.LastError : null,
            LastErrorAt = mine ? c.LastErrorAt : null,
        };
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}
