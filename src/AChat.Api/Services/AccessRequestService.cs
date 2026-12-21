using System.Text.Json;
using AChat.Api.Services.Telegram;
using AChat.Core.Models;
using AChat.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace AChat.Api.Services;

/// <summary>
/// Access requests (§2.5) for every transport: the invite code on the web and
/// <c>/request</c> in Telegram create the same request, and approve/reject from the
/// web or from the owner's Telegram buttons run the same code (Telegram bridge §2.3).
/// Each change also queues the Telegram side of it: the owner's Approve/Reject
/// message, its update once decided, and the requester's outcome message.
/// </summary>
public sealed class AccessRequestService(AppDbContext db)
{
    public enum RequestState { Created, Reopened, AlreadyPending, AlreadyHasAccess, IsOwner, TooSoon }

    public enum DecideState { Done, NotFound, NotOwner, AlreadyDecided }

    /// <summary>How long a rejected user waits before asking again from Telegram (§2.3).</summary>
    public static readonly TimeSpan TelegramRepeatWindow = TimeSpan.FromHours(1);

    /// <summary>
    /// Ask for access to <paramref name="bot"/>. One live request per (bot, user); a
    /// rejected user may ask again (from Telegram, not within an hour of the last ask).
    /// </summary>
    public async Task<(RequestState State, AccessRequest? Request)> RequestAsync(
        Bot bot, int userId, MessageSource source, string? inviteCode, CancellationToken ct = default)
    {
        if (bot.OwnerId == userId) return (RequestState.IsOwner, null);
        if (await db.BotAccesses.AnyAsync(a => a.BotId == bot.Id && a.UserId == userId, ct))
            return (RequestState.AlreadyHasAccess, null);

        var now = DateTime.UtcNow;
        var existing = await db.AccessRequests
            .FirstOrDefaultAsync(r => r.BotId == bot.Id && r.RequesterId == userId, ct);

        AccessRequest request;
        RequestState state;
        if (existing is null)
        {
            request = new AccessRequest
            {
                BotId = bot.Id,
                RequesterId = userId,
                Status = AccessRequestStatus.Pending,
                InviteCode = inviteCode,
                Source = source,
                CreatedAt = now,
            };
            db.AccessRequests.Add(request);
            state = RequestState.Created;
        }
        else if (existing.Status == AccessRequestStatus.Pending)
        {
            return (RequestState.AlreadyPending, existing);
        }
        else
        {
            if (source == MessageSource.Telegram && now - existing.CreatedAt < TelegramRepeatWindow)
                return (RequestState.TooSoon, existing);
            // Rejected (or a stale approved-without-grant) → re-open as a fresh request.
            existing.Status = AccessRequestStatus.Pending;
            existing.InviteCode = inviteCode ?? existing.InviteCode;
            existing.Source = source;
            existing.CreatedAt = now;
            existing.DecidedAt = null;
            existing.DecidedById = null;
            request = existing;
            state = RequestState.Reopened;
        }

        await db.SaveChangesAsync(ct); // the request needs its id for the buttons
        await NotifyOwnerAsync(bot, request, ct);
        await db.SaveChangesAsync(ct);
        return (state, request);
    }

    /// <summary>
    /// Approve or reject a pending request. <paramref name="deciderId"/> must be the
    /// bot's owner — checked here, so a Telegram button is never trusted on its own.
    /// </summary>
    public async Task<(DecideState State, AccessRequest? Request)> DecideAsync(
        int requestId, int deciderId, bool approve, int? botId = null, CancellationToken ct = default)
    {
        var req = await db.AccessRequests.Include(r => r.Bot)
            .FirstOrDefaultAsync(r => r.Id == requestId && (botId == null || r.BotId == botId), ct);
        if (req is null) return (DecideState.NotFound, null);
        if (req.Bot.OwnerId != deciderId) return (DecideState.NotOwner, req);
        if (req.Status != AccessRequestStatus.Pending) return (DecideState.AlreadyDecided, req);

        var now = DateTime.UtcNow;
        req.Status = approve ? AccessRequestStatus.Approved : AccessRequestStatus.Rejected;
        req.DecidedAt = now;
        req.DecidedById = deciderId;

        // Grant access (idempotent against the (BotId, UserId) unique index).
        if (approve && !await db.BotAccesses.AnyAsync(a => a.BotId == req.BotId && a.UserId == req.RequesterId, ct))
        {
            db.BotAccesses.Add(new BotAccess
            {
                BotId = req.BotId,
                UserId = req.RequesterId,
                Role = AccessRole.User,
                GrantedAt = now,
                InviteCode = req.InviteCode,
            });
        }

        await ResolveOwnerNotificationsAsync(req, approve, ct);
        var owner = await db.Users.AsNoTracking().Where(u => u.Id == req.Bot.OwnerId)
            .Select(u => u.DisplayName).FirstAsync(ct);
        await TelegramOutboxWriter.ServiceAsync(db, req.BotId, req.RequesterId, approve
            ? $"<b>{TelegramFormat.Escape(owner)}</b> approved your request — say hi!"
            : "Your request to talk to this bot was declined.", ct: ct);

        await db.SaveChangesAsync(ct);
        return (DecideState.Done, req);
    }

    /// <summary>The owner's Approve/Reject message in Telegram (§2.3) — when the owner has a live chat with this bot.</summary>
    private async Task NotifyOwnerAsync(Bot bot, AccessRequest request, CancellationToken ct)
    {
        var requester = await db.Users.AsNoTracking().FirstAsync(u => u.Id == request.RequesterId, ct);
        var tg = await db.TelegramAccounts.AsNoTracking()
            .Where(a => a.UserId == request.RequesterId).Select(a => a.TelegramUsername).FirstOrDefaultAsync(ct);
        var who = $"<b>{TelegramFormat.Escape(requester.DisplayName)}</b>"
                  + (tg is { Length: > 0 } ? $" (@{TelegramFormat.Escape(tg)})" : "");
        var via = request.Source == MessageSource.Telegram ? "from Telegram" : "with the invite code";
        var markup = JsonSerializer.Serialize(new
        {
            inline_keyboard = new[]
            {
                new object[]
                {
                    new { text = "✓ Approve", callback_data = $"ar:{request.Id}:a" },
                    new { text = "✗ Reject", callback_data = $"ar:{request.Id}:r" },
                },
            },
        });
        await TelegramOutboxWriter.ServiceAsync(db, bot.Id, bot.OwnerId,
            $"{who} asks to talk to <i>{TelegramFormat.Escape(bot.Name)}</i> ({via}).",
            accessRequestId: request.Id, replyMarkup: markup, ct: ct);
    }

    /// <summary>
    /// Once decided (from either side), the owner's Telegram message shows the outcome
    /// and loses its buttons; one that was never sent is dropped.
    /// </summary>
    private async Task ResolveOwnerNotificationsAsync(AccessRequest req, bool approve, CancellationToken ct)
    {
        var rows = await db.TelegramOutbox
            .Where(o => o.AccessRequestId == req.Id && o.Op == TelegramOutboxOp.Send
                        && o.Kind == TelegramOutboxKind.Service && o.Status != TelegramOutboxStatus.Dead)
            .ToListAsync(ct);
        var already = await db.TelegramOutbox
            .Where(o => o.Op == TelegramOutboxOp.Edit && o.EditsOutboxId != null
                        && rows.Select(r => r.Id).Contains(o.EditsOutboxId.Value))
            .Select(o => o.EditsOutboxId!.Value).ToListAsync(ct);
        var now = DateTime.UtcNow;
        foreach (var row in rows)
        {
            if (row.Status == TelegramOutboxStatus.Pending) { db.TelegramOutbox.Remove(row); continue; }
            if (already.Contains(row.Id)) continue;
            db.TelegramOutbox.Add(new TelegramOutbox
            {
                BotId = row.BotId,
                ChatId = row.ChatId,
                AccessRequestId = req.Id,
                Kind = TelegramOutboxKind.Service,
                Op = TelegramOutboxOp.Edit,
                EditsOutboxId = row.Id,
                Text = row.Text + (approve ? "\n\n✓ <b>Approved</b>" : "\n\n✗ <b>Rejected</b>"),
                Status = TelegramOutboxStatus.Pending,
                NextTryAt = now,
                CreatedAt = now,
            });
        }
    }
}
