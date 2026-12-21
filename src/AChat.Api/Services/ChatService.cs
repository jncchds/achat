using AChat.Api.Services.Mcp;
using AChat.Api.Services.Telegram;
using Allm.Output;
using AChat.Core;
using AChat.Core.Interfaces;
using AChat.Core.Models;
using AChat.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace AChat.Api.Services;

/// <summary>
/// One turn of conversation: persist the user's message, retrieve memories, assemble
/// the prompt, stream the reply, persist it, and log the interaction (§4.4). All
/// provider errors are captured — the log is the debugging surface.
/// </summary>
public sealed class ChatService
{
    private readonly AppDbContext _db;
    private readonly ILlmProviderFactory _factory;
    private readonly IApiKeyProtector _keys;
    private readonly MemoryRetriever _memories;
    private readonly IConfiguration _config;
    private readonly ILogger<ChatService> _log;
    private readonly int _historyTurns;
    private readonly TimeSpan _gapThreshold;
    private readonly PromptBudget _budget;
    private readonly int _maxMemories;
    private readonly float _dedupThreshold, _supersedeThreshold;
    private readonly int _moodMinTurns;
    private readonly int _moodMinMinutes;
    private readonly TraitLimits _traitLimits;
    private readonly int _cooldownHours;
    private readonly bool _telegram;
    private readonly McpToolbox? _tools;

    public sealed record ChatRunResult(
        int UserMessageId,
        int? AssistantMessageId,
        string AssistantContent,
        bool Canceled,
        bool Failed,
        string? Error,
        int? PromptTokens,
        int? CompletionTokens,
        int? TotalTokens,
        IReadOnlyList<int> RecalledMemoryIds,
        string? Mood = null,
        bool MoodChanged = false,
        int Remembered = 0,
        PersonaTraits.Summary? TraitChanges = null,
        int ToolCalls = 0);

    public ChatService(AppDbContext db, ILlmProviderFactory factory, IApiKeyProtector keys,
        MemoryRetriever memories, IConfiguration config, ILogger<ChatService> log,
        McpToolbox? tools = null)
    {
        _tools = tools;
        _db = db;
        _factory = factory;
        _keys = keys;
        _memories = memories;
        _config = config;
        _log = log;
        _historyTurns = config.GetValue("Chat:HistoryTurns", 20);
        _gapThreshold = TimeSpan.FromMinutes(config.GetValue("Chat:GapThresholdMinutes", 360));
        _budget = PromptBudget.FromConfiguration(config);
        _maxMemories = config.GetValue("Turn:MaxMemories", 3);
        _dedupThreshold = config.GetValue("Memory:DedupThreshold", 0.92f);
        _supersedeThreshold = config.GetValue("Memory:SupersedeThreshold", 0.85f);
        _moodMinTurns = config.GetValue("Turn:MoodMinTurns", 6);
        _moodMinMinutes = config.GetValue("Turn:MoodMinMinutes", 30);
        _traitLimits = TraitLimits.From(config);
        _cooldownHours = config.GetValue("Evolution:CooldownHours", 12);
        _telegram = config.GetValue("Telegram:Enabled", true);
    }

    /// <summary>
    /// Applies the envelope's mood (§4.7), damped so it cannot swing: a change is
    /// accepted only when there is no mood yet, or at least <c>Turn:MoodMinTurns</c>
    /// user turns and <c>Turn:MoodMinMinutes</c> minutes have passed since the last one.
    /// Dropped changes are noted on the interaction. Saved with the turn.
    /// </summary>
    private async Task<bool> ApplyMoodAsync(
        Conversation conversation, string newMood, int userMessageId, List<string> notes)
    {
        var current = conversation.Mood ?? "";
        if (string.Equals(current, newMood, StringComparison.OrdinalIgnoreCase)) return false;
        if (current.Length > 0 && conversation.MoodChangedAt is { } changedAt)
        {
            var turns = await _db.Messages.CountAsync(m =>
                m.ConversationId == conversation.Id && m.Role == MessageRole.User
                && m.Id > conversation.MoodChangedAtMessageId && m.Id <= userMessageId);
            var minutes = (DateTime.UtcNow - changedAt).TotalMinutes;
            if (turns < _moodMinTurns || minutes < _moodMinMinutes)
            {
                notes.Add($"MoodDamped: '{newMood}' (held '{current}' for {turns} turns / {(int)minutes} min)");
                return false;
            }
        }
        conversation.Mood = newMood.Length == 0 ? null : newMood;
        conversation.MoodChangedAt = DateTime.UtcNow;
        conversation.MoodChangedAtMessageId = userMessageId;
        return true;
    }

    public async Task<ChatRunResult> RunAsync(
        int botId,
        int userId,
        string content,
        Func<int, Task> onStart,
        Func<string, Task> onContentDelta,
        Func<string, Task> onReasoningDelta,
        CancellationToken ct,
        MessageSource source = MessageSource.Web,
        Func<ToolStatus, Task>? onTool = null)
    {
        content = content.Trim();
        if (content.Length == 0)
            throw new ArgumentException("Message is empty.");

        var bot = await ResolveBotAsync(botId, userId);
        await EnsureUsableAsync(bot);

        // The chain of thought is relayed only when the creator enabled it (§2.5).
        // It is always persisted and logged (§4.4) — this controls display only.
        var reasoning = bot.ShowThinking ? onReasoningDelta : _ => Task.CompletedTask;

        // ── Timeline: one continuous conversation per (bot, user) (§2.3) ────────
        var conversation = await _db.Conversations
            .FirstOrDefaultAsync(c => c.BotId == botId && c.UserId == userId);
        if (conversation is null)
        {
            conversation = new Conversation
            {
                BotId = botId,
                UserId = userId,
                CreatedAt = DateTime.UtcNow,
                LastMessageAt = DateTime.UtcNow,
            };
            _db.Conversations.Add(conversation);
        }

        var userMessage = new Message
        {
            Conversation = conversation,
            Role = MessageRole.User,
            Content = content,
            CreatedAt = DateTime.UtcNow,
            Source = source,
        };
        _db.Messages.Add(userMessage);
        conversation.LastMessageAt = userMessage.CreatedAt;
        // One timeline, two windows: a web turn is quoted into the user's Telegram chat
        // with this bot, committed together with the turn (Telegram bridge §3.1).
        if (source == MessageSource.Web && _telegram)
            await TelegramMirror.QueueEchoAsync(_db, botId, userId, userMessage);
        await _db.SaveChangesAsync();

        // The user's turn is on the record — the client can now show the run as started.
        if (onStart is not null) await SafeRelay(() => onStart(userMessage.Id));

        return await RunGenerationAsync(bot, userId, conversation, userMessage,
            onContentDelta, reasoning, onTool, ct);
    }

    /// <summary>A tool call in progress, for the chat's status line (docs/mcp-book.md §3.3).</summary>
    public sealed record ToolStatus(string Tool, string? Connection);

    /// <summary>
    /// "Try again" (§12b): re-run generation for the last user message that has no
    /// complete reply — a failed turn is no longer a dead end.
    ///
    /// - last message is a user turn (no reply at all) → retry it;
    /// - last message is a partial assistant turn (<c>IsComplete = false</c>, a stop
    ///   or a failure) → the partial is deleted and the user turn before it is
    ///   retried;
    /// - the last turn already completed → <see cref="NothingToRetryException"/>.
    ///
    /// No new user message is appended — the timeline keeps its shape. The kill
    /// switch and the usage quota apply exactly as to a fresh turn: a retry spends
    /// the key.
    /// </summary>
    public async Task<ChatRunResult> RetryLastAsync(
        int botId,
        int userId,
        Func<int, Task> onStart,
        Func<string, Task> onContentDelta,
        Func<string, Task> onReasoningDelta,
        CancellationToken ct,
        Func<ToolStatus, Task>? onTool = null)
    {
        var bot = await ResolveBotAsync(botId, userId);
        await EnsureUsableAsync(bot);

        // Same display rule as a fresh turn (§2.5).
        var reasoning = bot.ShowThinking ? onReasoningDelta : _ => Task.CompletedTask;

        var conversation = await _db.Conversations
            .FirstOrDefaultAsync(c => c.BotId == botId && c.UserId == userId)
            ?? throw new KeyNotFoundException($"No conversation with bot {botId} yet.");

        var last = await _db.Messages
            .Where(m => m.ConversationId == conversation.Id)
            .OrderByDescending(m => m.Id)
            .FirstOrDefaultAsync(ct)
            ?? throw new NothingToRetryException("The conversation is empty — nothing to retry.");

        Message target;
        if (last.Role == MessageRole.User)
        {
            target = last; // the turn went unanswered — retry it
        }
        else if (!last.IsComplete)
        {
            // The last reply is a partial (stopped or failed) — drop it and retry
            // the user turn it was answering.
            var previous = await _db.Messages
                .Where(m => m.ConversationId == conversation.Id && m.Id < last.Id)
                .OrderByDescending(m => m.Id)
                .FirstOrDefaultAsync(ct)
                ?? throw new NothingToRetryException("Nothing to retry.");
            if (previous.Role != MessageRole.User)
                throw new NothingToRetryException("Nothing to retry.");
            _db.Messages.Remove(last);
            await _db.SaveChangesAsync(ct);
            target = previous;
        }
        else
        {
            throw new NothingToRetryException("The last turn already completed — nothing to retry.");
        }

        if (onStart is not null) await SafeRelay(() => onStart(target.Id));

        return await RunGenerationAsync(bot, userId, conversation, target,
            onContentDelta, reasoning, onTool, ct);
    }

    /// <summary>
    /// Relay callbacks are best-effort (§4.2): the run outlives its transport. A dead
    /// browser (navigated away, network drop) must not kill the generation — the reply
    /// is persisted no matter what, and the client can re-attach or simply find it in
    /// the timeline when it comes back. Only explicit Stop cancels.
    /// </summary>
    private async Task SafeRelay(Func<Task> relay)
    {
        try
        {
            await relay();
        }
        catch (Exception ex)
        {
            _log.LogDebug("Relay callback failed ({Message}) — the run continues", ex.Message);
        }
    }

    /// <summary>
    /// Resolve the bot for this user — owner or approved invitee (§2.5); everyone
    /// else gets not-found, not forbidden.
    /// </summary>
    private async Task<Bot> ResolveBotAsync(int botId, int userId)
    {
        return await _db.Bots.Include(b => b.Preset)
            .FirstOrDefaultAsync(b => b.Id == botId
                && (b.OwnerId == userId
                    || _db.BotAccesses.Any(a => a.BotId == b.Id && a.UserId == userId)))
            ?? throw new KeyNotFoundException($"Bot {botId} not found for user {userId}.");
    }

    /// <summary>
    /// Kill switch + usage quota (§12a, §2.5). Checked before any persistence or
    /// LLM call: a suspended / quota-exceeded bot spends no key and logs no
    /// interaction — a retry is subject to the same check.
    /// </summary>
    private async Task EnsureUsableAsync(Bot bot)
    {
        if (bot.Suspended)
            throw new BotUnavailableException(
                "This bot has been paused by its creator. Please try again later.")
            {
                Suspended = true,
            };
        if (bot.MaxInteractions is > 0)
        {
            var used = await _db.LlmInteractions.CountAsync(i => i.BotId == bot.Id);
            if (used >= bot.MaxInteractions)
                throw new BotUnavailableException(
                    $"This bot has reached its usage limit ({bot.MaxInteractions} interactions). " +
                    "Ask its creator to raise the limit in the bot settings.")
                {
                    QuotaExceeded = true,
                };
        }
    }

    /// <summary>
    /// The generation half of a turn: provider, memory retrieval, prompt assembly,
    /// streaming, persistence, the interaction log, and recall stats. Shared by a
    /// fresh turn and a retry (§12b).
    /// </summary>
    private async Task<ChatRunResult> RunGenerationAsync(
        Bot bot, int userId, Conversation conversation, Message userMessage,
        Func<string, Task> onContentDelta,
        Func<string, Task> onReasoningDelta,
        Func<ToolStatus, Task>? onTool,
        CancellationToken ct)
    {
        var preset = bot.Preset;

        // ── Provider ─────────────────────────────────────────────────────────────

        string? apiKey = null;
        if (preset.ApiKeyEncrypted is not null)
        {
            try
            {
                apiKey = _keys.Unprotect(Convert.ToBase64String(preset.ApiKeyEncrypted));
            }
            catch (System.Security.Cryptography.CryptographicException)
            {
                throw new LlmException(LlmErrorKind.Configuration,
                    "The stored API key could not be decrypted — the Data Protection key ring " +
                    "is unavailable (e.g. the database was restored without its key material). " +
                    "Re-enter the API key in the preset editor.");
            }
        }

        var config = LlmPresetConfig.From(preset, apiKey);
        var chat = _factory.CreateChatClient(config);
        var embeddings = _factory.CreateEmbeddingClient(config);

        // ── Memory retrieval (§5.4) — best-effort: a retrieval failure degrades to
        //    a memoryless turn, it never blocks the conversation ─────────────────
        var now = DateTime.UtcNow;
        var recalled = new List<ScoredMemory>();
        if (!string.IsNullOrWhiteSpace(preset.EmbeddingModel))
        {
            try
            {
                var queryVectors = await embeddings.EmbedTextsAsync([userMessage.Content], ct);
                var candidates = await _memories.SearchAsync(
                    _db, preset.EmbeddingModel, bot.Id, userId,
                    queryVectors[0], _memories.TopK * 4, ct);
                recalled = MemoryRetriever.Select(candidates, now, _memories);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _log.LogWarning(ex, "Memory retrieval failed for bot {BotId} — continuing without memories", bot.Id);
            }
        }

        // ── Prompt assembly (§5.5, §5.9, §2.4) ─────────────────────────────────
        // System block: persona (core → evolved traits → directives) →
        // current time in the user's zone → memories → summary.
        var user = await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId);
        var summary = await _db.ConversationSummaries.AsNoTracking()
            .FirstOrDefaultAsync(s => s.BotId == bot.Id && s.UserId == userId);

        // The bot's current personality layers (§2.4): the latest evolved-traits
        // version and the active directives — directives last, so they win ties.
        // Traits can be offered (and retired by id) only to the creator with evolution on (§4.7).
        var offerTraits = PersonaTraits.CanChange(bot, userId);
        var evolvedTraits = PersonaTraits.RenderForPrompt(
            await PersonaTraits.ActiveAsync(_db, bot.Id, ct), withIds: offerTraits);
        var directives = await _db.BotDirectives.AsNoTracking()
            .Where(d => d.BotId == bot.Id && d.IsActive)
            .OrderBy(d => d.Id)
            .Select(d => d.Text)
            .ToListAsync(ct);

        recalled = _budget.TrimMemories(recalled);
        var memoryBlock = recalled.Count > 0
            ? MemoryRetriever.BuildMemoryBlock(recalled, now)
            : null;
        var systemBlock = PromptAssembly.BuildSystemBlock(
            bot, user?.Timezone, now, summary, _budget, memoryBlock,
            evolvedTraits, directives,
            conversation.Mood, conversation.MoodChangedAt, envelope: true,
            envelopeMemories: !string.IsNullOrWhiteSpace(preset.EmbeddingModel),
            envelopeTraits: offerTraits);

        // Recent history: last N turns verbatim, with gap markers where the silence
        // was long enough to be noticed (§5.9.2).
        var historyRaw = await _db.Messages
            .AsNoTracking()
            .Where(m => m.ConversationId == conversation.Id && m.Id < userMessage.Id)
            .OrderByDescending(m => m.Id)
            .Take(_historyTurns)
            .ToListAsync();
        historyRaw.Reverse();

        var history = PromptAssembly.BuildHistoryMessages(historyRaw, _gapThreshold);

        // Budget: history drops oldest first (§5.5).
        history = DropOldestOverBudget(history, _budget.HistoryTokens);

        var requestMessages = new List<LlmMessage> { LlmMessage.System(systemBlock) };
        requestMessages.AddRange(history);

        // The user came back after a long absence — the gap between the window's end
        // and this new message gets a marker, prefixed to the new message (§5.9.2).
        var returnGap = historyRaw.Count > 0
            ? PromptAssembly.FormatReturnGap(historyRaw[^1].CreatedAt, now, _gapThreshold)
            : null;
        requestMessages.Add(LlmMessage.User(
            (returnGap is null ? "" : returnGap + "\n") + userMessage.Content));

        // ── MCP tools (docs/mcp-book.md §3.3): tool rounds first, the envelope last ──
        var notes = new List<string>();
        await using var tools = await ToolsForTurnAsync(bot, userId, notes, ct);
        var maxToolRounds = tools is null ? 0 : _tools!.MaxToolRounds;
        if (tools is not null)
            requestMessages[0] = LlmMessage.System(systemBlock + "\n" + PromptAssembly.BuildToolInstructions());

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var contentBuilder = new System.Text.StringBuilder();
        // §4.7: relays only the envelope's "reply" text; a plain-text answer passes through.
        var streamer = new StreamingJsonField("reply") { PassPlainText = true };
        var relayedAny = false;
        var reasoningBuilder = new System.Text.StringBuilder();
        LlmResponse? response = null; // the whole answer, on the last chunk
        // Set once the model has finished; the last chunk may still be waiting for the usage.
        bool finished = false;
        string? finishReason = null;

        bool canceled = false, failed = false;
        string? error = null;
        int? inputTokens = null, outputTokens = null; // summed over the rounds
        var toolRounds = 0;

        while (true)
        {
            // Each round streams; a round that ends in tool calls is answered and the model
            // goes again. Past the round limit the tools stay defined (the history holds
            // calls) but the model may not call them.
            var request = new LlmRequest
            {
                Messages = requestMessages,
                Model = preset.GenerationModel,
                Temperature = preset.Temperature,
                MaxTokens = preset.MaxTokens,
                Tools = tools?.Definitions,
                ToolChoice = tools is not null && toolRounds >= maxToolRounds ? LlmToolChoice.None : null,
            };
            contentBuilder.Clear();
            streamer = new StreamingJsonField("reply") { PassPlainText = true };
            response = null;
            (finished, finishReason) = (false, null);

            try
            {
                await foreach (var chunk in chat.StreamAsync(request, ct))
                {
                    if (chunk.TextDelta is { } text)
                    {
                        contentBuilder.Append(text);
                        var replyDelta = streamer.Push(text);
                        if (!relayedAny) replyDelta = replyDelta.TrimStart(); // a plain answer keeps its leading blanks
                        relayedAny |= replyDelta.Length > 0;
                        if (replyDelta.Length > 0) await SafeRelay(() => onContentDelta(replyDelta));
                    }
                    if (chunk.ReasoningDelta is { } thought)
                    {
                        reasoningBuilder.Append(thought);
                        await SafeRelay(() => onReasoningDelta(thought));
                    }
                    // Some servers name a finish reason and then go on writing.
                    if (chunk.FinishReason is not null) (finished, finishReason) = (true, chunk.RawFinishReason);
                    else if (chunk.TextDelta is not null || chunk.ReasoningDelta is not null) (finished, finishReason) = (false, null);
                    if (chunk.Completed is not null) (response, finished, finishReason) = (chunk.Completed, true, chunk.Completed.RawFinishReason);
                }
            }
            // Only the tail was lost (a stop or a dropped connection): a completed call, without usage (§4.2).
            catch (Exception ex) when (finished)
            {
                _log.LogDebug(ex, "The stream ended early after the model had finished (bot {BotId})", bot.Id);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                canceled = true;
                error = "Stopped by the user.";
            }
            catch (Exception ex)
            {
                failed = true;
                error = LlmErrors.Describe(ex);
            }

            if (response?.Usage is { } u)
            {
                if (u.InputTokens is { } i) inputTokens = (inputTokens ?? 0) + i;
                if (u.OutputTokens is { } o) outputTokens = (outputTokens ?? 0) + o;
            }
            if (canceled || failed || tools is null || response is not { ToolCalls.Count: > 0 }) break;
            if (toolRounds >= maxToolRounds)
            {
                notes.Add($"ToolCallsIgnored: {response.ToolCalls.Count} past the round limit");
                break;
            }

            toolRounds++;
            if (relayedAny) notes.Add($"ToolRoundText: round {toolRounds} showed text before calling tools");
            if (response.Notes.Count > 0) notes.AddRange(response.Notes);
            requestMessages.Add(response.ToAssistantMessage());
            try
            {
                foreach (var call in response.ToolCalls)
                {
                    if (onTool is not null)
                        await SafeRelay(() => onTool(new ToolStatus(call.Name, tools.ConnectionOf(call.Name))));
                    var (result, isError) = await tools.CallAsync(call, toolRounds, ct);
                    requestMessages.Add(LlmMessage.ToolResult(call.Id, call.Name, result, isError));
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                canceled = true;
                error = "Stopped by the user.";
                break;
            }
        }

        stopwatch.Stop();

        // ── Persist the assistant turn (partial on cancel, per §4.2) ────────────
        int? assistantMessageId = null;
        // The model's answer (the envelope), logged as-is. The finished answer wins over the pieces:
        // only with the whole text can a lone </think> be told from the reply.
        var fullContent = response?.Text ?? contentBuilder.ToString();
        var reasoning = response is not null && toolRounds == 0 ? response.Reasoning
            : reasoningBuilder.Length > 0 ? reasoningBuilder.ToString() : null;
        var usage = inputTokens is null && outputTokens is null
            ? response?.Usage
            : new LlmUsage(inputTokens, outputTokens);
        var completed = !canceled && !failed;
        // §4.7: the stored / shown reply is the envelope's "reply" only. A partial (stop /
        // failure) keeps whatever reply text had streamed; a garbled envelope never loses
        // the turn, it just applies no side effects.
        var envelope = completed
            ? TurnEnvelope.Parse(fullContent, streamer.Value)
            : new TurnEnvelope(streamer.IsJson ? streamer.Value : fullContent, false, null, false);
        var replyText = envelope.Reply;
        if (completed && fullContent.Length > 0 && !envelope.Valid) notes.Add("EnvelopeInvalid");
        if (response is not null) notes.AddRange(response.Notes); // e.g. a parameter the server refused
        var moodChanged = false;
        var remembered = 0;
        PersonaTraits.Summary? traitSummary = null;
        PersonaVersion? traitVersion = null;
        if (completed && envelope.Valid && envelope.MoodSet)
            moodChanged = await ApplyMoodAsync(conversation, envelope.Mood!, userMessage.Id, notes);

        if (replyText.Length > 0)
        {
            var assistant = new Message
            {
                Conversation = conversation,
                Role = MessageRole.Assistant,
                Content = replyText,
                Reasoning = reasoning,
                IsComplete = !canceled && !failed,
                CreatedAt = DateTime.UtcNow,
            };
            _db.Messages.Add(assistant);
            conversation.LastMessageAt = assistant.CreatedAt;
            // The reply (or the partial) goes to Telegram too, whichever side asked (§3.2).
            if (_telegram)
                await TelegramMirror.QueueReplyAsync(_db, bot, userId, assistant, canceled, failed);
            await _db.SaveChangesAsync();
            assistantMessageId = assistant.Id;

            // The turn is finished: a stop that arrives now must not cost it its memories, traits or log.
            // §4.7: memories the bot chose to keep. Best-effort — an embedding or SQL
            // failure never costs the user their reply; it is noted on the interaction.
            if (completed && envelope.Valid && envelope.Memories is { Count: > 0 })
            {
                if (string.IsNullOrWhiteSpace(preset.EmbeddingModel))
                    notes.Add("MemoriesIgnored: preset has no embedding model");
                else
                {
                    try
                    {
                        var wanted = envelope.Memories.Take(_maxMemories).ToList();
                        var written = await MemoryWriter.StoreAsync(_db, embeddings, preset.EmbeddingModel,
                            bot.Id, userId, wanted, assistant.Id, _dedupThreshold, _supersedeThreshold, CancellationToken.None);
                        remembered = written.Stored.Count;
                        notes.Add($"Remembered {written.Stored.Count} of {envelope.Memories.Count} " +
                                  $"(ids {string.Join(",", written.Stored)}; superseded {written.Superseded.Count})");
                    }
                    catch (Exception ex)
                    {
                        _log.LogWarning(ex, "Storing bot memories failed for bot {BotId}", bot.Id);
                        notes.Add("MemoriesFailed: " + ex.Message);
                    }
                }
            }
        }
        else if (failed || canceled)
        {
            await _db.SaveChangesAsync();
        }

        // §4.7: the bot's own trait changes — creator only, evolution on, guardrails, versioned.
        if (completed && envelope.Valid && envelope.Traits is not null && assistantMessageId is { } traitMsgId)
        {
            try
            {
                (traitSummary, traitVersion) = await PersonaTraits.ApplyBotChangesAsync(
                    _db, bot, userId, envelope.Traits, traitMsgId, _traitLimits, _cooldownHours, notes, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Applying trait changes failed for bot {BotId}", bot.Id);
                notes.Add("TraitsFailed: " + ex.Message);
            }
        }

        // ── Interaction log — every call, success or failure (§4.4) ─────────────
        var requestBody = System.Text.Json.JsonSerializer.Serialize(
            requestMessages
                .Select(m => new
                {
                    role = m.Role.ToString().ToLowerInvariant(),
                    content = m.Text,
                    tool_calls = m.ToolCalls?.Select(c => new { id = c.Id, name = c.Name, arguments = c.ArgumentsJson }).ToList(),
                    tool_call_id = m.ToolCallId,
                })
                .ToList(),
            LogJson);

        var interaction = new LlmInteraction
        {
            Purpose = InteractionPurpose.Chat,
            BotId = bot.Id,
            UserId = userId,
            PresetId = preset.Id,
            Provider = preset.Provider,
            Model = preset.GenerationModel,
            Endpoint = string.IsNullOrWhiteSpace(preset.BaseEndpoint) ? "(default)" : preset.BaseEndpoint,
            RequestBody = requestBody,
            Reasoning = reasoning,
            ResponseContent = fullContent.Length > 0 ? fullContent : error,
            PromptTokens = usage?.InputTokens,
            CompletionTokens = usage?.OutputTokens,
            TotalTokens = usage?.Total,
            FinishReason = finishReason,
            Failed = failed || canceled,
            FailureReason = error,
            Notes = notes.Count > 0 ? string.Join("; ", notes) : null,
            RecalledMemoryIds = recalled.Count > 0
                ? System.Text.Json.JsonSerializer.Serialize(recalled.Select(m => m.Memory.Id).ToArray())
                : null,
            ToolCalls = tools is { Calls.Count: > 0 }
                ? System.Text.Json.JsonSerializer.Serialize(tools.Calls, McpToolbox.JsonOptions)
                : null,
            CreatedAt = DateTime.UtcNow,
        };
        _db.LlmInteractions.Add(interaction);

        // Recall stats (§5.8): LastRecalledAt / RecallCount feed the ranking's recency
        // signal and the viewer's "last recalled" column.
        if (!failed && recalled.Count > 0)
        {
            var recalledIds = recalled.Select(m => m.Memory.Id).ToArray();
            var rows = await _db.Memories.Where(m => recalledIds.Contains(m.Id)).ToListAsync();
            foreach (var m in rows)
            {
                m.LastRecalledAt = interaction.CreatedAt;
                m.RecallCount += 1;
            }
        }

        await _db.SaveChangesAsync();
        if (traitVersion is not null)
        {
            traitVersion.InteractionId = interaction.Id; // audit trail back to the turn
            await _db.SaveChangesAsync();
        }

        return new ChatRunResult(
            userMessage.Id,
            assistantMessageId,
            replyText,
            canceled,
            failed,
            error,
            usage?.InputTokens,
            usage?.OutputTokens,
            usage?.Total,
            recalled.Select(m => m.Memory.Id).ToArray(),
            conversation.Mood,
            moodChanged,
            remembered,
            traitSummary,
            tools?.Calls.Count ?? 0);
    }

    private static readonly System.Text.Json.JsonSerializerOptions LogJson = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>The turn's MCP tools, or null. Best-effort: a lookup failure means a turn without tools, noted.</summary>
    private async Task<McpTurnTools?> ToolsForTurnAsync(Bot bot, int userId, List<string> notes, CancellationToken ct)
    {
        if (_tools is null) return null;
        try
        {
            return await _tools.ForTurnAsync(bot, userId, notes, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _log.LogWarning(ex, "Loading MCP tools failed for bot {BotId} — continuing without tools", bot.Id);
            notes.Add("McpFailed: " + ex.Message);
            return null;
        }
    }

    /// <summary>History budget: keep the newest messages, drop oldest first (§5.5).</summary>
    private static List<LlmMessage> DropOldestOverBudget(List<LlmMessage> history, int maxTokens)
    {
        if (maxTokens <= 0) return history;
        var used = 0;
        var kept = new List<LlmMessage>();
        for (var i = history.Count - 1; i >= 0; i--)
        {
            var tokens = TokenEstimate.Count(history[i].Text ?? "");
            if (used + tokens > maxTokens && kept.Count > 0) break;
            used += tokens;
            kept.Insert(0, history[i]);
        }
        return kept;
    }

    private static string Truncate(string? s, int max) =>
        string.IsNullOrEmpty(s) ? "" : (s.Length <= max ? s : s[..max] + "…");
}
