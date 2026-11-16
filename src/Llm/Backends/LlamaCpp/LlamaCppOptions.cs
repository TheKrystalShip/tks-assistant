namespace TheKrystalShip.Llm.Backends.LlamaCpp;

/// <summary>
/// Knobs that exist only on llama.cpp's <c>llama-server</c>. Bound from the nested
/// <c>Llm:LlamaCpp</c> section; the model, endpoint, context window and sampling live on
/// <see cref="LlmBackendOptions"/> because they mean the same thing to every backend.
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
    /// The chat-template variable that turns reasoning on, passed through
    /// <c>chat_template_kwargs</c> when <see cref="LlmBackendOptions.Think"/> is set. Templates
    /// spell it differently (<c>enable_thinking</c> is the common one), and a template that
    /// declares no such variable ignores it — thinking is a property of the template the server
    /// was launched with, not something a request can add.
    /// </summary>
    public string ThinkingTemplateKwarg { get; set; } = "enable_thinking";

    /// <summary>
    /// Special tokens the model may not sample on a request that has reasoning off and ends on the
    /// person's message. A Gemma 4 template then ends the prompt on an empty reasoning channel
    /// (<c>&lt;|channel&gt;thought\n&lt;channel|&gt;</c>), and the model sometimes answers by opening
    /// another, then another, until the generation cap: a cycle of four tokens, one of them a line
    /// break. Measured against a recorded request,
    /// 9 of 40 closing messages ran to the cap; with the opening token barred, 0 of 40.
    /// <para>
    /// A request that ends on a tool result is not barred: its prompt carries no empty channel, and the
    /// model opens one there before it answers, so barring the token leaves the reply as the word
    /// <c>thought</c>.
    /// </para>
    /// <para>
    /// Each string must tokenize to exactly one token on the server, which resolves them once through
    /// <c>POST /tokenize</c>; one that does not is skipped, so a model without the token is untouched.
    /// An empty array bars nothing.
    /// </para>
    /// </summary>
    public string[] TokensBarredWithoutThinking { get; set; } = ["<|channel>"];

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
