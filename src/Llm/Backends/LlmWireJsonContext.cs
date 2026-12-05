using System.Text.Json.Serialization;

using TheKrystalShip.Llm.Backends.LlamaCpp;
using TheKrystalShip.Llm.Backends.Ollama;

namespace TheKrystalShip.Llm.Backends;

/// <summary>
/// Source-generated serialization for everything a backend puts on the wire.
/// </summary>
/// <remarks>
/// <para>
/// The two request bodies are the whole of what this library serializes on the outbound path; the
/// tool schemas and tool-call arguments inside them are raw JSON written as they were given.
/// Declaring the bodies here is what lets a trimmed or ahead-of-time-compiled host talk to a model: a
/// reflective serializer needs types it can only discover at runtime, which such a host has thrown away.
/// </para>
/// <para>
/// Nothing configures the options. A wire body is compared byte for byte against what a server was
/// measured to accept, and an encoder or a naming policy set here would change every string in it.
/// The shapes carry their own <c>[JsonPropertyName]</c> and their own null handling, so a body reads
/// the same however it is serialized.
/// </para>
/// <para>
/// The answers of the token counter's two calls, the model detector's look at <c>/props</c> and the embedding server's
/// vectors are bound to shapes that declare only the fields read; the chat
/// responses are read with <c>JsonDocument</c>, so they need no entry here.
/// </para>
/// </remarks>
[JsonSerializable(typeof(LlamaCppChatRequest))]
[JsonSerializable(typeof(OllamaChatRequest))]
[JsonSerializable(typeof(LlamaCppMessage))]
[JsonSerializable(typeof(LlamaCppTemplateRequest))]
[JsonSerializable(typeof(LlamaCppTemplateAnswer))]
[JsonSerializable(typeof(LlamaCppTokenizeRequest))]
[JsonSerializable(typeof(LlamaCppTokenizeAnswer))]
[JsonSerializable(typeof(LlamaCppPropsModel))]
[JsonSerializable(typeof(LlamaCppEmbeddingRequest))]
[JsonSerializable(typeof(LlamaCppEmbeddingAnswer))]
[JsonSerializable(typeof(LlamaCppModelRequest))]
public sealed partial class LlmWireJsonContext : JsonSerializerContext;
