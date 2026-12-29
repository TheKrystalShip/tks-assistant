using TheKrystalShip.Embedding;

namespace TheKrystalShip.Harness.Memory;

/// <summary>
/// One model behind two embedders: a query goes to one that answers at once (the host's query router on the
/// processor), and documents and pictures to the one that embeds them in bulk (the router on the card, through its
/// broker). A search then never waits for the card, nor takes it from speech, while indexing keeps the card's speed.
/// </summary>
/// <remarks>
/// Both embedders run the same model, so a query's vector and the stored ones are of one model and one vector id; an
/// embedder of another model is refused when the two are put together.
/// </remarks>
public sealed class QueryRoutedEmbedder : ITextEmbedder, IAsyncDisposable
{
    private readonly ITextEmbedder _documents;
    private readonly ITextEmbedder _queries;

    /// <summary>Queries to <paramref name="queries"/>, everything else to <paramref name="documents"/>.</summary>
    /// <exception cref="ArgumentException">The two embedders name different models.</exception>
    public QueryRoutedEmbedder(ITextEmbedder documents, ITextEmbedder queries)
    {
        if (!string.Equals(documents.Model, queries.Model, StringComparison.Ordinal))
            throw new ArgumentException(
                $"The query embedder runs {queries.Model ?? "no model"} and the document embedder {documents.Model ?? "no model"}; "
                + "a query is searched against vectors of the model that made them.", nameof(queries));
        _documents = documents;
        _queries = queries;
    }

    /// <inheritdoc />
    public string? Model => _documents.Model;

    /// <inheritdoc />
    public int? Width => _documents.Width;

    /// <inheritdoc />
    public bool EmbedsPictures => _documents.EmbedsPictures;

    /// <inheritdoc />
    public Task<IReadOnlyList<float[]>?> EmbedAsync(IReadOnlyList<string> texts, EmbeddingPriority priority, CancellationToken cancellationToken) =>
        (priority == EmbeddingPriority.Query ? _queries : _documents).EmbedAsync(texts, priority, cancellationToken);

    /// <inheritdoc />
    public Task<float[]?> EmbedPictureAsync(string mimeType, byte[] bytes, CancellationToken cancellationToken) =>
        _documents.EmbedPictureAsync(mimeType, bytes, cancellationToken);

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await DisposeAsync(_queries).ConfigureAwait(false);
        await DisposeAsync(_documents).ConfigureAwait(false);
    }

    private static async ValueTask DisposeAsync(ITextEmbedder embedder)
    {
        if (embedder is IAsyncDisposable asynchronous)
            await asynchronous.DisposeAsync().ConfigureAwait(false);
        else if (embedder is IDisposable disposable)
            disposable.Dispose();
    }
}
