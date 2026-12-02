namespace TheKrystalShip.Llm.Backends.LlamaCpp;

/// <summary>
/// Knobs that exist only on llama.cpp's <c>llama-server</c>. Bound from the nested
/// <c>Llm:LlamaCpp</c> section. The model, endpoint and context window live on
/// <see cref="LlmBackendOptions"/> because they mean the same thing to every backend; sampling and
/// what depends on the model family live on its profile (<see cref="Profiles.ModelProfile"/>).
/// <para>
/// The server itself is configured by its launch flags, not from here — context size
/// (<c>-c</c>), KV cache type, batch sizes and the draft model are argv on the unit that starts
/// it. What remains here is what a single request can still choose.
/// </para>
/// </summary>
public class LlamaCppOptions
{
    public const string Section = "Llm:LlamaCpp";

    /// <summary>
    /// Bearer token, when the server was started with <c>--api-key</c>. Blank sends no
    /// Authorization header, which is what a loopback-bound server wants.
    /// </summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// Whether the model may request several tool calls in one turn. llama-server disables this
    /// unless the request asks for it. Left off: the agent loop dispatches a round at a time, and
    /// one call per round is the behaviour every prompt and eval case was written against.
    /// </summary>
    public bool ParallelToolCalls { get; set; }

    /// <summary>
    /// How hard the model is pushed to answer with a tool call rather than prose. Blank leaves the
    /// choice to the model, which is what a conversation wants; <c>required</c> makes every answer a
    /// call, which is what an extraction wants — one tool with a fixed schema, and prose from it is
    /// an answer nothing downstream can read.
    /// <para>
    /// It is sent only on a request that offers tools at all, because a server asked to require a
    /// call from an empty set has nothing it can do but fail.
    /// </para>
    /// </summary>
    public string? ToolChoice { get; set; }

    /// <summary>
    /// The most seconds a generation may stay silent once its stream has begun before it is ended as
    /// one that wrote nothing. A healthy generation streams every token, reasoning and tool-call
    /// arguments included, a few hundredths of a second apart. After a tool result Gemma 4 can instead
    /// reopen its empty reasoning channel over and over, and the server's reasoning parser holds all of
    /// it back: measured, 35 seconds of generation with nothing sent, then the loop in a burst. Ending
    /// the generation there hands the turn back to the agent loop, which asks once more. The wait for
    /// the stream to begin (the server reading the prompt) is not counted. 0 turns it off.
    /// </summary>
    public int HeldOutputSeconds { get; set; } = 12;
}
