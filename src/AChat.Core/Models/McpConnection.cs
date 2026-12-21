namespace AChat.Core.Models;

/// <summary>
/// A remote MCP server a bot may use (docs/mcp-book.md §3). Bot-level when
/// <see cref="UserId"/> is null — set by the bot's owner, used in every conversation the
/// owner opens it to, with the owner's credentials. Conversation-level otherwise — set by
/// that user for their own conversation with the bot only.
/// </summary>
public class McpConnection
{
    public int Id { get; set; }
    public int BotId { get; set; }

    /// <summary>Null = bot-level (owner); otherwise the user whose conversation it belongs to.</summary>
    public int? UserId { get; set; }

    /// <summary>Who created it (the owner for bot-level, the user for conversation-level).</summary>
    public int CreatedByUserId { get; set; }

    public string Name { get; set; } = "";

    /// <summary>The server's MCP endpoint (Streamable HTTP or SSE).</summary>
    public string Url { get; set; } = "";

    /// <summary>
    /// Data Protection ciphertext of the extra HTTP headers (JSON object, e.g. an
    /// Authorization bearer). Never returned, never logged; null = no headers.
    /// </summary>
    public byte[]? HeadersEncrypted { get; set; }

    /// <summary>Bot-level only: other users' conversations may use the allowed tools (destructive ones never).</summary>
    public bool AvailableToNonOwners { get; set; }

    public bool IsEnabled { get; set; } = true;

    /// <summary>
    /// The last <c>tools/list</c>, as a JSON array of
    /// <c>{ name, description, inputSchema, readOnly, destructive }</c>. Null until refreshed.
    /// </summary>
    public string? ToolsJson { get; set; }

    /// <summary>Tool names the model may call. A tool not listed here is never offered.</summary>
    public List<string> AllowedTools { get; set; } = [];

    public DateTime? RefreshedAt { get; set; }

    /// <summary>The last problem reaching the server (refresh or a call), cleared on success.</summary>
    public string? LastError { get; set; }
    public DateTime? LastErrorAt { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    public Bot Bot { get; set; } = null!;
    public User? User { get; set; }
}
