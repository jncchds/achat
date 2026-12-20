using AChat.Api.Services;
using AChat.Core.Interfaces;
using AChat.Core.Models;
using AChat.Infrastructure.Llm;
using Xunit;

namespace AChat.Tests;

/// <summary>
/// A preset on its way to the provider (§4.1), against Allm's fake server: what AChat chooses,
/// not the wire formats Allm tests itself.
/// </summary>
public class LlmProviderFactoryTests
{
    private static LlmPresetConfig Config(LlmProvider provider, string? endpoint = null, string? key = "sekrit") => new()
    {
        Provider = provider,
        Endpoint = endpoint ?? FakeLlmServer.BaseHost + (provider == LlmProvider.GoogleAIStudio ? "/v1beta/openai" : "/v1"), // as presets were saved before Allm
        ApiKey = key,
        GenerationModel = provider == LlmProvider.GoogleAIStudio ? "models/gemini-2.5-flash" : "some-model",
        EmbeddingModel = "nomic-embed-text",
    };

    private static LlmRequest Hi => LlmRequest.From("You are Mira.", "hi");

    [Theory]
    [InlineData(LlmProvider.Ollama, "/api/chat")]
    [InlineData(LlmProvider.OpenAI, "/v1/chat/completions")]
    [InlineData(LlmProvider.OpenAICompatible, "/v1/chat/completions")]
    [InlineData(LlmProvider.GoogleAIStudio, "/v1beta/models/gemini-2.5-flash:streamGenerateContent")]
    public async Task Every_family_streams_a_reply_from_an_already_saved_preset(LlmProvider provider, string path)
    {
        var server = new FakeLlmServer { Default = FakeReply.WithReasoning("hello you", "thinking") };
        var text = new System.Text.StringBuilder();
        var done = await ScriptedLlm.Factory(server).CreateChatClient(Config(provider))
            .StreamToEndAsync(Hi, t => text.Append(t));

        Assert.Equal(path, server.LastRequest.Path);
        Assert.Equal("hello you", text.ToString());
        Assert.Equal(("hello you", "thinking"), (done.Text, done.Reasoning));
        Assert.Equal(11, done.Usage!.InputTokens);
        Assert.False(string.IsNullOrEmpty(done.RawFinishReason));
    }

    [Theory]
    [InlineData(LlmProvider.Ollama, "host.docker.internal:11434")]
    [InlineData(LlmProvider.OpenAI, "api.openai.com")]
    [InlineData(LlmProvider.OpenAICompatible, "api.openai.com")]
    [InlineData(LlmProvider.GoogleAIStudio, "generativelanguage.googleapis.com")]
    public async Task A_blank_endpoint_means_the_familys_default(LlmProvider provider, string host)
    {
        var seen = new HostRecorder(new FakeLlmServer());
        var factory = new LlmProviderFactory(new() { Handler = seen });
        await factory.CreateChatClient(Config(provider, "")).CompleteAsync(Hi);
        Assert.Equal(host, seen.Authority);
    }

    [Theory]
    [InlineData(LlmProvider.OpenAI)]
    [InlineData(LlmProvider.OpenAICompatible)]
    public async Task The_key_is_sent_as_a_bearer_token(LlmProvider provider)
    {
        var server = new FakeLlmServer();
        await ScriptedLlm.Factory(server).CreateChatClient(Config(provider)).CompleteAsync(Hi);
        Assert.Equal("Bearer sekrit", server.LastRequest.Header("authorization"));
    }

    [Theory]
    [InlineData(LlmProvider.Ollama)]
    [InlineData(LlmProvider.OpenAICompatible)]
    public async Task Without_a_key_no_authorization_is_sent(LlmProvider provider)
    {
        var server = new FakeLlmServer();
        await ScriptedLlm.Factory(server).CreateChatClient(Config(provider, key: null)).CompleteAsync(Hi);
        Assert.Null(server.LastRequest.Header("authorization"));
    }

    [Theory]
    [InlineData(LlmProvider.Ollama, "/api/embed")]
    [InlineData(LlmProvider.OpenAI, "/v1/embeddings")]
    [InlineData(LlmProvider.OpenAICompatible, "/v1/embeddings")]
    [InlineData(LlmProvider.GoogleAIStudio, "/v1beta/openai/embeddings")]
    public async Task Embeddings_send_the_text_as_is_like_the_stored_vectors(LlmProvider provider, string path)
    {
        var server = new FakeLlmServer { Default = FakeReply.Vectors([1f, 2f], [3f, 4f]) };
        var vectors = await ScriptedLlm.Factory(server).CreateEmbeddingClient(Config(provider)).EmbedTextsAsync(["a cat", "a dog"]);
        Assert.Equal([[1f, 2f], [3f, 4f]], vectors);
        Assert.Equal((path, "nomic-embed-text"), (server.LastRequest.Path, server.LastRequest.Model));
        Assert.Contains("\"a cat\"", server.LastRequest.Body); // no "search_document: "
    }

    [Theory]
    [InlineData(LlmProvider.Ollama)]
    [InlineData(LlmProvider.OpenAI)]
    [InlineData(LlmProvider.OpenAICompatible)]
    [InlineData(LlmProvider.GoogleAIStudio)]
    public async Task Models_are_listed(LlmProvider provider)
    {
        var server = new FakeLlmServer { Default = new FakeReply { Models = ["m1", "m2"] } };
        var models = await ScriptedLlm.Factory(server).CreateModelLister(Config(provider)).ListModelsAsync();
        Assert.Equal(["m1", "m2"], models.Select(m => m.Id));
    }

    [Fact]
    public async Task A_transient_failure_is_retried_twice_then_described_with_the_providers_words()
    {
        var server = new FakeLlmServer().Enqueue(FakeReply.Fail(FakeErrorKind.ServerError));
        var client = ScriptedLlm.Factory(server).CreateChatClient(Config(LlmProvider.OpenAICompatible));
        Assert.NotEmpty((await client.CompleteAsync(Hi)).Text);
        Assert.Equal(2, server.CallCount);

        server.Default = FakeReply.Raw(500, """{"error":"boom"}""");
        var ex = await Assert.ThrowsAsync<LlmException>(() => client.CompleteAsync(Hi));
        Assert.Equal(2 + 3, server.CallCount); // one call + MaxRetries = 2 (§4.5)
        Assert.Equal("""Provider returned HTTP 500: {"error":"boom"}""", LlmErrors.Describe(ex));
    }

    [Fact]
    public async Task Missing_usage_stays_unknown_rather_than_estimated()
    {
        var handler = new FakeLlmServer { Default = FakeReply.Ok("hi") with { Quirks = FakeQuirk.NoUsage } };
        var answer = await ScriptedLlm.Factory(handler).CreateChatClient(Config(LlmProvider.OpenAICompatible)).CompleteAsync(Hi);
        Assert.Null(answer.Usage?.InputTokens);
    }

    [Theory]
    [InlineData("localhost:1234/v1")]
    [InlineData("not a url")]
    public void A_malformed_endpoint_says_so(string endpoint) =>
        Assert.Equal(LlmErrorKind.Configuration, Assert.Throws<LlmException>(() =>
            new LlmProviderFactory().CreateChatClient(Config(LlmProvider.OpenAICompatible, endpoint))).Kind);

    private sealed class HostRecorder(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public string? Authority { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Authority = request.RequestUri!.Authority;
            return base.SendAsync(request, ct);
        }
    }
}
