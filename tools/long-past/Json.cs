using System.Text.Json.Serialization;

namespace TheKrystalShip.Assistant.LongPast;

/// <summary>A turn of the person's, as <c>prepare.py</c> writes it.</summary>
internal sealed record Turn(string Key, string Conversation, long At, string Title, string Text);

/// <summary>A question, the person's whole past, and the turns that hold the answer.</summary>
internal sealed record Question(string Id, string Kind, string Text, IReadOnlyList<string> Gold, IReadOnlyList<Turn> Turns);

/// <summary>What each search alone found for a question over a share of its past, best first.</summary>
/// <param name="Share">The share of the conversations without the answer that were there.</param>
/// <param name="Words">The engine's word search, as deep as the engine reads it.</param>
/// <param name="Passages">The turns by their nearest passage.</param>
/// <param name="Sentences">The turns by their nearest sentence.</param>
/// <param name="Scan">How long the scan of the sentences took, in milliseconds.</param>
internal sealed record Row(
    string Id, string Kind, IReadOnlyList<string> Gold, double Share, int Turns, int SentenceCount, IReadOnlyList<string> Words,
    IReadOnlyList<string> Passages, IReadOnlyList<string> Sentences, double Scan);

internal sealed record EmbeddingRequest(IReadOnlyList<string> Input, string Model, string EncodingFormat);

internal sealed record EmbeddingAnswer(IReadOnlyList<EmbeddingItem> Data);

/// <summary>A vector as the server sends it: its floats, little-endian, in base64.</summary>
internal sealed record EmbeddingItem(int Index, byte[] Embedding);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(Question))]
[JsonSerializable(typeof(Row))]
[JsonSerializable(typeof(EmbeddingRequest))]
[JsonSerializable(typeof(EmbeddingAnswer))]
internal sealed partial class Json : JsonSerializerContext;
