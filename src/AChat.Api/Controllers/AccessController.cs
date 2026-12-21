using AChat.Api.Dtos;
using AChat.Api.Services;
using AChat.Core.Models;
using AChat.Infrastructure.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AChat.Api.Controllers;

/// <summary>
/// The invitee side of sharing (§2.5): presenting a bot's invite code and tracking one's
/// own access requests. Presenting a code only creates a <b>request</b> — the bot admin
/// must approve it before a <see cref="BotAccess"/> grant exists. One live request per
/// (bot, user); a rejected user may re-request (re-submitting the code re-opens it).
/// </summary>
[ApiController]
[Authorize]
[Route("api/access")]
public class AccessController(AppDbContext db, AccessRequestService? accessRequests = null) : ControllerBase
{
    private readonly AccessRequestService requests = accessRequests ?? new AccessRequestService(db);

    private int _userId => int.Parse(User.FindFirst("sub")!.Value);

    /// <summary>
    /// Present an invite code to request access to a bot (§2.5).
    /// </summary>
    [HttpPost("request")]
    public async Task<ActionResult<AccessRequestResponseDto>> RequestAccess(AccessRequestByCode req)
    {
        var code = req.Code?.Trim() ?? "";
        if (code.Length == 0)
            return BadRequest(new { message = "Enter the invite code." });

        var bot = await db.Bots.FirstOrDefaultAsync(b => b.InviteCode == code);
        if (bot is null)
            return NotFound(new { message = "That code is not recognised. Check it with the bot's creator." });

        var (state, request) = await requests.RequestAsync(bot, _userId, MessageSource.Web, code);
        return state switch
        {
            // The creator needs no request.
            AccessRequestService.RequestState.IsOwner =>
                Conflict(new { message = "You created this bot — no request needed." }),
            // Already granted — nothing to request.
            AccessRequestService.RequestState.AlreadyHasAccess => Conflict(new AccessRequestResponseDto
            {
                State = "already",
                BotId = bot.Id,
                BotName = bot.Name,
                Request = null,
            }),
            _ => Ok(new AccessRequestResponseDto
            {
                // One live request per (bot, user) — "pending" when already waiting on the admin;
                // a rejected request is re-opened.
                State = state switch
                {
                    AccessRequestService.RequestState.Reopened => "reopened",
                    _ => "pending",
                },
                BotId = bot.Id,
                BotName = bot.Name,
                Request = ToDto(bot.Name, request!),
            }),
        };
    }

    /// <summary>The caller's access requests across all bots, most recent first (§2.5).</summary>
    [HttpGet("requests")]
    public async Task<ActionResult<IReadOnlyList<AccessRequestDto>>> MyRequests()
    {
        var requests = await db.AccessRequests.AsNoTracking()
            .Where(r => r.RequesterId == _userId)
            .OrderByDescending(r => r.CreatedAt)
            .ToListAsync();

        var botIds = requests.Select(r => r.BotId).Distinct().ToList();
        var bots = await db.Bots.AsNoTracking()
            .Where(b => botIds.Contains(b.Id))
            .ToDictionaryAsync(b => b.Id, b => b.Name);

        return Ok(requests.Select(r => ToDto(
            bots.GetValueOrDefault(r.BotId) ?? "?", r)).ToList());
    }

    private static AccessRequestDto ToDto(string botName, AccessRequest r) => new()
    {
        Id = r.Id,
        BotId = r.BotId,
        BotName = botName,
        RequesterId = r.RequesterId,
        Status = r.Status,
        CreatedAt = r.CreatedAt,
        DecidedAt = r.DecidedAt,
    };
}
