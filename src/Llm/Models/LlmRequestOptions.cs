namespace TheKrystalShip.Llm.Models;

/// <summary>
/// What one request chooses for itself. Every field is optional, and an unset field leaves the
/// backend's configured default (<see cref="Backends.LlmBackendOptions"/>, then the sampling rule for
/// the model, then the server's own) standing; only what is set is said on the wire.
/// </summary>
public sealed record LlmRequestOptions
{
    /// <summary>
    /// Whether the model reasons before answering. Unset reads <see cref="Backends.LlmBackendOptions.Think"/>.
    /// The value is sent in both states, because a template left to its default reasons.
    /// </summary>
    public bool? Think { get; init; }

    /// <summary>
    /// The answer is the harness's own work, not a reply to the person, so the model does not reason even where the host
    /// holds the person's choice of reasoning itself (a LiteRT-LM engine's host, which <see cref="Think"/> does not reach).
    /// A short answer would otherwise be spent on the reasoning.
    /// </summary>
    public bool WithoutThinking { get; init; }

    /// <summary>Sampling temperature. Unset reads the model profile's (<see cref="Profiles.ModelProfile.Temperature"/>).</summary>
    public double? Temperature { get; init; }

    /// <summary>Nucleus sampling cut-off. Unset reads the model profile's, then the server's own.</summary>
    public double? TopP { get; init; }

    /// <summary>Number of most probable tokens sampling is limited to. Unset reads the model profile's, then the server's own.</summary>
    public int? TopK { get; init; }

    /// <summary>
    /// How hard the model is pushed to answer with a tool call: <c>auto</c>, <c>required</c> or
    /// <c>none</c>. llama.cpp only, and only sent on a request that offers tools. Unset reads
    /// <c>Llm:LlamaCpp:ToolChoice</c>.
    /// </summary>
    public string? ToolChoice { get; init; }

    /// <summary>The most tokens the reply may run to. Unset leaves generation unbounded.</summary>
    public int? MaxTokens { get; init; }

    /// <summary>
    /// The llama.cpp slot that serves the request, which is what keeps a prompt family's cached
    /// prefix warm. The scheduler sets it; a caller that goes to a client directly may pin one. Ollama
    /// has no slots and ignores it.
    /// </summary>
    public int? Slot { get; init; }

    /// <summary>
    /// Where the running turn's own messages begin in the request, after the system prompt and the history the
    /// conversation replays. A backend that holds one conversation reads it to go on from the turn before, which it
    /// holds as the model read it, though the history replays that turn as it was recorded. Null says nothing.
    /// </summary>
    public int? TurnStart { get; init; }

    /// <summary>
    /// The request warms a conversation's prefix ahead of the person's message: everything before its last message, a
    /// placeholder, is the conversation's next request without its new message. A backend that holds one conversation
    /// opens it now and reads it whole, rather than when the next message is sent.
    /// </summary>
    public bool WarmsConversation { get; init; }

    /// <summary>
    /// How long the answer may stay silent once its stream has begun before it counts as one with nothing written, for a
    /// request where nothing is a right answer. Null leaves the backend's own time
    /// (<see cref="Backends.LlamaCpp.LlamaCppOptions.HeldOutputSeconds"/>), and the shorter of the two holds. llama.cpp only.
    /// </summary>
    public TimeSpan? EmptyAfterSilence { get; init; }
}
