using AChat.Core.Models;
using AChat.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace AChat.Api.Services.Telegram;

/// <summary>
/// Drains <see cref="TelegramOutbox"/> (§3.3): strictly in order per chat (the oldest
/// pending row of a chat goes first, so an echo precedes its reply), 429 → wait
/// retry_after, transport errors → exponential backoff then dead, 403 → the chat is
/// marked blocked and its queue dropped, 400 → dead at once (the same request can't
/// succeed). HTML Telegram can't parse is resent as plain text.
/// </summary>
public sealed class TelegramOutboxSender(
    IServiceScopeFactory scopes,
    TelegramApi api,
    TelegramBotRegistry registry,
    IConfiguration config,
    ILogger<TelegramOutboxSender> log) : BackgroundService
{
    private readonly TimeSpan _tick = TimeSpan.FromMilliseconds(Math.Max(100, config.GetValue("Telegram:SendTickMs", 1000)));
    private readonly int _maxAttempts = Math.Max(1, config.GetValue("Telegram:MaxAttempts", 8));
    private readonly TimeSpan _retention = TimeSpan.FromDays(Math.Max(1, config.GetValue("Telegram:OutboxRetentionDays", 7)));
    private DateTime _lastPrune = DateTime.MinValue;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!config.GetValue("Telegram:Enabled", true)) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await DrainOnceAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { log.LogWarning(ex, "Telegram outbox pass failed"); }
            try { await Task.Delay(_tick, stoppingToken); } catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>One pass: send the due head of every chat's queue. Public for tests.</summary>
    public async Task DrainOnceAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = DateTime.UtcNow;

        var pending = await db.TelegramOutbox
            .Where(o => o.Status == TelegramOutboxStatus.Pending)
            .OrderBy(o => o.Id).Take(1000).ToListAsync(ct);
        var heads = pending.GroupBy(o => (o.BotId, o.ChatId)).Select(g => g.First())
            .Where(o => o.NextTryAt <= now).ToList();

        foreach (var row in heads)
        {
            // A bot that isn't being served (disabled, token undecryptable) holds its queue.
            if (registry.Get(row.BotId) is not { } link) continue;
            await SendAsync(db, link, row, ct);
            await db.SaveChangesAsync(ct);
        }

        if (now - _lastPrune > TimeSpan.FromHours(1))
        {
            _lastPrune = now;
            var cutoff = now - _retention;
            // Owner notifications stay while their request is pending: deciding edits them.
            await db.TelegramOutbox
                .Where(o => o.Status != TelegramOutboxStatus.Pending && o.CreatedAt < cutoff
                            && (o.AccessRequestId == null
                                || !db.AccessRequests.Any(r => r.Id == o.AccessRequestId && r.Status == AccessRequestStatus.Pending)))
                .ExecuteDeleteAsync(ct);
        }
    }

    private async Task SendAsync(AppDbContext db, TelegramBotRegistry.Entry link, TelegramOutbox row, CancellationToken ct)
    {
        row.Attempts++;
        try
        {
            if (row.Op == TelegramOutboxOp.Send)
            {
                var sent = await WithPlainFallback(html => api.SendMessageAsync(link.Token, row.ChatId, html, row.ReplyMarkup, ct), row.Text);
                row.TelegramMessageId = sent.MessageId;
            }
            else
            {
                var target = row.EditsOutboxId is { } tid ? await db.TelegramOutbox.FindAsync([tid], ct) : null;
                if (target?.TelegramMessageId is not { } messageId)
                {
                    Dead(row, "The message to edit was never sent.");
                    return;
                }
                try
                {
                    await WithPlainFallback(async html =>
                    {
                        await api.EditMessageTextAsync(link.Token, row.ChatId, messageId, html, row.ReplyMarkup, ct);
                        return 0;
                    }, row.Text);
                }
                catch (TelegramApiException ex) when (ex.Code == 400 && ex.Description.Contains("not modified", StringComparison.OrdinalIgnoreCase))
                {
                    // Already shows this text — the edit's goal is met.
                }
            }
            row.Status = TelegramOutboxStatus.Sent;
            row.SentAt = DateTime.UtcNow;
            row.LastFailure = null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (TelegramApiException ex) when (ex.Code == 429)
        {
            row.Attempts--; // rate limiting is not the message's fault
            row.NextTryAt = DateTime.UtcNow.AddSeconds(Math.Max(1, ex.RetryAfter ?? 5));
            row.LastFailure = Trim(ex.Message);
        }
        catch (TelegramApiException ex) when (ex.Forbidden)
        {
            // Blocked by the user (or the account is gone): stop writing to this chat until they write again.
            Dead(row, ex.Message);
            await db.TelegramChats.Where(c => c.BotId == row.BotId && c.ChatId == row.ChatId)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.BlockedAt, DateTime.UtcNow), ct);
            await db.TelegramOutbox.Where(o => o.BotId == row.BotId && o.ChatId == row.ChatId
                                               && o.Status == TelegramOutboxStatus.Pending && o.Id != row.Id)
                .ExecuteDeleteAsync(ct);
            log.LogInformation("Telegram chat {ChatId} of bot {BotId} blocked the bot", row.ChatId, row.BotId);
        }
        catch (TelegramApiException ex) when (ex.Code == 400 || ex.Unauthorized && row.Attempts >= _maxAttempts)
        {
            Dead(row, ex.Message);
        }
        catch (Exception ex)
        {
            row.LastFailure = Trim(ex.Message);
            if (row.Attempts >= _maxAttempts) Dead(row, ex.Message);
            else row.NextTryAt = DateTime.UtcNow.AddSeconds(Math.Min(600, 2 << Math.Min(row.Attempts, 9)));
        }
    }

    /// <summary>Telegram refuses HTML it can't parse ("can't parse entities"): resend the same text without tags.</summary>
    private static async Task<T> WithPlainFallback<T>(Func<string, Task<T>> call, string html)
    {
        try { return await call(html); }
        catch (TelegramApiException ex) when (ex.Code == 400 && ex.Description.Contains("parse entities", StringComparison.OrdinalIgnoreCase))
        {
            return await call(TelegramFormat.ToPlainHtml(html));
        }
    }

    private void Dead(TelegramOutbox row, string why)
    {
        row.Status = TelegramOutboxStatus.Dead;
        row.LastFailure = Trim(why);
        log.LogInformation("Telegram outbox row {Id} dead: {Why}", row.Id, row.LastFailure);
    }

    private static string Trim(string s) => s.Length > 2000 ? s[..2000] : s;
}
