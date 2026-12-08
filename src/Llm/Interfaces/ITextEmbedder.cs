namespace TheKrystalShip.Llm.Interfaces;

/// <summary>
/// Turns text into a vector that places it by meaning: two texts that mean the same, in other words or another
/// language, lie close. The host supplies it (an app's on-device embedding model); a host with none gives
/// <see cref="NoTextEmbedder"/>, and what depends on it falls back to the words a text holds.
/// </summary>
public interface ITextEmbedder
{
    /// <summary>
    /// The id of the model the host embeds with, known without loading it; null when the host has none. Which entries
    /// wait for a vector is read against it.
    /// </summary>
    string? Model { get; }

    /// <summary>
    /// The vector of <paramref name="input"/>, normalised, with the model that made it; null when the host has no embedder
    /// ready now (none loaded, or none at all). Vectors of different models are never compared.
    /// </summary>
    Task<TextEmbedding?> EmbedAsync(EmbeddingInput input, CancellationToken cancellationToken);

    /// <summary>
    /// Whether the model also embeds pictures, into the same space as its texts, so a picture is found by a question asked in
    /// words. A model that does not leaves pictures to be found by what is written about them.
    /// </summary>
    bool EmbedsPictures => false;

    /// <summary>
    /// The vector of a picture, normalised, with the model that made it; null when <see cref="EmbedsPictures"/> is false or
    /// the host has no embedder ready now. A picture's vector is compared with a <see cref="EmbeddingKinds.Query"/>'s.
    /// </summary>
    Task<TextEmbedding?> EmbedPictureAsync(string mimeType, byte[] bytes, CancellationToken cancellationToken) =>
        Task.FromResult<TextEmbedding?>(null);
}

/// <summary>
/// What to embed: a <see cref="EmbeddingKinds.Query"/>, the words a person asks with, or a
/// <see cref="EmbeddingKinds.Document"/>, a text that may answer one, with its <see cref="Title"/>. The host phrases each as
/// its model expects.
/// </summary>
public sealed record EmbeddingInput(string Kind, string Text, string? Title = null);

/// <summary>The kinds of <see cref="EmbeddingInput"/>.</summary>
public static class EmbeddingKinds
{
    public const string Query = "query";
    public const string Document = "document";
}

/// <summary>A text's vector, and the id of the model that made it.</summary>
public sealed record TextEmbedding(string Model, float[] Vector);

/// <summary>The embedder of a host that has none: nothing is ever embedded.</summary>
public sealed class NoTextEmbedder : ITextEmbedder
{
    public string? Model => null;

    public Task<TextEmbedding?> EmbedAsync(EmbeddingInput input, CancellationToken cancellationToken) =>
        Task.FromResult<TextEmbedding?>(null);
}
