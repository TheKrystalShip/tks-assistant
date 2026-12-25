using System.Text.Json.Serialization;

using TheKrystalShip.Llm.Interfaces;

namespace TheKrystalShip.Llm.Backends.LiteRtLm;

/// <summary>
/// A LiteRT-LM engine in the host's process, as <see cref="LiteRtLmClient"/> drives it. The host runs the
/// engine (on Android, its Kotlin API); this library holds no LiteRT-LM code. An engine holds one
/// conversation at a time: <see cref="OpenAsync"/> replaces it, and <see cref="SendAsync"/> adds one message
/// to it and streams the model's answer. The records it takes and gives are registered in
/// <see cref="LiteRtLmJsonContext"/>, for a host that reaches the engine across a native boundary.
/// </summary>
public interface ILiteRtLmEngine
{
    /// <summary>Whether the loaded model reads pictures, and what one costs it.</summary>
    ImageInput Pictures { get; }

    /// <summary>Closes the open conversation, if any, and opens <paramref name="conversation"/>.</summary>
    Task OpenAsync(LiteRtLmConversation conversation, CancellationToken cancellationToken);

    /// <summary>
    /// Adds <paramref name="message"/> to the open conversation and streams the model's answer: text as it is
    /// written, the tool calls it makes, and a last chunk that is <see cref="LiteRtLmChunk.Done"/> with the
    /// token counts or that names a <see cref="LiteRtLmChunk.Failure"/>.
    /// </summary>
    IAsyncEnumerable<LiteRtLmChunk> SendAsync(LiteRtLmMessage message, int? maxTokens, CancellationToken cancellationToken);

    /// <summary>
    /// What the engine reads with: the model file it loaded and a fingerprint of everything else that changes the text
    /// it renders. An engine that does not say gives <see cref="LiteRtLmReading.Unknown"/>, and its tokens cannot be counted.
    /// </summary>
    Task<LiteRtLmReading> ReadAsync(CancellationToken cancellationToken) => Task.FromResult(LiteRtLmReading.Unknown);

    /// <summary>
    /// Renders, without answering, the prompt the model would read: the engine opens a conversation the way
    /// <see cref="OpenAsync"/> would and renders what <see cref="SendAsync"/> would prefill for the request's last message.
    /// The conversation is not the open one, and the open one is untouched. An engine that cannot render says so in the answer.
    /// </summary>
    Task<LiteRtLmRendering> RenderAsync(LiteRtLmRenderRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(new LiteRtLmRendering(Error: "The engine does not render prompts."));
}

/// <summary>
/// What an engine reads with, and what it holds. <paramref name="ModelFile"/> is the path of the model file it loaded,
/// whose tokenizer counts tokens. <paramref name="Fingerprint"/> changes whenever the engine would render the same
/// request to other text: another model, another reasoning choice. <paramref name="HeldTokens"/> is the engine's own
/// count of the conversation it holds now, the tokens of every message it prefilled and every token it decoded; null
/// when it holds none, is answering, or does not say. <paramref name="Open"/> is whether a conversation is open in the engine:
/// false once a host has let its model go, and while it has put an opening off to the first message. Null when it does not say.
/// </summary>
public sealed record LiteRtLmReading(string? ModelFile, string Fingerprint, int? HeldTokens = null, bool? Open = null)
{
    /// <summary>An engine that does not say what it reads with.</summary>
    public static LiteRtLmReading Unknown { get; } = new(null, "");
}

/// <summary>
/// A prompt to render: the conversation as it would open, and the message sent to it, which is the last of the
/// request. With no <paramref name="Last"/>, the conversation's own opening: its instruction, its tools and its history.
/// </summary>
public sealed record LiteRtLmRenderRequest(LiteRtLmConversation Conversation, LiteRtLmMessage? Last = null);

/// <summary>The text of a rendered prompt, or why the engine could not render it.</summary>
public sealed record LiteRtLmRendering(string? Text = null, string? Error = null);

/// <summary>
/// A conversation as it opens: the system instruction, the tools declared, the history it starts with. With
/// <paramref name="Prefill"/> the engine reads all of it as it opens, so the next message is read alone; without, it
/// reads it with the next message. <paramref name="Sampling"/> is how its answers are sampled; null leaves the engine's own. With
/// <paramref name="WithoutThinking"/> the model does not reason in it, whatever the person chose. With
/// <paramref name="Keep"/> later conversations are expected to open the same way: a host that can copies one it has read and
/// left untouched, instead of reading the opening again.
/// </summary>
public sealed record LiteRtLmConversation(
    string SystemInstruction,
    IReadOnlyList<LiteRtLmTool> Tools,
    IReadOnlyList<LiteRtLmMessage> Messages,
    bool Prefill = false,
    LiteRtLmSampling? Sampling = null,
    bool WithoutThinking = false,
    bool Keep = false);

/// <summary>
/// How the engine picks each token, for as long as the conversation is open. An engine given none falls back to a top-k
/// of 1 when the model file names none, which always takes the likeliest token.
/// </summary>
public sealed record LiteRtLmSampling(int TopK, double TopP, double Temperature);

/// <summary>A tool as the engine declares it: <paramref name="ParametersJson"/> is its parameters' JSON Schema.</summary>
public sealed record LiteRtLmTool(string Name, string Description, string ParametersJson);

/// <summary>
/// One message of a conversation. <see cref="Role"/> is <c>user</c>, <c>model</c>, <c>tool</c> or <c>system</c>:
/// a user message carries <see cref="Text"/> and <see cref="Images"/>, a model message its text and
/// <see cref="ToolCalls"/>, and a tool message the <see cref="ToolResponses"/> to the calls before it.
/// </summary>
public sealed record LiteRtLmMessage(
    string Role,
    string? Text = null,
    IReadOnlyList<LiteRtLmImage>? Images = null,
    IReadOnlyList<LiteRtLmToolCall>? ToolCalls = null,
    IReadOnlyList<LiteRtLmToolResponse>? ToolResponses = null)
{
    public const string User = "user";
    public const string Model = "model";
    public const string ToolRole = "tool";
    public const string System = "system";
}

/// <summary>A picture: its media type and its bytes.</summary>
public sealed record LiteRtLmImage(string MimeType, byte[] Bytes);

/// <summary>A call the model made, its arguments a JSON object.</summary>
public sealed record LiteRtLmToolCall(string Name, string ArgumentsJson);

/// <summary>What a tool answered, as the model reads it. Text that is a JSON object is the engine's structured response.</summary>
public sealed record LiteRtLmToolResponse(string Name, string Content);

/// <summary>
/// A piece of the model's answer. The last one is <see cref="Done"/> or carries a <see cref="Failure"/>.
/// <see cref="Thinking"/> is a piece of the reasoning the model writes before its answer when the host opened
/// the conversation with thinking on, apart from <see cref="Text"/>. On the <see cref="Done"/> chunk,
/// <see cref="PromptTokens"/> is what the conversation held when the answer began, the message just sent
/// included, and <see cref="ResponseTokens"/> what it decoded; <see cref="Prefill"/> is the text the engine prefilled
/// for that message, rendered by the conversation it was sent to just before it was sent (the whole prompt when the
/// conversation was new, the message alone when it went on); <see cref="Reopened"/> says the host opened the
/// conversation again from the messages it had been sent before answering this one.
/// </summary>
public sealed record LiteRtLmChunk(
    string? Text = null,
    IReadOnlyList<LiteRtLmToolCall>? ToolCalls = null,
    bool Done = false,
    int PromptTokens = 0,
    int ResponseTokens = 0,
    string? Failure = null,
    string? Message = null,
    string? Thinking = null,
    string? Prefill = null,
    bool Reopened = false)
{
    /// <summary>The engine could not parse a tool call the model wrote; its answer ends there.</summary>
    public const string UnreadableToolCall = "unreadable_tool_call";

    /// <summary>The engine failed; <see cref="Message"/> says how.</summary>
    public const string EngineFailed = "engine_failed";
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(LiteRtLmConversation))]
[JsonSerializable(typeof(LiteRtLmMessage))]
[JsonSerializable(typeof(LiteRtLmChunk))]
[JsonSerializable(typeof(LiteRtLmReading))]
[JsonSerializable(typeof(LiteRtLmRenderRequest))]
[JsonSerializable(typeof(LiteRtLmRendering))]
public sealed partial class LiteRtLmJsonContext : JsonSerializerContext;
