using AChat.Core.Models;
using AChat.Infrastructure.Data;

namespace AChat.Api.Services.Telegram;

/// <summary>
/// One timeline, two windows (§3): the turn's messages are queued for the user's
/// Telegram chat with the bot, in the same transaction that saves them.
/// </summary>
public static class TelegramMirror
{
    /// <summary>A web-written user turn, quoted into Telegram (§3.1) — a mirror, never fed back in.</summary>
    public static async Task QueueEchoAsync(AppDbContext db, int botId, int userId, Message userMessage)
    {
        if (await TelegramOutboxWriter.LiveChatAsync(db, botId, userId) is not { } chatId) return;
        var pieces = TelegramFormat.SplitRaw(userMessage.Content.Trim())
            .Select((p, i) => "<blockquote>" + (i == 0 ? "✎ <b>You (web)</b>\n" : "") + TelegramFormat.Escape(p) + "</blockquote>");
        TelegramOutboxWriter.Add(db, botId, chatId, TelegramOutboxKind.Echo, pieces, userMessage);
    }

    /// <summary>
    /// A bot reply (§3.2): complete, or a partial marked as stopped / unfinished. The chain
    /// of thought goes along only when the creator shows it (§2.5), as an expandable quote.
    /// </summary>
    public static async Task QueueReplyAsync(AppDbContext db, Bot bot, int userId, Message assistant,
        bool canceled, bool failed)
    {
        if (await TelegramOutboxWriter.LiveChatAsync(db, bot.Id, userId) is not { } chatId) return;

        var pieces = new List<string>();
        if (bot.ShowThinking && !string.IsNullOrWhiteSpace(assistant.Reasoning))
        {
            var r = assistant.Reasoning.Trim();
            if (r.Length > 3500) r = r[..3500] + "…";
            pieces.Add("<blockquote expandable>💭 " + TelegramFormat.Escape(r) + "</blockquote>");
        }
        var suffix = canceled ? "\n\n<i>(stopped)</i>"
            : failed ? "\n\n<i>(unfinished — send /retry to try again)</i>"
            : null;
        pieces.AddRange(TelegramFormat.ToMessages(assistant.Content, suffixHtml: suffix));
        TelegramOutboxWriter.Add(db, bot.Id, chatId, TelegramOutboxKind.Reply, pieces, assistant);
    }
}
