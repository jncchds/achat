using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AChat.Api.Services.Telegram;

// ── Bot API shapes (only the fields the bridge reads) ─────────────────────────────

public sealed record TgUser(long Id, bool IsBot, string FirstName, string? LastName, string? Username)
{
    public string FullName => string.IsNullOrWhiteSpace(LastName) ? FirstName : $"{FirstName} {LastName}";
}

public sealed record TgChat(long Id, string Type);

public sealed record TgMessage(long MessageId, TgUser? From, TgChat Chat, long Date, string? Text);

public sealed record TgCallbackQuery(string Id, TgUser From, TgMessage? Message, string? Data);

public sealed record TgUpdate(long UpdateId, TgMessage? Message, TgMessage? EditedMessage, TgCallbackQuery? CallbackQuery);

/// <summary>A Bot API call that Telegram answered with ok=false (or a transport failure, Code = 0).</summary>
public sealed class TelegramApiException(int code, string description, int? retryAfter = null)
    : Exception($"Telegram {(code == 0 ? "unreachable" : $"error {code}")}: {description}")
{
    public int Code { get; } = code;
    public string Description { get; } = description;
    /// <summary>Seconds to wait, on 429.</summary>
    public int? RetryAfter { get; } = retryAfter;

    /// <summary>Telegram refuses the token (revoked, or never valid).</summary>
    public bool Unauthorized => Code == 401 || Code == 404;
    /// <summary>The user blocked the bot / deleted their account / never started it.</summary>
    public bool Forbidden => Code == 403;
}

/// <summary>
/// The few Bot API methods the bridge uses, over plain HTTP. Deliberately not an
/// IHttpClientFactory client: its default logging writes request URIs, and Bot API
/// URIs carry the token (/bot&lt;token&gt;/method) — tokens are never logged (§7.3).
/// The base URL is configurable (<c>Telegram:ApiBaseUrl</c>) so tests run against a mock.
/// </summary>
public sealed class TelegramApi : IDisposable
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly HttpClient _http;
    private readonly string _base;

    public TelegramApi(IConfiguration config)
    {
        _base = (config["Telegram:ApiBaseUrl"] is { Length: > 0 } b ? b : "https://api.telegram.org").TrimEnd('/');
        // Long polls hold the request for PollTimeoutSeconds; each call passes its own timeout.
        _http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
    }

    public Task<TgUser> GetMeAsync(string token, CancellationToken ct) =>
        CallAsync<TgUser>(token, "getMe", null, TimeSpan.FromSeconds(20), ct);

    public Task<TgUpdate[]> GetUpdatesAsync(string token, long offset, int timeoutSeconds, CancellationToken ct) =>
        CallAsync<TgUpdate[]>(token, "getUpdates", new
        {
            offset,
            timeout = timeoutSeconds,
            allowed_updates = new[] { "message", "edited_message", "callback_query" },
        }, TimeSpan.FromSeconds(timeoutSeconds + 15), ct);

    public Task<TgMessage> SendMessageAsync(string token, long chatId, string html, string? replyMarkupJson, CancellationToken ct) =>
        CallAsync<TgMessage>(token, "sendMessage", new
        {
            chat_id = chatId,
            text = html,
            parse_mode = "HTML",
            link_preview_options = new { is_disabled = true },
            reply_markup = Markup(replyMarkupJson),
        }, TimeSpan.FromSeconds(30), ct);

    /// <summary>Edits a sent message; with no markup the inline keyboard is removed.</summary>
    public Task EditMessageTextAsync(string token, long chatId, long messageId, string html, string? replyMarkupJson, CancellationToken ct) =>
        CallAsync<JsonElement>(token, "editMessageText", new
        {
            chat_id = chatId,
            message_id = messageId,
            text = html,
            parse_mode = "HTML",
            link_preview_options = new { is_disabled = true },
            reply_markup = Markup(replyMarkupJson ?? """{"inline_keyboard":[]}"""),
        }, TimeSpan.FromSeconds(30), ct);

    public Task AnswerCallbackQueryAsync(string token, string callbackQueryId, string? text, CancellationToken ct) =>
        CallAsync<JsonElement>(token, "answerCallbackQuery", new { callback_query_id = callbackQueryId, text },
            TimeSpan.FromSeconds(15), ct);

    public Task SendTypingAsync(string token, long chatId, CancellationToken ct) =>
        CallAsync<JsonElement>(token, "sendChatAction", new { chat_id = chatId, action = "typing" },
            TimeSpan.FromSeconds(15), ct);

    public Task SetMyCommandsAsync(string token, IEnumerable<(string Command, string Description)> commands, CancellationToken ct) =>
        CallAsync<JsonElement>(token, "setMyCommands", new
        {
            commands = commands.Select(c => new { command = c.Command, description = c.Description }).ToArray(),
        }, TimeSpan.FromSeconds(15), ct);

    public Task DeleteWebhookAsync(string token, CancellationToken ct) =>
        CallAsync<JsonElement>(token, "deleteWebhook", new { drop_pending_updates = false }, TimeSpan.FromSeconds(15), ct);

    private static JsonElement? Markup(string? json) =>
        json is null ? null : JsonDocument.Parse(json).RootElement.Clone();

    private sealed record Envelope<T>(bool Ok, T? Result, int? ErrorCode, string? Description, EnvelopeParameters? Parameters);
    private sealed record EnvelopeParameters(int? RetryAfter);

    private async Task<T> CallAsync<T>(string token, string method, object? args, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        HttpResponseMessage resp;
        try
        {
            resp = await _http.PostAsJsonAsync($"{_base}/bot{token}/{method}", args ?? new { }, Json, cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TelegramApiException(0, $"{method} timed out");
        }
        catch (HttpRequestException ex)
        {
            // The message never contains the URI, but keep it short and token-free regardless.
            throw new TelegramApiException(0, ex.HttpRequestError.ToString());
        }

        using (resp)
        {
            Envelope<T>? env = null;
            try { env = await resp.Content.ReadFromJsonAsync<Envelope<T>>(Json, cts.Token); }
            catch (JsonException) { /* not a Bot API answer */ }

            if (env is { Ok: true, Result: not null }) return env.Result;
            throw new TelegramApiException(
                env?.ErrorCode ?? (int)resp.StatusCode,
                env?.Description ?? $"HTTP {(int)resp.StatusCode}",
                env?.Parameters?.RetryAfter);
        }
    }

    public void Dispose() => _http.Dispose();
}
