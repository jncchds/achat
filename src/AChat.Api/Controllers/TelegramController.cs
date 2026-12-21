using AChat.Api.Dtos;
using AChat.Api.Services.Telegram;
using AChat.Core.Models;
using AChat.Infrastructure.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AChat.Api.Controllers;

/// <summary>
/// The Telegram bridge's web side (docs/telegram.md): the owner links a bot to a
/// Telegram bot (§2.1); any user links their account (§2.2); admins see the outbox's
/// dead letters (§3.3).
/// </summary>
[ApiController]
[Authorize]
public class TelegramController(
    AppDbContext db,
    TelegramApi api,
    TelegramTokenProtector protector,
    TelegramBotRegistry registry,
    IConfiguration config) : ControllerBase
{
    private int _userId => int.Parse(User.FindFirst("sub")!.Value);
    private bool ServerEnabled => config.GetValue("Telegram:Enabled", true);
    private TimeSpan LinkTokenLifetime => TimeSpan.FromMinutes(Math.Max(1, config.GetValue("Telegram:LinkTokenMinutes", 10)));

    private static string BotUrl(string username, string? start = null) =>
        $"https://t.me/{username}" + (start is null ? "" : $"?start={start}");

    // ── Bot link (owner only, §2.1) ──────────────────────────────────────────────

    [HttpGet("api/bots/{id:int}/telegram")]
    public async Task<ActionResult<TelegramBotLinkDto>> GetBotLink(int id)
    {
        if (!await OwnsBotAsync(id)) return NotFound();
        return Ok(await BotLinkDtoAsync(id));
    }

    [HttpPut("api/bots/{id:int}/telegram")]
    public async Task<ActionResult<TelegramBotLinkDto>> PutBotLink(int id, TelegramBotLinkRequest req, CancellationToken ct)
    {
        if (!await OwnsBotAsync(id)) return NotFound();
        if (!ServerEnabled) return BadRequest(new { message = "Telegram is turned off on this server." });

        var link = await db.TelegramBots.FirstOrDefaultAsync(t => t.BotId == id, ct);
        var token = req.Token?.Trim() ?? "";
        if (token.Length > 0)
        {
            if (!TelegramTokenProtector.LooksValid(token))
                return BadRequest(new { message = "That doesn't look like a BotFather token (123456789:ABC…)." });

            TgUser me;
            try { me = await api.GetMeAsync(token, ct); }
            catch (TelegramApiException ex) when (ex.Unauthorized)
            {
                return BadRequest(new { message = "Telegram rejected this token. Copy it again from @BotFather." });
            }
            catch (TelegramApiException ex)
            {
                return StatusCode(502, new { message = $"Couldn't check the token with Telegram: {ex.Description}" });
            }
            if (string.IsNullOrEmpty(me.Username))
                return BadRequest(new { message = "Telegram returned no username for this bot." });

            if (await db.TelegramBots.AnyAsync(t => t.TelegramBotId == me.Id && t.BotId != id, ct))
                return Conflict(new { message = $"@{me.Username} is already linked to another AChat bot." });

            var now = DateTime.UtcNow;
            if (link is null)
            {
                link = new TelegramBot { BotId = id, LinkedAt = now };
                db.TelegramBots.Add(link);
            }
            else if (link.TelegramBotId != me.Id)
            {
                // A different Telegram bot: its chats and update stream start from scratch.
                await ForgetChatsAsync(id, ct);
                link.UpdateOffset = 0;
                link.LinkedAt = now;
            }
            link.TokenEncrypted = protector.Protect(token);
            link.TelegramBotId = me.Id;
            link.Username = me.Username;
            link.LastError = null;
            link.LastErrorAt = null;
            link.Enabled = req.Enabled ?? true;
        }
        else
        {
            if (link is null) return BadRequest(new { message = "Paste the bot's token from @BotFather." });
            if (req.Enabled is { } en) link.Enabled = en;
        }

        // A disabled link sends nothing — what was queued is dropped, not delivered later.
        if (!link.Enabled) await DropQueueAsync(id, ct);
        await db.SaveChangesAsync(ct);
        registry.Nudge();
        return Ok(await BotLinkDtoAsync(id));
    }

    [HttpDelete("api/bots/{id:int}/telegram")]
    public async Task<IActionResult> DeleteBotLink(int id, CancellationToken ct)
    {
        if (!await OwnsBotAsync(id)) return NotFound();
        await ForgetChatsAsync(id, ct);
        await db.TelegramBots.Where(t => t.BotId == id).ExecuteDeleteAsync(ct);
        registry.Nudge();
        return NoContent();
    }

    // ── Account link (any user, §2.2) ─────────────────────────────────────────────

    [HttpGet("api/me/telegram")]
    public async Task<ActionResult<TelegramAccountDto>> GetAccount(CancellationToken ct)
    {
        var account = await db.TelegramAccounts.AsNoTracking().FirstOrDefaultAsync(a => a.UserId == _userId, ct);
        return Ok(new TelegramAccountDto
        {
            ServerEnabled = ServerEnabled,
            Linked = account is not null,
            TelegramUsername = account?.TelegramUsername,
            TelegramName = account?.TelegramName,
            LinkedAt = account?.LinkedAt,
            Bots = (await ReachableBotsAsync(ct)).Select(b => b with { Url = BotUrl(b.Username) }).ToList(),
        });
    }

    [HttpPost("api/me/telegram/link")]
    public async Task<ActionResult<TelegramLinkStartDto>> StartLink(CancellationToken ct)
    {
        if (!ServerEnabled) return BadRequest(new { message = "Telegram is turned off on this server." });
        // Deep links for the bots this user can already talk to; the start command works
        // with any AChat bot on Telegram — someone with no access yet links that way and
        // then sends it /request (§2.3).
        var bots = await ReachableBotsAsync(ct);

        var now = DateTime.UtcNow;
        // One live token per user: a new one replaces any unused one.
        await db.TelegramLinkTokens.Where(t => t.UserId == _userId && t.UsedAt == null).ExecuteDeleteAsync(ct);
        var (token, hash) = TelegramTokenProtector.NewLinkToken();
        var expires = now + LinkTokenLifetime;
        db.TelegramLinkTokens.Add(new TelegramLinkToken { UserId = _userId, TokenHash = hash, CreatedAt = now, ExpiresAt = expires });
        await db.SaveChangesAsync(ct);

        return Ok(new TelegramLinkStartDto
        {
            ExpiresAt = expires,
            StartCommand = "/start lnk_" + token,
            Links = bots.Select(b => b with { Url = BotUrl(b.Username, "lnk_" + token) }).ToList(),
        });
    }

    [HttpDelete("api/me/telegram")]
    public async Task<IActionResult> Unlink(CancellationToken ct)
    {
        await db.TelegramChats.Where(c => c.UserId == _userId).ExecuteDeleteAsync(ct);
        await db.TelegramLinkTokens.Where(t => t.UserId == _userId).ExecuteDeleteAsync(ct);
        await db.TelegramAccounts.Where(a => a.UserId == _userId).ExecuteDeleteAsync(ct);
        return NoContent();
    }

    // ── Admin: the outbox's dead letters (§3.3) ───────────────────────────────────

    [HttpGet("api/admin/telegram/outbox")]
    public async Task<ActionResult<IReadOnlyList<TelegramOutboxDto>>> Outbox(CancellationToken ct)
    {
        if (!User.IsInRole("admin")) return Forbid();
        var rows = await db.TelegramOutbox.AsNoTracking()
            .Where(o => o.Status != TelegramOutboxStatus.Sent)
            .OrderByDescending(o => o.Id).Take(200)
            .Join(db.Bots, o => o.BotId, b => b.Id, (o, b) => new TelegramOutboxDto
            {
                Id = o.Id, BotId = o.BotId, BotName = b.Name, Kind = o.Kind, Op = o.Op, Status = o.Status,
                Attempts = o.Attempts, NextTryAt = o.NextTryAt, LastFailure = o.LastFailure, CreatedAt = o.CreatedAt,
            })
            .ToListAsync(ct);
        return Ok(rows);
    }

    [HttpPost("api/admin/telegram/outbox/{id:int}/retry")]
    public async Task<IActionResult> RetryOutbox(int id, CancellationToken ct)
    {
        if (!User.IsInRole("admin")) return Forbid();
        var row = await db.TelegramOutbox.FirstOrDefaultAsync(o => o.Id == id, ct);
        if (row is null) return NotFound();
        if (row.Status == TelegramOutboxStatus.Sent) return BadRequest(new { message = "Already sent." });
        row.Status = TelegramOutboxStatus.Pending;
        row.Attempts = 0;
        row.NextTryAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return NoContent();
    }

    [HttpDelete("api/admin/telegram/outbox/{id:int}")]
    public async Task<IActionResult> DiscardOutbox(int id, CancellationToken ct)
    {
        if (!User.IsInRole("admin")) return Forbid();
        var n = await db.TelegramOutbox.Where(o => o.Id == id).ExecuteDeleteAsync(ct);
        return n == 0 ? NotFound() : NoContent();
    }

    // ── Helpers ──────────────────────────────────────────────────────────────────

    private Task<bool> OwnsBotAsync(int id) => db.Bots.AnyAsync(b => b.Id == id && b.OwnerId == _userId);

    private async Task<TelegramBotLinkDto> BotLinkDtoAsync(int id)
    {
        var link = await db.TelegramBots.AsNoTracking().FirstOrDefaultAsync(t => t.BotId == id);
        return new TelegramBotLinkDto
        {
            ServerEnabled = ServerEnabled,
            Linked = link is not null,
            Username = link?.Username,
            Url = link is null ? null : BotUrl(link.Username),
            Enabled = link?.Enabled ?? false,
            LastError = link?.LastError,
            LastErrorAt = link?.LastErrorAt,
            LinkedAt = link?.LinkedAt,
        };
    }

    /// <summary>Linked, enabled Telegram bots of the bots this user can talk to (owner or approved access).</summary>
    private async Task<List<TelegramBotRefDto>> ReachableBotsAsync(CancellationToken ct)
    {
        var uid = _userId;
        return await db.TelegramBots.AsNoTracking()
            .Where(t => t.Enabled
                        && (t.Bot.OwnerId == uid || db.BotAccesses.Any(a => a.BotId == t.BotId && a.UserId == uid)))
            .OrderBy(t => t.Bot.Name)
            .Select(t => new TelegramBotRefDto { BotId = t.BotId, BotName = t.Bot.Name, Username = t.Username })
            .ToListAsync(ct);
    }

    private async Task ForgetChatsAsync(int botId, CancellationToken ct)
    {
        await DropQueueAsync(botId, ct);
        await db.TelegramChats.Where(c => c.BotId == botId).ExecuteDeleteAsync(ct);
    }

    private Task DropQueueAsync(int botId, CancellationToken ct) =>
        db.TelegramOutbox.Where(o => o.BotId == botId && o.Status == TelegramOutboxStatus.Pending).ExecuteDeleteAsync(ct);
}
