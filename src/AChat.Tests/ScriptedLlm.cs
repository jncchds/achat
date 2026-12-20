using AChat.Infrastructure.Llm;
using Allm.Http;

namespace AChat.Tests;

/// <summary>AChat's own provider factory over Allm's fake server: real requests, no network, no waits between retries.</summary>
internal static class ScriptedLlm
{
    public static LlmProviderFactory Factory(FakeLlmServer server) => new(new AllmClientOptions
    {
        Handler = server,
        EstimateMissingUsage = false,
        Delay = (_, _) => Task.CompletedTask,
        ParamMemory = new ParamMemory(), // not the process-wide ones: tests must not affect each other
        QuotaGate = new QuotaGate(),
    });

    /// <summary>The text of every message in the request (OpenAI format), in order.</summary>
    public static List<string> Texts(this FakeRequest request) =>
        request.Messages!.Select(m => m!["content"]!.GetValue<string>()).ToList();

    public static FakeReply Reply(string content, string finish = "stop") => new() { Text = content, Finish = finish };

    public static FakeReply ContextError() => FakeReply.Raw(400,
        """{"error":{"code":"context_length_exceeded","message":"This model's maximum context length is 300 tokens."}}""");
}
