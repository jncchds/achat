using System.Collections.Concurrent;
using AChat.Core.Models;
using AChat.Infrastructure.Data;

namespace AChat.Api.Services.Telegram;

/// <summary>
/// The Telegram side of a run (§3.2, §4.2): "typing…" in the user's bot chat while the
/// bot works — whichever side started the turn — and, for turns started in Telegram,
/// a service message when the turn fails or is stopped before anything was written.
/// The reply itself is queued by <see cref="TelegramMirror"/> with the saved message.
/// </summary>
public sealed class TelegramRunObserver(
    IServiceScopeFactory scopes,
    TelegramApi api,
    TelegramBotRegistry registry,
    ILogger<TelegramRunObserver> log) : IChatRunObserver
{
    private static readonly TimeSpan TypingEvery = TimeSpan.FromSeconds(4);
    private readonly ConcurrentDictionary<ChatRun, CancellationTokenSource> _typing = new();

    public void OnStarted(ChatRun run)
    {
        if (registry.Get(run.BotId) is not { } link) return;
        var cts = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        _typing[run] = cts;
        var token = cts.Token; // read before OnFinished can dispose the source
        _ = Task.Run(async () =>
        {
            try
            {
                long? chatId;
                using (var scope = scopes.CreateScope())
                {
                    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                    chatId = await TelegramOutboxWriter.LiveChatAsync(db, run.BotId, run.UserId, token);
                }
                if (chatId is null) return;
                while (!token.IsCancellationRequested)
                {
                    try { await api.SendTypingAsync(link.Token, chatId.Value, token); }
                    catch (TelegramApiException) { return; } // best-effort; blocked / rate-limited
                    await Task.Delay(TypingEvery, token);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { log.LogDebug(ex, "Typing indicator failed"); }
        });
    }

    private static string Sentence(string s)
    {
        s = s.Trim();
        return TelegramFormat.Escape(s.Length > 0 && ".!?".Contains(s[^1]) ? s : s + ".");
    }

    public void OnFinished(ChatRun run, ChatService.ChatRunResult? result, string? error)
    {
        if (_typing.TryRemove(run, out var cts))
        {
            cts.Cancel();
            cts.Dispose();
        }
        if (run.Source != MessageSource.Telegram) return; // the web shows its own error

        string? notice;
        if (result is null)
            notice = error is null
                ? "Stopped."
                : $"Couldn't answer: {Sentence(error)}" + (run.IsRetry ? "" : " Send /retry to try again.");
        else if (result.Failed && result.AssistantMessageId is null)
            notice = $"Couldn't answer: {Sentence(error ?? "generation failed")} Send /retry to try again.";
        else
            notice = null; // a reply or a marked partial was mirrored with the message
        if (notice is null) return;

        _ = Task.Run(async () =>
        {
            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                if (await TelegramOutboxWriter.ServiceAsync(db, run.BotId, run.UserId, notice))
                    await db.SaveChangesAsync();
            }
            catch (Exception ex) { log.LogWarning(ex, "Queuing a Telegram failure notice failed"); }
        });
    }
}
