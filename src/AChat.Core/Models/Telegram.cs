namespace AChat.Core.Models;

/// <summary>
/// Bot link (Telegram bridge §2.1): one AChat bot ↔ one Telegram bot. Set by the bot's
/// owner only. The BotFather token is encrypted at rest like an API key (§7.3).
/// </summary>
public class TelegramBot
{
    /// <summary>The AChat bot — also the primary key (one link per bot).</summary>
    public int BotId { get; set; }

    /// <summary>Data Protection ciphertext of the BotFather token; never returned, never logged.</summary>
    public byte[] TokenEncrypted { get; set; } = [];

    /// <summary>Telegram's id of the bot (from getMe). Unique: one Telegram bot serves one AChat bot.</summary>
    public long TelegramBotId { get; set; }

    /// <summary>The bot's @username, without the @.</summary>
    public string Username { get; set; } = "";

    /// <summary>Polling on/off; off keeps the token.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Next getUpdates offset (last processed update_id + 1).</summary>
    public long UpdateOffset { get; set; }

    /// <summary>The last connection problem (bad token, conflict…), cleared on a good poll.</summary>
    public string? LastError { get; set; }
    public DateTime? LastErrorAt { get; set; }

    public DateTime LinkedAt { get; set; }

    public Bot Bot { get; set; } = null!;
}

/// <summary>
/// Account link (§2.2): one AChat user ↔ one Telegram account. Telegram user ids are the
/// same for every Telegram bot, so one link serves all bots.
/// </summary>
public class TelegramAccount
{
    public int UserId { get; set; }
    public long TelegramUserId { get; set; }
    public string? TelegramUsername { get; set; }
    /// <summary>First + last name as Telegram reported it at linking.</summary>
    public string? TelegramName { get; set; }
    public DateTime LinkedAt { get; set; }

    public User User { get; set; } = null!;
}

/// <summary>One-time account-link token (§2.2): stored hashed, short-lived, single use.</summary>
public class TelegramLinkToken
{
    public int Id { get; set; }
    public int UserId { get; set; }
    /// <summary>SHA-256 (hex) of the token handed to the user.</summary>
    public string TokenHash { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public DateTime? UsedAt { get; set; }

    public User User { get; set; } = null!;
}

/// <summary>
/// Bot chat (§1): the private chat between a linked user and a linked bot. Exists once
/// the user has written to that bot — Telegram does not let a bot write first.
/// </summary>
public class TelegramChat
{
    public int Id { get; set; }
    public int BotId { get; set; }
    public int UserId { get; set; }
    public long ChatId { get; set; }
    public DateTime StartedAt { get; set; }
    /// <summary>Set when Telegram answers 403 (the user blocked the bot); cleared by any new message from them.</summary>
    public DateTime? BlockedAt { get; set; }

    public Bot Bot { get; set; } = null!;
    public User User { get; set; } = null!;
}

public enum TelegramOutboxKind
{
    /// <summary>A web-written user turn, quoted into Telegram (§3.1).</summary>
    Echo,
    /// <summary>A bot reply.</summary>
    Reply,
    /// <summary>A service message from the bot itself — not a turn (§2.3).</summary>
    Service,
}

public enum TelegramOutboxOp
{
    Send,
    /// <summary>Edit the message an earlier Send row produced (<see cref="TelegramOutbox.EditsOutboxId"/>).</summary>
    Edit,
}

public enum TelegramOutboxStatus
{
    Pending,
    Sent,
    Dead,
}

/// <summary>
/// Outbound Telegram traffic (§3.3), written in the same transaction as what it
/// mirrors and drained in order per chat by one sender, with backoff and a dead letter.
/// </summary>
public class TelegramOutbox
{
    public int Id { get; set; }
    public int BotId { get; set; }
    public long ChatId { get; set; }
    /// <summary>The timeline message this mirrors, if any.</summary>
    public int? MessageId { get; set; }
    /// <summary>The access request an owner notification is about (§2.3).</summary>
    public int? AccessRequestId { get; set; }
    public TelegramOutboxKind Kind { get; set; }
    public TelegramOutboxOp Op { get; set; }
    /// <summary>Telegram HTML, at most 4096 characters.</summary>
    public string Text { get; set; } = "";
    /// <summary>reply_markup JSON (inline keyboard), or null.</summary>
    public string? ReplyMarkup { get; set; }
    /// <summary>For an Edit: the Send row whose message is changed.</summary>
    public int? EditsOutboxId { get; set; }
    public TelegramOutboxStatus Status { get; set; } = TelegramOutboxStatus.Pending;
    public int Attempts { get; set; }
    public DateTime NextTryAt { get; set; }
    /// <summary>message_id Telegram gave the sent message.</summary>
    public long? TelegramMessageId { get; set; }
    public string? LastFailure { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? SentAt { get; set; }

    public Message? Message { get; set; }
}
