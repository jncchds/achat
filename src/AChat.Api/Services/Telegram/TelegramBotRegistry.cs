using System.Collections.Concurrent;

namespace AChat.Api.Services.Telegram;

/// <summary>
/// The Telegram bots being served right now (kept by <see cref="TelegramHostService"/>):
/// decrypted tokens stay in memory only, for the sender and the typing indicator.
/// Also the throttle for refusals to unlinked senders, and the "reconcile now" nudge.
/// </summary>
public sealed class TelegramBotRegistry
{
    public sealed record Entry(int BotId, string Token, string Username);

    private readonly ConcurrentDictionary<int, Entry> _bots = new();
    private readonly ConcurrentDictionary<(int BotId, long TelegramUserId), DateTime> _refused = new();
    private readonly SemaphoreSlim _nudge = new(0);

    public Entry? Get(int botId) => _bots.GetValueOrDefault(botId);
    public void Set(Entry e) => _bots[e.BotId] = e;
    public void Remove(int botId) => _bots.TryRemove(botId, out _);
    public IReadOnlyCollection<int> BotIds => _bots.Keys.ToArray();

    /// <summary>Ask the host to re-read the bot links now (a link was added, changed or removed).</summary>
    public void Nudge()
    {
        if (_nudge.CurrentCount == 0) _nudge.Release();
    }

    /// <summary>Waits for a nudge or the timeout, whichever comes first.</summary>
    public Task WaitForNudgeAsync(TimeSpan timeout, CancellationToken ct) => _nudge.WaitAsync(timeout, ct);

    /// <summary>
    /// True at most once per window for an unlinked sender writing to a bot (§1): the
    /// refusal is polite, not a chat partner for spam.
    /// </summary>
    public bool AllowRefusal(int botId, long telegramUserId, TimeSpan window)
    {
        var now = DateTime.UtcNow;
        if (_refused.TryGetValue((botId, telegramUserId), out var last) && now - last < window) return false;
        _refused[(botId, telegramUserId)] = now;
        if (_refused.Count > 10_000)
            foreach (var k in _refused.Where(kv => now - kv.Value >= window).Select(kv => kv.Key).ToList())
                _refused.TryRemove(k, out _);
        return true;
    }
}
