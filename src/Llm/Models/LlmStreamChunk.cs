namespace TheKrystalShip.Llm.Models;

/// <summary>
/// One frame of a streamed model response. A backend emits these incrementally; a frame may
/// carry a slice of the reply text (<see cref="ContentDelta"/>), a complete set of tool calls
/// (<see cref="ToolCalls"/>), the terminal <see cref="Done"/> marker, or any combination.
/// <para>
/// Observed with Ollama + gemma: a tool-calling turn emits the full <see cref="ToolCalls"/> in a
/// single non-final frame followed by a separate <see cref="Done"/> frame; a prose turn streams
/// <see cref="ContentDelta"/> token-by-token ending in an empty <see cref="Done"/> frame. The
/// agent loop accumulates content deltas and captures tool calls until it sees <see cref="Done"/>.
/// </para>
/// <para>
/// <see cref="FinishReason"/> rides the <see cref="Done"/> frame: why the generation stopped, as the backend
/// named it (<see cref="FinishReasons.Length"/> when it reached its token limit, <see cref="FinishReasons.Window"/> when the
/// window was full), or null when it named none.
/// </para>
/// </summary>
public sealed record LlmStreamChunk(
    string? ContentDelta,
    IReadOnlyList<LlmToolCall>? ToolCalls,
    bool Done,
    LlmUsage? Usage = null,
    string? ThinkingDelta = null,
    string? FinishReason = null);

/// <summary>The finish reasons the agent loop acts on.</summary>
public static class FinishReasons
{
    /// <summary>The generation reached its token limit and the reply is cut off.</summary>
    public const string Length = "length";

    /// <summary>The context window is full and the reply is cut off there.</summary>
    public const string Window = "window";
}
