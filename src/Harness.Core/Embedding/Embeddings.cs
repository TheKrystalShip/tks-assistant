using TheKrystalShip.Embedding;

namespace TheKrystalShip.Harness.Embedding;

/// <summary>
/// What to embed: a <see cref="EmbeddingKinds.Query"/>, the words a person asks with, or a
/// <see cref="EmbeddingKinds.Document"/>, a text that may answer one, with its <see cref="Title"/>.
/// </summary>
public sealed record EmbeddingInput(string Kind, string Text, string? Title = null);

/// <summary>The kinds of <see cref="EmbeddingInput"/>.</summary>
public static class EmbeddingKinds
{
    public const string Query = "query";
    public const string Document = "document";
}

/// <summary>A vector, and the id of the model that made it; vectors of different models are never compared.</summary>
public sealed record TextEmbedding(string Model, float[] Vector);

/// <summary>
/// The harness's embeddings through the embedder: a text is phrased as its model's family words a query or a document
/// (tks-embedding's <see cref="ModelFamily"/>; a model no family knows gets its text as it is), sent, and kept under
/// the model the embedder names.
/// </summary>
public static class Embeddings
{
    /// <summary>The vector of <paramref name="input"/>; null when the embedder has no model or none ready now.</summary>
    public static async Task<TextEmbedding?> EmbedAsync(this ITextEmbedder embedder, EmbeddingInput input, CancellationToken cancellationToken)
    {
        if (embedder.Model is not { } model)
            return null;
        var family = ModelFamily.Resolve(model);
        var query = input.Kind == EmbeddingKinds.Query;
        var text = query
            ? family?.PhraseQuery(input.Text) ?? input.Text
            : family?.PhraseDocument(input.Title, input.Text) ?? input.Text;
        var vectors = await embedder.EmbedAsync([text], query ? EmbeddingPriority.Query : EmbeddingPriority.Document, cancellationToken);
        // A model changed while the text was embedded leaves a vector that is not the named model's.
        return vectors is [{ Length: > 0 } vector] && embedder.Model == model ? new TextEmbedding(model, vector) : null;
    }

    /// <summary>The vector of a picture; null when the embedder embeds none, or none now.</summary>
    public static async Task<TextEmbedding?> PictureAsync(this ITextEmbedder embedder, string mimeType, byte[] bytes, CancellationToken cancellationToken) =>
        embedder.Model is { } model && embedder.EmbedsPictures
        && await embedder.EmbedPictureAsync(mimeType, bytes, cancellationToken) is { Length: > 0 } vector
        && embedder.Model == model
            ? new TextEmbedding(model, vector)
            : null;
}
