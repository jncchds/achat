using AChat.Core.Models;
using AChat.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace AChat.Api.Services.Telegram;

/// <summary>
/// One incoming Telegram update for one linked bot (§4.3). Private chats only. The
/// access rule (§1) is applied on every message, never cached: unlinked senders get a
/// throttled refusal and cost nothing; linked users get exactly the access §2.5 grants.
/// Everything the bot says back goes through the outbox (§3.3), except the answer to
/// a button press, which Telegram expects within seconds.
/// </summary>
public sealed class TelegramUpdateHandler(
    AppDbContext db,
    TelegramApi api,
    TelegramBotRegistry registry,
    ChatRunCoordinator runs,
    AccessRequestService requests,
    ILogger<TelegramUpdateHandler> log)
{
    public static readonly (string Command, string Description)[] Commands =
    [
        ("retry", "Try the last reply again"),
        ("stop", "Stop the reply in progress"),
        ("request", "Ask the bot's creator for access"),
        ("unlink", "Unlink this Telegram account from AChat"),
        ("help", "What this bot understands"),
    ];

    private const string LinkPrefix = "lnk_";
    private static readonly TimeSpan RefusalWindow = TimeSpan.FromHours(1);

    /// <summary>
    /// Handles the update. For a chat turn it returns once the user's message is saved
    /// (or the run was refused), so the caller can confirm the update to Telegram.
    /// </summary>
    public async Task HandleAsync(TelegramBotRegistry.Entry link, TgUpdate update, CancellationToken ct)
    {
        if (update.CallbackQuery is { } cq)
        {
            await HandleCallbackAsync(link, cq, ct);
            return;
        }

        // Edits are ignored (no editing in v1, §2.3); so are groups and channels (1:1 only).
        if (update.Message is not { From: { IsBot: false } from } msg || msg.Chat.Type != "private") return;
        var chatId = msg.Chat.Id;
        var text = msg.Text?.Trim();
        var (command, argument) = ParseCommand(text, link.Username);

        if (command == "start" && argument.StartsWith(LinkPrefix, StringComparison.Ordinal))
        {
            await LinkAsync(link, from, chatId, argument[LinkPrefix.Length..], ct);
            return;
        }

        // ── Access rule (§1) ─────────────────────────────────────────────────────
        var account = await db.TelegramAccounts.FirstOrDefaultAsync(a => a.TelegramUserId == from.Id, ct);
        if (account is null)
        {
            if (registry.AllowRefusal(link.BotId, from.Id, RefusalWindow))
                await ReplyToChatAsync(link.BotId, chatId,
                    "This bot is private. To talk to it, link your Telegram account in AChat → Telegram.", ct);
            return;
        }

        var user = await db.Users.AsNoTracking().FirstAsync(u => u.Id == account.UserId, ct);
        if (!user.IsActive)
        {
            await ReplyToChatAsync(link.BotId, chatId, "Your AChat account is disabled.", ct);
            return;
        }

        await TouchChatAsync(link.BotId, user.Id, chatId, ct);
        var bot = await db.Bots.AsNoTracking().FirstAsync(b => b.Id == link.BotId, ct);
        var hasAccess = bot.OwnerId == user.Id
                        || await db.BotAccesses.AnyAsync(a => a.BotId == bot.Id && a.UserId == user.Id, ct);

        switch (command)
        {
            case "help":
                await ReplyAsync(bot.Id, user.Id, HelpText(hasAccess), ct);
                return;
            case "unlink":
                await UnlinkAsync(link.BotId, user.Id, chatId, ct);
                return;
            case "request":
                await RequestAccessAsync(bot, user.Id, hasAccess, ct);
                return;
        }

        if (!hasAccess)
        {
            await ReplyAsync(bot.Id, user.Id,
                $"You don't have access to <i>{TelegramFormat.Escape(bot.Name)}</i> yet. Send /request to ask its creator.", ct);
            return;
        }

        switch (command)
        {
            case "start":
                await StartAsync(bot, user.Id, ct);
                return;
            case "stop":
                if (!runs.Stop(bot.Id, user.Id))
                    await ReplyAsync(bot.Id, user.Id, "Nothing to stop.", ct);
                return;
            case "retry":
                await StartRunAsync(bot.Id, user.Id, () => runs.Retry(bot.Id, user.Id, MessageSource.Telegram), ct);
                return;
            case not null:
                await ReplyAsync(bot.Id, user.Id, "I don't know that command. " + HelpText(hasAccess), ct);
                return;
        }

        if (string.IsNullOrEmpty(text))
        {
            await ReplyAsync(bot.Id, user.Id, "I can only read text for now.", ct);
            return;
        }

        await StartRunAsync(bot.Id, user.Id, () => runs.Send(bot.Id, user.Id, text, MessageSource.Telegram), ct);
    }

    /// <summary>A turn through the shared coordinator: refused while a run is in flight, on either side (§4.2).</summary>
    private async Task StartRunAsync(int botId, int userId, Func<ChatRun> start, CancellationToken ct)
    {
        ChatRun run;
        try { run = start(); }
        catch (ChatBusyException ex)
        {
            await ReplyAsync(botId, userId, TelegramFormat.Escape(ex.Message), ct);
            return;
        }
        // Confirm the update only once the turn is on the record (§3.4).
        await run.UserTurnSaved.WaitAsync(TimeSpan.FromMinutes(1), ct);
    }

    // ── Linking (§2.2) ───────────────────────────────────────────────────────────

    private async Task LinkAsync(TelegramBotRegistry.Entry link, TgUser from, long chatId, string token, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var hash = TelegramTokenProtector.Hash(token.Trim());
        var row = await db.TelegramLinkTokens
            .FirstOrDefaultAsync(t => t.TokenHash == hash && t.UsedAt == null && t.ExpiresAt > now, ct);
        if (row is null)
        {
            await ReplyToChatAsync(link.BotId, chatId,
                "This link has expired or was already used. Make a new one in AChat → Telegram.", ct);
            return;
        }

        var user = await db.Users.FirstAsync(u => u.Id == row.UserId, ct);
        var other = await db.TelegramAccounts
            .FirstOrDefaultAsync(a => a.TelegramUserId == from.Id && a.UserId != user.Id, ct);
        if (other is not null)
        {
            await ReplyToChatAsync(link.BotId, chatId,
                "This Telegram account is already linked to another AChat user. Unlink it there first.", ct);
            return;
        }
        if (!user.IsActive)
        {
            await ReplyToChatAsync(link.BotId, chatId, "That AChat account is disabled.", ct);
            return;
        }

        row.UsedAt = now;
        var account = await db.TelegramAccounts.FirstOrDefaultAsync(a => a.UserId == user.Id, ct);
        if (account is null)
        {
            account = new TelegramAccount { UserId = user.Id, LinkedAt = now };
            db.TelegramAccounts.Add(account);
        }
        else if (account.TelegramUserId != from.Id)
        {
            // Re-pointed to a new Telegram account: the old account's chats are not this user's any more.
            await db.TelegramChats.Where(c => c.UserId == user.Id).ExecuteDeleteAsync(ct);
            account.LinkedAt = now;
        }
        account.TelegramUserId = from.Id;
        account.TelegramUsername = from.Username;
        account.TelegramName = Trim(from.FullName, 200);
        await db.SaveChangesAsync(ct);

        await TouchChatAsync(link.BotId, user.Id, chatId, ct);
        var bot = await db.Bots.AsNoTracking().FirstAsync(b => b.Id == link.BotId, ct);
        var hasAccess = bot.OwnerId == user.Id
                        || await db.BotAccesses.AnyAsync(a => a.BotId == bot.Id && a.UserId == user.Id, ct);
        await ReplyToChatAsync(link.BotId, chatId,
            $"Linked to AChat account <b>{TelegramFormat.Escape(user.DisplayName)}</b>. "
            + (hasAccess
                ? "Just write — this chat and the AChat web chat are the same conversation."
                : $"You don't have access to <i>{TelegramFormat.Escape(bot.Name)}</i> yet. Send /request to ask its creator."),
            ct);
        log.LogInformation("Telegram account linked for user {UserId} via bot {BotId}", user.Id, link.BotId);
    }

    private async Task UnlinkAsync(int botId, int userId, long chatId, CancellationToken ct)
    {
        await db.TelegramChats.Where(c => c.UserId == userId).ExecuteDeleteAsync(ct);
        await db.TelegramAccounts.Where(a => a.UserId == userId).ExecuteDeleteAsync(ct);
        await ReplyToChatAsync(botId, chatId,
            "Unlinked. This Telegram account can no longer talk to AChat bots until you link it again.", ct);
    }

    /// <summary>Records the bot chat (Telegram lets a bot write only after the user did), and lifts a block.</summary>
    private async Task TouchChatAsync(int botId, int userId, long chatId, CancellationToken ct)
    {
        var chat = await db.TelegramChats.FirstOrDefaultAsync(c => c.BotId == botId && c.UserId == userId, ct);
        if (chat is null)
            db.TelegramChats.Add(new TelegramChat { BotId = botId, UserId = userId, ChatId = chatId, StartedAt = DateTime.UtcNow });
        else
        {
            chat.ChatId = chatId;
            chat.BlockedAt = null;
        }
        await db.SaveChangesAsync(ct);
    }

    // ── Commands ─────────────────────────────────────────────────────────────────

    private async Task StartAsync(Bot bot, int userId, CancellationToken ct)
    {
        var empty = !await db.Messages.AnyAsync(m => m.Conversation.BotId == bot.Id && m.Conversation.UserId == userId, ct);
        if (empty && !string.IsNullOrWhiteSpace(bot.Greeting))
        {
            // The greeting is a message from the friend, not a service line (§2.4).
            if (await TelegramOutboxWriter.LiveChatAsync(db, bot.Id, userId, ct) is { } chatId)
            {
                TelegramOutboxWriter.Add(db, bot.Id, chatId, TelegramOutboxKind.Reply, TelegramFormat.ToMessages(bot.Greeting));
                await db.SaveChangesAsync(ct);
            }
            return;
        }
        await ReplyAsync(bot.Id, userId,
            "Just write — this chat and the AChat web chat are the same conversation. /help lists the commands.", ct);
    }

    private async Task RequestAccessAsync(Bot bot, int userId, bool hasAccess, CancellationToken ct)
    {
        if (hasAccess)
        {
            await ReplyAsync(bot.Id, userId, "You already have access — just say hi.", ct);
            return;
        }
        var owner = await db.Users.AsNoTracking().Where(u => u.Id == bot.OwnerId).Select(u => u.DisplayName).FirstAsync(ct);
        var ownerHtml = $"<b>{TelegramFormat.Escape(owner)}</b>";
        var (state, _) = await requests.RequestAsync(bot, userId, MessageSource.Telegram, null, ct);
        await ReplyAsync(bot.Id, userId, state switch
        {
            AccessRequestService.RequestState.AlreadyPending => $"Your request is waiting for {ownerHtml}.",
            AccessRequestService.RequestState.TooSoon => "You asked less than an hour ago — try again later.",
            AccessRequestService.RequestState.IsOwner or AccessRequestService.RequestState.AlreadyHasAccess =>
                "You already have access — just say hi.",
            _ => $"Request sent to {ownerHtml}. You'll get a message here when they decide.",
        }, ct);
    }

    private static string HelpText(bool hasAccess) => hasAccess
        ? "Write to talk; this chat and the AChat web chat are the same conversation. "
          + "/retry tries the last reply again, /stop stops a reply in progress, /unlink unlinks this Telegram account."
        : "/request asks the bot's creator for access; /unlink unlinks this Telegram account.";

    // ── Owner's Approve / Reject buttons (§2.3) ──────────────────────────────────

    private async Task HandleCallbackAsync(TelegramBotRegistry.Entry link, TgCallbackQuery cq, CancellationToken ct)
    {
        string answer;
        var parts = cq.Data?.Split(':') ?? [];
        if (parts is ["ar", var idText, var verdict] && int.TryParse(idText, out var requestId) && verdict is "a" or "r")
        {
            // Authorised by who pressed it — never by the button's data.
            var account = await db.TelegramAccounts.AsNoTracking()
                .FirstOrDefaultAsync(a => a.TelegramUserId == cq.From.Id, ct);
            var approve = verdict == "a";
            if (account is null) answer = "Not allowed.";
            else
            {
                var (state, req) = await requests.DecideAsync(requestId, account.UserId, approve, link.BotId, ct);
                answer = state switch
                {
                    AccessRequestService.DecideState.Done => approve ? "Approved." : "Rejected.",
                    AccessRequestService.DecideState.AlreadyDecided =>
                        $"Already {req!.Status.ToString().ToLowerInvariant()}.",
                    _ => "Not allowed.",
                };
            }
        }
        else answer = "This button is no longer valid.";

        try { await api.AnswerCallbackQueryAsync(link.Token, cq.Id, answer, ct); }
        catch (TelegramApiException ex) { log.LogInformation("answerCallbackQuery failed: {Error}", ex.Description); }
    }

    // ── Helpers ──────────────────────────────────────────────────────────────────

    /// <summary>A service message to the live chat of (bot, user).</summary>
    private async Task ReplyAsync(int botId, int userId, string html, CancellationToken ct)
    {
        if (await TelegramOutboxWriter.ServiceAsync(db, botId, userId, html, ct: ct))
            await db.SaveChangesAsync(ct);
    }

    /// <summary>A service message to a chat id — for senders who aren't (or are no longer) linked.</summary>
    private async Task ReplyToChatAsync(int botId, long chatId, string html, CancellationToken ct)
    {
        TelegramOutboxWriter.ServiceToChat(db, botId, chatId, html);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>"/cmd@thisbot arg" → ("cmd", "arg"); plain text → (null, "").</summary>
    public static (string? Command, string Argument) ParseCommand(string? text, string botUsername)
    {
        if (text is null || !text.StartsWith('/')) return (null, "");
        var space = text.IndexOfAny([' ', '\n']);
        var head = space < 0 ? text[1..] : text[1..space];
        var arg = space < 0 ? "" : text[(space + 1)..].Trim();
        var at = head.IndexOf('@');
        if (at >= 0)
        {
            // A command addressed to another bot is plain text to this one.
            if (!head[(at + 1)..].Equals(botUsername, StringComparison.OrdinalIgnoreCase)) return (null, "");
            head = head[..at];
        }
        return (head.ToLowerInvariant(), arg);
    }

    private static string Trim(string s, int max) => s.Length <= max ? s : s[..max];
}
