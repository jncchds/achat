using AChat.Core.Models;

namespace AChat.Core.Interfaces;

/// <summary>How to reach a model, resolved from an <see cref="LlmPreset"/> (key decrypted).</summary>
public sealed record LlmPresetConfig
{
    public const int DefaultTimeoutMs = 120_000;

    public required LlmProvider Provider { get; init; }

    /// <summary>Blank means the family's default address.</summary>
    public required string Endpoint { get; init; }

    public string? ApiKey { get; init; }
    public string? GenerationModel { get; init; }
    public string? EmbeddingModel { get; init; }

    /// <summary>The whole call; for a stream, the wait for the first piece and the longest silence after it.</summary>
    public int TimeoutMs { get; init; } = DefaultTimeoutMs;

    /// <summary>
    /// Transient-failure retries (§4.5): extra attempts after the first, for connection
    /// errors, timeouts, and HTTP 408/429/5xx. 0 disables retrying. Default 2.
    /// </summary>
    public int MaxRetries { get; init; } = 2;

    /// <summary>Base delay for exponential backoff between retries, in ms (§4.5). Default 1000.</summary>
    public int RetryBaseDelayMs { get; init; } = 1000;

    public static LlmPresetConfig From(LlmPreset preset, string? apiKey) => new()
    {
        Provider = preset.Provider,
        Endpoint = preset.BaseEndpoint,
        ApiKey = apiKey,
        GenerationModel = preset.GenerationModel,
        EmbeddingModel = preset.EmbeddingModel,
        TimeoutMs = preset.TimeoutMs ?? DefaultTimeoutMs,
    };
}

/// <summary>
/// Turns a preset into Allm clients (github.com/jncchds/ALLM, §4.1). Allm owns everything between
/// AChat and the provider: wire formats, timeouts, retries, parameter fallback, reasoning
/// extraction and error classification (<see cref="LlmException"/>). Clients are cheap — make
/// one per use.
/// </summary>
public interface ILlmProviderFactory
{
    /// <summary>A chat client. Its default model is the generation model; a request may name another.</summary>
    ILlmChatClient CreateChatClient(LlmPresetConfig config);

    /// <summary>A client for the preset's embedding model. Embed through <see cref="EmbeddingExtensions.EmbedTextsAsync"/>.</summary>
    ILlmEmbeddingClient CreateEmbeddingClient(LlmPresetConfig config);

    /// <summary>The model catalogue for "Load models" and "Test connection" (§3).</summary>
    ILlmModelLister CreateModelLister(LlmPresetConfig config);
}

public static class EmbeddingExtensions
{
    /// <summary>
    /// One vector per text, in order, each text embedded exactly as given. Allm would add the model
    /// family's task prefix (<c>search_document: </c>…) by default; the memories already stored were
    /// embedded without it, and mixing the two ruins the search (§5.7).
    /// </summary>
    public static async Task<IReadOnlyList<float[]>> EmbedTextsAsync(
        this ILlmEmbeddingClient client, IReadOnlyList<string> texts, CancellationToken ct = default) =>
        (await client.EmbedAsync(new EmbeddingRequest { Inputs = texts, ApplyTaskPrefix = false }, ct)).Vectors;
}
