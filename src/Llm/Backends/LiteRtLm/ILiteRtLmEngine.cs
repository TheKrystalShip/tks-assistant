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
}

/// <summary>A conversation as it opens: the system instruction, the tools declared, the history it starts with.</summary>
public sealed record LiteRtLmConversation(
    string SystemInstruction,
    IReadOnlyList<LiteRtLmTool> Tools,
    IReadOnlyList<LiteRtLmMessage> Messages);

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
/// the conversation with thinking on, apart from <see cref="Text"/>.
/// </summary>
public sealed record LiteRtLmChunk(
    string? Text = null,
    IReadOnlyList<LiteRtLmToolCall>? ToolCalls = null,
    bool Done = false,
    int PromptTokens = 0,
    int ResponseTokens = 0,
    string? Failure = null,
    string? Message = null,
    string? Thinking = null)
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
public sealed partial class LiteRtLmJsonContext : JsonSerializerContext;
