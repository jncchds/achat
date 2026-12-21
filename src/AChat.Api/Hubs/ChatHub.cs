using AChat.Api.Services;
using AChat.Core.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace AChat.Api.Hubs;

/// <summary>
/// The web transport for chat (§4.2). Runs live in <see cref="ChatRunCoordinator"/>,
/// shared with the Telegram bridge: generation is <b>detached from the browser</b>
/// (leaving the page drops only the relay), there is one run per (bot, user) across
/// transports, and Stop/Retry act on that run whichever side started it.
///
/// Every connection that touches a bot joins that conversation's group, so all of the
/// user's open tabs — and turns started in Telegram — stream live. Event names and
/// payloads: see <see cref="ChatRunCoordinator"/>.
/// </summary>
[Authorize]
public class ChatHub(ChatRunCoordinator runs) : Hub
{
    private int _userId => int.Parse(Context.User!.FindFirst("sub")!.Value);

    /// <summary>One fresh turn: starts a detached run; the invoke resolves immediately (§4.2).</summary>
    public async Task SendAsync(int botId, string content)
    {
        await JoinAsync(botId);
        Start(() => runs.Send(botId, _userId, content, MessageSource.Web));
    }

    /// <summary>
    /// "Try again" (§12b): re-run the last turn that has no complete reply — a
    /// failed or stopped turn is not a dead end.
    /// </summary>
    public async Task RetryLastAsync(int botId)
    {
        await JoinAsync(botId);
        Start(() => runs.Retry(botId, _userId, MessageSource.Web));
    }

    /// <summary>"Stop generating" (§4.2) — explicit cancel, whichever side started the run.</summary>
    public Task StopAsync(int botId)
    {
        runs.Stop(botId, _userId);
        return Task.CompletedTask;
    }

    /// <summary>What an in-flight run has produced so far (for a re-attaching client).</summary>
    public sealed record ReattachState(int? UserMessageId, string Content, string Reasoning, bool Retry, MessageSource Source);

    /// <summary>
    /// Watch this bot's conversation (page load, or a reconnect): this connection joins
    /// the conversation's group and the caller gets what an in-flight run has streamed
    /// so far. Null when nothing is in flight.
    /// </summary>
    public async Task<ReattachState?> ReattachAsync(int botId)
    {
        await JoinAsync(botId);
        if (runs.Get(botId, _userId) is not { } run) return null;

        string content, reasoning;
        lock (run.Content) content = run.Content.ToString();
        lock (run.Reasoning) reasoning = run.Reasoning.ToString();
        return new ReattachState(run.UserMessageId, content, reasoning, run.IsRetry, run.Source);
    }

    private Task JoinAsync(int botId) =>
        Groups.AddToGroupAsync(Context.ConnectionId, ChatRunCoordinator.Group(botId, _userId));

    private static void Start(Func<ChatRun> start)
    {
        try { start(); }
        catch (ChatBusyException ex) { throw new HubException(ex.Message); }
    }
}
