using AChat.Core.Models;
using AChat.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace AChat.Api.Services.Telegram;

/// <summary>
/// Queues outbound Telegram messages (§3.3). Rows are only <i>added</i> to the context —
/// the caller's SaveChanges commits them in the same transaction as what they mirror,
/// so a crash can neither lose nor invent a mirror. Nothing is queued when the
/// (bot, user) has no live bot chat, so non-Telegram setups and tests are unaffected.
/// </summary>
public static class TelegramOutboxWriter
{
    /// <summary>
    /// The chat id of the live bot chat for (bot, user): the bot is linked and enabled,
    /// the user is linked, has written to the bot, and has not blocked it. Null otherwise.
    /// </summary>
    public static async Task<long?> LiveChatAsync(AppDbContext db, int botId, int userId, CancellationToken ct = default)
    {
        var chat = await (
                from c in db.TelegramChats
                where c.BotId == botId && c.UserId == userId && c.BlockedAt == null
                join t in db.TelegramBots on c.BotId equals t.BotId
                where t.Enabled
                join a in db.TelegramAccounts on c.UserId equals a.UserId
                where a.TelegramUserId == c.ChatId
                select (long?)c.ChatId)
            .FirstOrDefaultAsync(ct);
        return chat;
    }

    /// <summary>Adds one Send row per HTML piece. Returns the rows (unsaved).</summary>
    public static List<TelegramOutbox> Add(AppDbContext db, int botId, long chatId, TelegramOutboxKind kind,
        IEnumerable<string> htmlPieces, Message? message = null, int? accessRequestId = null, string? replyMarkup = null)
    {
        var now = DateTime.UtcNow;
        var rows = htmlPieces.Select(h => new TelegramOutbox
        {
            BotId = botId,
            ChatId = chatId,
            Kind = kind,
            Op = TelegramOutboxOp.Send,
            Text = h,
            AccessRequestId = accessRequestId,
            Status = TelegramOutboxStatus.Pending,
            NextTryAt = now,
            CreatedAt = now,
        }).ToList();
        if (rows.Count == 0) return rows;
        // The keyboard goes on the last piece, where the reader ends up.
        rows[^1].ReplyMarkup = replyMarkup;
        // Linked through the entity: a user turn saved in the same SaveChanges has no id yet.
        if (message is not null) foreach (var r in rows) r.Message = message;
        db.TelegramOutbox.AddRange(rows);
        return rows;
    }

    /// <summary>A service message (§2.3) to the live chat of (bot, user); false when there is none.</summary>
    public static async Task<bool> ServiceAsync(AppDbContext db, int botId, int userId, string html,
        int? accessRequestId = null, string? replyMarkup = null, CancellationToken ct = default)
    {
        if (await LiveChatAsync(db, botId, userId, ct) is not { } chatId) return false;
        Add(db, botId, chatId, TelegramOutboxKind.Service, [TelegramFormat.Service(html)],
            accessRequestId: accessRequestId, replyMarkup: replyMarkup);
        return true;
    }

    /// <summary>A service message straight to a chat id (a sender who may not be linked yet).</summary>
    public static void ServiceToChat(AppDbContext db, int botId, long chatId, string html) =>
        Add(db, botId, chatId, TelegramOutboxKind.Service, [TelegramFormat.Service(html)]);
}
