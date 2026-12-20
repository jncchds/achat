using AChat.Core.Interfaces;
using AChat.Core.Models;
using Allm.Http;

namespace AChat.Infrastructure.Llm;

/// <summary>Maps a preset to an Allm endpoint (§4.1). No provider code belongs here: a missing feature belongs in Allm.</summary>
/// <param name="options">Tests only; null means the app's defaults.</param>
public sealed class LlmProviderFactory(AllmClientOptions? options = null) : ILlmProviderFactory
{
    /// <summary>Where Ollama runs when the preset has no endpoint: on the Docker host.</summary>
    private static readonly Uri DefaultOllamaUrl = new("http://host.docker.internal:11434");

    private static readonly Uri DefaultOpenAiUrl = new("https://api.openai.com/v1");

    // The audit log and the usage quota hold the provider's own token counts, never an estimate (§4.4).
    private readonly AllmClientOptions _options = options ?? new AllmClientOptions { EstimateMissingUsage = false };

    public ILlmChatClient CreateChatClient(LlmPresetConfig config) => AllmFactory.Create(ChatEndpoint(config), _options);

    public ILlmEmbeddingClient CreateEmbeddingClient(LlmPresetConfig config) => AllmFactory.Create(EmbeddingEndpoint(config), _options);

    public ILlmModelLister CreateModelLister(LlmPresetConfig config) =>
        // Someone is waiting for the list: fail at once rather than retry.
        AllmFactory.Create(ChatEndpoint(config) with { MaxRetries = 0, MaxRateLimitRetries = 0 }, _options);

    private static LlmEndpoint ChatEndpoint(LlmPresetConfig config) => new()
    {
        Kind = config.Provider switch
        {
            LlmProvider.Ollama => LlmProviderKind.Ollama,
            LlmProvider.OpenAI => LlmProviderKind.OpenAi,
            LlmProvider.OpenAICompatible => LlmProviderKind.OpenAiCompatible,
            LlmProvider.GoogleAIStudio => LlmProviderKind.Gemini,
            _ => throw new NotSupportedException($"Provider '{config.Provider}' is not supported."),
        },
        BaseUrl = !string.IsNullOrWhiteSpace(config.Endpoint) ? Url(config.Endpoint) : config.Provider switch
        {
            LlmProvider.Ollama => DefaultOllamaUrl,
            LlmProvider.OpenAICompatible => DefaultOpenAiUrl,
            _ => null, // the provider's public address
        },
        ApiKey = config.ApiKey,
        Model = config.GenerationModel,
        Timeout = TimeSpan.FromMilliseconds(config.TimeoutMs > 0 ? config.TimeoutMs : LlmPresetConfig.DefaultTimeoutMs),
        MaxRetries = Math.Max(0, config.MaxRetries),
        MaxRateLimitRetries = Math.Max(0, config.MaxRetries),
        RetryBaseDelay = TimeSpan.FromMilliseconds(Math.Max(0, config.RetryBaseDelayMs)),
    };

    /// <summary>
    /// The same endpoint with the embedding model. Google's embeddings stay on its OpenAI-compatible
    /// layer, which made the vectors already stored.
    /// </summary>
    private static LlmEndpoint EmbeddingEndpoint(LlmPresetConfig config)
    {
        var endpoint = ChatEndpoint(config) with { Model = config.EmbeddingModel };
        if (config.Provider != LlmProvider.GoogleAIStudio) return endpoint;
        var url = endpoint.BaseUrl?.ToString().TrimEnd('/');
        return endpoint with
        {
            Kind = LlmProviderKind.GeminiOpenAi,
            BaseUrl = url is null || url.EndsWith("/openai", StringComparison.OrdinalIgnoreCase) ? endpoint.BaseUrl : new Uri(url + "/openai"),
        };
    }

    private static Uri Url(string endpoint) =>
        Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out var url) && url.Scheme is "http" or "https"
            ? url
            : throw new LlmException(LlmErrorKind.Configuration, $"The endpoint '{endpoint}' is not a web address.");
}
