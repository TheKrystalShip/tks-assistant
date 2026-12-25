using System.Text.Json;

namespace TheKrystalShip.Llm.Backends;

/// <summary>
/// Raised when the backend refuses a request because its prompt does not fit the window of the slot it
/// ran on. The loop answers it by compacting the context and sending the request again once.
/// </summary>
public sealed class ContextExceededException : Exception
{
    /// <summary>What a buffered call reports, and what a person is told when the retry also fails.</summary>
    public const string UserMessage = "The conversation no longer fits the model's context window.";

    /// <summary>What a person is told when their message alone is more than the window holds: a new conversation would not help.</summary>
    public const string MessageTooLong = "That message is too long for me to read. Send it in shorter parts.";

    /// <summary>Whether <paramref name="error"/> says that a turn ended because its request did not fit the window.</summary>
    public static bool Ended(string? error) => error is UserMessage or MessageTooLong;

    public ContextExceededException(int? promptTokens = null, int? contextWindow = null)
        : base(UserMessage)
    {
        PromptTokens = promptTokens;
        ContextWindow = contextWindow;
    }

    /// <summary>The prompt's size as the backend counted it, when it said.</summary>
    public int? PromptTokens { get; }

    /// <summary>The window the backend measured the prompt against, when it said.</summary>
    public int? ContextWindow { get; }

    /// <summary>
    /// Reads a backend's error response: an exception when the status and body say the prompt was too
    /// large, else <c>null</c>. llama-server answers 400 with an <c>exceed_context_size_error</c> body
    /// carrying <c>n_prompt_tokens</c> and <c>n_ctx</c>.
    /// </summary>
    public static ContextExceededException? From(int statusCode, string body)
    {
        if (statusCode != 400 || string.IsNullOrEmpty(body))
            return null;

        if (!body.Contains("exceed_context_size_error", StringComparison.Ordinal)
            && !body.Contains("exceeds the available context size", StringComparison.OrdinalIgnoreCase))
            return null;

        int? prompt = null;
        int? window = null;
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.Object)
            {
                if (error.TryGetProperty("n_prompt_tokens", out var p) && p.TryGetInt32(out var pt))
                    prompt = pt;
                if (error.TryGetProperty("n_ctx", out var c) && c.TryGetInt32(out var ct))
                    window = ct;
            }
        }
        catch (JsonException)
        {
            // The body names the condition; the figures are an extra.
        }

        return new ContextExceededException(prompt, window);
    }
}
