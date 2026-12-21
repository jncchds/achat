using System.Security.Cryptography;
using AChat.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace AChat.Api.Services.Telegram;

/// <summary>
/// Serves every enabled bot link (§4.1): one long-poll loop (getUpdates) per Telegram
/// bot, started and stopped as links change. Long polling, not webhooks — self-hosted
/// instances are often behind NAT. One app container is assumed (§6, §12b): two would
/// fight over getUpdates (Telegram answers 409, recorded as the link's last error).
///
/// The offset is persisted after each update, once its effect is on the record (for a
/// chat turn: the user's message), so a restart neither drops nor repeats an update
/// beyond the instant between those two commits.
/// </summary>
public sealed class TelegramHostService(
    IServiceScopeFactory scopes,
    TelegramApi api,
    TelegramBotRegistry registry,
    IConfiguration config,
    ILogger<TelegramHostService> log) : BackgroundService
{
    private sealed record Loop(string Fingerprint, CancellationTokenSource Cts, Task Task);

    private readonly Dictionary<int, Loop> _loops = new();
    private readonly int _pollTimeout = Math.Clamp(config.GetValue("Telegram:PollTimeoutSeconds", 50), 0, 50);
    private readonly TimeSpan _reconcileEvery = TimeSpan.FromSeconds(Math.Max(1, config.GetValue("Telegram:ReconcileSeconds", 10)));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!config.GetValue("Telegram:Enabled", true))
        {
            log.LogInformation("Telegram bridge is turned off (Telegram:Enabled=false).");
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try { await ReconcileAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { log.LogWarning(ex, "Telegram reconcile failed"); }

            try { await registry.WaitForNudgeAsync(_reconcileEvery, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }

        foreach (var l in _loops.Values) l.Cts.Cancel();
        await Task.WhenAll(_loops.Values.Select(l => l.Task.ContinueWith(_ => { })));
    }

    /// <summary>Start loops for new or changed links, stop loops for removed or disabled ones.</summary>
    private async Task ReconcileAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var protector = scope.ServiceProvider.GetRequiredService<TelegramTokenProtector>();

        var links = await db.TelegramBots.AsNoTracking().Where(t => t.Enabled).ToListAsync(ct);
        var wanted = new Dictionary<int, TelegramBotRegistry.Entry>();
        foreach (var l in links)
        {
            try
            {
                wanted[l.BotId] = new TelegramBotRegistry.Entry(l.BotId, protector.Unprotect(l.TokenEncrypted), l.Username);
            }
            catch (CryptographicException)
            {
                await RecordErrorAsync(l.BotId, "The stored token can't be decrypted (the key ring was lost). Re-enter the token.", ct);
            }
        }

        foreach (var (botId, loop) in _loops.ToList())
        {
            if (wanted.TryGetValue(botId, out var e) && Fingerprint(e.Token) == loop.Fingerprint) continue;
            loop.Cts.Cancel();
            _loops.Remove(botId);
            registry.Remove(botId);
            log.LogInformation("Telegram polling stopped for bot {BotId}", botId);
        }

        foreach (var (botId, entry) in wanted)
        {
            if (_loops.ContainsKey(botId)) continue;
            registry.Set(entry);
            var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _loops[botId] = new Loop(Fingerprint(entry.Token), cts, Task.Run(() => PollAsync(entry, cts.Token)));
            log.LogInformation("Telegram polling started for bot {BotId} (@{Username})", botId, entry.Username);
        }
    }

    private async Task PollAsync(TelegramBotRegistry.Entry link, CancellationToken ct)
    {
        try
        {
            await api.DeleteWebhookAsync(link.Token, ct);
            await api.SetMyCommandsAsync(link.Token, TelegramUpdateHandler.Commands, ct);
        }
        catch (TelegramApiException ex)
        {
            log.LogInformation("Telegram setup for bot {BotId}: {Error}", link.BotId, ex.Description);
        }

        long offset;
        using (var scope = scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            offset = await db.TelegramBots.Where(t => t.BotId == link.BotId).Select(t => t.UpdateOffset).FirstOrDefaultAsync(ct);
        }

        var failures = 0;
        var hadError = true; // clear any stale error after the first good poll
        while (!ct.IsCancellationRequested)
        {
            TgUpdate[] updates;
            try
            {
                updates = await api.GetUpdatesAsync(link.Token, offset, _pollTimeout, ct);
                failures = 0;
                if (hadError)
                {
                    hadError = false;
                    await ClearErrorAsync(link.BotId, ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (TelegramApiException ex)
            {
                hadError = true;
                failures++;
                var (message, wait) = ex switch
                {
                    { Unauthorized: true } => ("Telegram rejected the token — it was revoked or is wrong. Re-enter it.", TimeSpan.FromMinutes(1)),
                    { Code: 409 } => ("Another program is reading this bot's updates (Telegram answered 409). Only one AChat instance may serve a bot.", TimeSpan.FromSeconds(15)),
                    { Code: 429 } => (ex.Description, TimeSpan.FromSeconds(ex.RetryAfter ?? 5)),
                    _ => (ex.Description, TimeSpan.FromSeconds(Math.Min(60, 2 << Math.Min(failures, 5)))),
                };
                await RecordErrorAsync(link.BotId, message, ct);
                try { await Task.Delay(wait, ct); } catch (OperationCanceledException) { return; }
                continue;
            }

            foreach (var u in updates)
            {
                try
                {
                    using var scope = scopes.CreateScope();
                    var handler = scope.ServiceProvider.GetRequiredService<TelegramUpdateHandler>();
                    await handler.HandleAsync(link, u, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    // One bad update must not wedge the bot: it is skipped, and logged.
                    log.LogWarning(ex, "Telegram update {UpdateId} for bot {BotId} failed", u.UpdateId, link.BotId);
                }

                offset = u.UpdateId + 1;
                try
                {
                    using var scope = scopes.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                    await db.TelegramBots.Where(t => t.BotId == link.BotId)
                        .ExecuteUpdateAsync(s => s.SetProperty(t => t.UpdateOffset, offset), CancellationToken.None);
                }
                catch (Exception ex) { log.LogWarning(ex, "Saving the Telegram offset for bot {BotId} failed", link.BotId); }
            }
        }
    }

    private async Task RecordErrorAsync(int botId, string message, CancellationToken ct)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = DateTime.UtcNow;
            var text = message.Length > 1000 ? message[..1000] : message;
            await db.TelegramBots.Where(t => t.BotId == botId)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.LastError, text).SetProperty(t => t.LastErrorAt, now), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { log.LogWarning(ex, "Recording a Telegram error failed"); }
    }

    private async Task ClearErrorAsync(int botId, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.TelegramBots.Where(t => t.BotId == botId && t.LastError != null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.LastError, (string?)null).SetProperty(t => t.LastErrorAt, (DateTime?)null), ct);
    }

    private static string Fingerprint(string token) => TelegramTokenProtector.Hash(token);
}
