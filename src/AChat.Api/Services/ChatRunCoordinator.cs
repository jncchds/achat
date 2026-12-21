using System.Collections.Concurrent;
using AChat.Api.Hubs;
using AChat.Core.Models;
using Microsoft.AspNetCore.SignalR;

namespace AChat.Api.Services;

/// <summary>Refused start: a run for this (bot, user) is already in flight (§4.2).</summary>
public sealed class ChatBusyException() : Exception(Text)
{
    /// <summary>One wording for every transport (web and Telegram say the same thing).</summary>
    public const string Text = "This bot is already working on a reply — wait for it to finish, or stop it.";
}

/// <summary>
/// One in-flight run for a (bot, user). The accumulated text is what a re-attaching
/// client is given; the CTS is what Stop cancels.
/// </summary>
public sealed class ChatRun
{
    public required int BotId { get; init; }
    public required int UserId { get; init; }
    /// <summary>Where the run was started from (web or Telegram).</summary>
    public required MessageSource Source { get; init; }
    /// <summary>True for a "try again" run (no new user message).</summary>
    public required bool IsRetry { get; init; }
    public required CancellationTokenSource Cts { get; init; }
    public int? UserMessageId { get; set; }
    public readonly System.Text.StringBuilder Content = new();
    public readonly System.Text.StringBuilder Reasoning = new();

    internal readonly TaskCompletionSource Saved = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Completes once the user's turn is on the record (or the run ended without one —
    /// refused, failed early). The Telegram bridge confirms an update only after this.
    /// </summary>
    public Task UserTurnSaved => Saved.Task;
}

/// <summary>
/// Something besides the web that wants to know about runs — the Telegram bridge
/// (typing indicator, failure notices). Called best-effort: an observer that throws
/// never affects the run.
/// </summary>
public interface IChatRunObserver
{
    void OnStarted(ChatRun run);

    /// <summary>
    /// The run ended. <paramref name="result"/> is null when it ended by an exception
    /// (refused by the kill switch, bot not found, timeout, stopped before anything was
    /// persisted) — then <paramref name="error"/> is the message shown to the user, or
    /// null for a stop.
    /// </summary>
    void OnFinished(ChatRun run, ChatService.ChatRunResult? result, string? error);
}

/// <summary>
/// The in-flight runs of every transport (§4.2): one run per (bot, user), whether it
/// was started on the web or in Telegram, so a second start from either side is
/// refused with the same message. Generation runs detached, in its own DI scope, and
/// its events go to the SignalR group of that (bot, user) — every tab the user has
/// open on the bot — plus the registered <see cref="IChatRunObserver"/>s.
///
/// Group events (client-side names):
///   chat.started   { botId, messageId, retry, source, userContent?, createdAt }
///   chat.delta     { delta }
///   chat.reasoning { delta }
///   chat.tool      { tool, connection }   — an MCP tool call is starting (docs/mcp-book.md §3.3)
///   chat.completed { assistantMessageId, content, complete, promptTokens, completionTokens, totalTokens, recalledMemoryIds, mood, moodChanged, remembered, traitChanges?, toolCalls }
///   chat.stopped   {}
///   chat.failed    { message }
/// </summary>
public sealed class ChatRunCoordinator(
    IServiceScopeFactory scopes,
    IHubContext<ChatHub> hub,
    IEnumerable<IChatRunObserver> observers,
    ILogger<ChatRunCoordinator> log)
{
    private readonly ConcurrentDictionary<(int BotId, int UserId), ChatRun> _active = new();
    private readonly IChatRunObserver[] _observers = observers.ToArray();

    /// <summary>SignalR group of one conversation; the user id comes from the token, so no one joins another's.</summary>
    public static string Group(int botId, int userId) => $"conv:{botId}:{userId}";

    public ChatRun? Get(int botId, int userId) => _active.GetValueOrDefault((botId, userId));

    public bool IsBusy(int botId, int userId) => _active.ContainsKey((botId, userId));

    /// <summary>A fresh turn. Throws <see cref="ChatBusyException"/> while a run is in flight.</summary>
    public ChatRun Send(int botId, int userId, string content, MessageSource source)
    {
        var run = Register(botId, userId, source, retry: false);
        Go(run, (chat, cb, ct) => chat.RunAsync(botId, userId, content,
            m => cb.Started(m, content), cb.Delta, cb.Reasoning, ct, source, cb.Tool));
        return run;
    }

    /// <summary>"Try again" (§12b). Throws <see cref="ChatBusyException"/> while a run is in flight.</summary>
    public ChatRun Retry(int botId, int userId, MessageSource source)
    {
        var run = Register(botId, userId, source, retry: true);
        Go(run, (chat, cb, ct) => chat.RetryLastAsync(botId, userId,
            m => cb.Started(m, null), cb.Delta, cb.Reasoning, ct, cb.Tool));
        return run;
    }

    /// <summary>Explicit stop — whichever side started the run. False when nothing is in flight.</summary>
    public bool Stop(int botId, int userId)
    {
        if (!_active.TryGetValue((botId, userId), out var run)) return false;
        try { run.Cts.Cancel(); } catch (ObjectDisposedException) { return false; }
        return true;
    }

    private ChatRun Register(int botId, int userId, MessageSource source, bool retry)
    {
        var run = new ChatRun
        {
            BotId = botId,
            UserId = userId,
            Source = source,
            IsRetry = retry,
            Cts = new CancellationTokenSource(),
        };
        if (!_active.TryAdd((botId, userId), run))
        {
            run.Cts.Dispose();
            throw new ChatBusyException();
        }
        return run;
    }

    /// <summary>The relay callbacks handed to <see cref="ChatService"/> for one run.</summary>
    private sealed class Callbacks(ChatRunCoordinator owner, ChatRun run)
    {
        public Task Started(int messageId, string? userContent)
        {
            run.UserMessageId = messageId;
            run.Saved.TrySetResult();
            owner.Relay(run, "chat.started", new
            {
                botId = run.BotId,
                messageId,
                retry = run.IsRetry,
                source = run.Source,
                userContent,
                createdAt = DateTime.UtcNow,
            });
            return Task.CompletedTask;
        }

        public Task Delta(string d)
        {
            lock (run.Content) run.Content.Append(d);
            owner.Relay(run, "chat.delta", new { delta = d });
            return Task.CompletedTask;
        }

        public Task Tool(ChatService.ToolStatus status)
        {
            owner.Relay(run, "chat.tool", new { tool = status.Tool, connection = status.Connection });
            return Task.CompletedTask;
        }

        public Task Reasoning(string d)
        {
            lock (run.Reasoning) run.Reasoning.Append(d);
            owner.Relay(run, "chat.reasoning", new { delta = d });
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// Run the turn on a background thread in its <b>own DI scope</b> — independent of
    /// whoever started it, so it outlives the page (§4.2).
    /// </summary>
    private void Go(ChatRun run,
        Func<ChatService, Callbacks, CancellationToken, Task<ChatService.ChatRunResult>> start)
    {
        Notify(o => o.OnStarted(run));
        _ = Task.Run(async () =>
        {
            ChatService.ChatRunResult? result = null;
            string? error = null;
            using var scope = scopes.CreateScope();
            try
            {
                var chat = scope.ServiceProvider.GetRequiredService<ChatService>();
                result = await start(chat, new Callbacks(this, run), run.Cts.Token);

                if (result.Failed)
                {
                    error = result.Error ?? "Generation failed.";
                    Relay(run, "chat.failed", new { message = error });
                }
                else if (result.Canceled)
                {
                    Relay(run, "chat.stopped", new { });
                }
                else
                {
                    Relay(run, "chat.completed", new
                    {
                        assistantMessageId = result.AssistantMessageId,
                        content = result.AssistantContent,
                        complete = true,
                        promptTokens = result.PromptTokens,
                        completionTokens = result.CompletionTokens,
                        totalTokens = result.TotalTokens,
                        recalledMemoryIds = result.RecalledMemoryIds,
                        mood = result.Mood,
                        moodChanged = result.MoodChanged,
                        remembered = result.Remembered,
                        traitChanges = result.TraitChanges is { } tc
                            ? new { added = tc.Added, retired = tc.Retired }
                            : null,
                        toolCalls = result.ToolCalls,
                    });
                }
            }
            catch (OperationCanceledException) when (run.Cts.IsCancellationRequested)
            {
                // Stopped before generation produced anything — nothing was persisted.
                Relay(run, "chat.stopped", new { });
            }
            catch (Exception ex)
            {
                // A provider timeout is a TaskCanceledException without a user stop.
                // Kill switch / quota / "nothing to retry" surface the same way.
                error = ex is OperationCanceledException ? "The model request timed out." : ex.Message;
                Relay(run, "chat.failed", new { message = error });
            }
            finally
            {
                _active.TryRemove(new KeyValuePair<(int, int), ChatRun>((run.BotId, run.UserId), run));
                run.Saved.TrySetResult();
                Notify(o => o.OnFinished(run, result, error));
                run.Cts.Dispose();
            }
        });
    }

    private void Notify(Action<IChatRunObserver> call)
    {
        foreach (var o in _observers)
        {
            try { call(o); }
            catch (Exception ex) { log.LogWarning(ex, "Chat run observer {Observer} failed", o.GetType().Name); }
        }
    }

    /// <summary>Best-effort delivery to every tab watching this conversation: no watcher, or a dead one, never affects the run.</summary>
    private void Relay(ChatRun run, string method, object payload)
    {
        try
        {
            _ = hub.Clients.Group(Group(run.BotId, run.UserId)).SendAsync(method, payload)
                .ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }
        catch
        {
            // Watcher gone — the run continues.
        }
    }
}
