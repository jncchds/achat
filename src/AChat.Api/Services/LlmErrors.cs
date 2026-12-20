namespace AChat.Api.Services;

/// <summary>The text of a failed model call for the chat, the admin panel and the interaction log (§4.4, §4.5).</summary>
public static class LlmErrors
{
    /// <summary>The HTTP status with the provider's own words where there are any, else Allm's message.</summary>
    public static string Describe(Exception ex) =>
        ex is LlmException { HttpStatus: { } status, ErrorBody: { Length: > 0 } body }
            ? $"Provider returned HTTP {status}: {body}"
            : ex.Message;
}
