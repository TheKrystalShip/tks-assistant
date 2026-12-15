using FluentAssertions;

using TheKrystalShip.Harness.Memory;

using Xunit;
using EmbeddingPriority = TheKrystalShip.Embedding.EmbeddingPriority;
using ITextEmbedder = TheKrystalShip.Embedding.ITextEmbedder;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// A host with a query router embeds a search's query there and everything else on the router that indexes: one model
/// behind both, so a query is searched against vectors of the model that made them.
/// </summary>
public sealed class QueryRoutedEmbedderTests
{
    private sealed class Recording(string? model, bool pictures = false) : ITextEmbedder, IDisposable
    {
        public string? Model => model;

        public bool EmbedsPictures => pictures;

        public List<EmbeddingPriority> Texts { get; } = [];

        public int Pictures { get; private set; }

        public bool Disposed { get; private set; }

        public Task<IReadOnlyList<float[]>?> EmbedAsync(IReadOnlyList<string> texts, EmbeddingPriority priority, CancellationToken cancellationToken)
        {
            Texts.Add(priority);
            return Task.FromResult<IReadOnlyList<float[]>?>([.. texts.Select(_ => new[] { 1f })]);
        }

        public Task<float[]?> EmbedPictureAsync(string mimeType, byte[] bytes, CancellationToken cancellationToken)
        {
            Pictures++;
            return Task.FromResult<float[]?>([1f]);
        }

        public void Dispose() => Disposed = true;
    }

    [Fact]
    public async Task A_query_goes_to_the_query_router_and_documents_and_pictures_to_the_other()
    {
        var documents = new Recording("embeddinggemma-2-q8_0", pictures: true);
        var queries = new Recording("embeddinggemma-2-q8_0");
        var embedder = new QueryRoutedEmbedder(documents, queries);

        await embedder.EmbedAsync(["task: search result | query: factorio port"], EmbeddingPriority.Query, CancellationToken.None);
        await embedder.EmbedAsync(["title: none | text: a passage"], EmbeddingPriority.Document, CancellationToken.None);
        await embedder.EmbedPictureAsync("image/png", [1, 2, 3], CancellationToken.None);

        (queries.Texts, documents.Texts, documents.Pictures, queries.Pictures)
            .Should().BeEquivalentTo((new[] { EmbeddingPriority.Query }, new[] { EmbeddingPriority.Document }, 1, 0));
        (embedder.Model, embedder.EmbedsPictures).Should().Be(("embeddinggemma-2-q8_0", true));
    }

    [Fact]
    public void Embedders_of_two_models_are_refused()
    {
        var act = () => new QueryRoutedEmbedder(new Recording("embeddinggemma-2-q8_0"), new Recording("embeddinggemma-2-q4_0"));

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task Both_embedders_are_let_go_with_it()
    {
        var documents = new Recording("m");
        var queries = new Recording("m");

        await new QueryRoutedEmbedder(documents, queries).DisposeAsync();

        (documents.Disposed, queries.Disposed).Should().Be((true, true));
    }
}
