using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

using FluentAssertions;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Backends.LlamaCpp;
using TheKrystalShip.Llm.Interfaces;

using Xunit;

namespace TheKrystalShip.Llm.Tests;

public sealed record FakeEmbeddingBody
{
    [JsonPropertyName("model")] public string Model { get; init; } = "";
    [JsonPropertyName("input")] public string Input { get; init; } = "";
}

public sealed record FakeEmbeddingAnswer
{
    [JsonPropertyName("data")] public List<FakeEmbeddingData> Data { get; init; } = [];
}

public sealed record FakeEmbeddingData
{
    [JsonPropertyName("embedding")] public float[] Embedding { get; init; } = [];
}

[JsonSerializable(typeof(FakeEmbeddingBody))]
[JsonSerializable(typeof(FakeEmbeddingAnswer))]
public sealed partial class FakeEmbeddingJson : JsonSerializerContext;

/// <summary>The embedding model a llama-server router serves, against a fake router.</summary>
public sealed class LlamaCppTextEmbedderTests
{
    /// <summary>The router: answers each embedding with a fixed vector, and remembers what it was asked.</summary>
    private sealed class Router : HttpMessageHandler
    {
        public List<(string Path, string Body)> Requests { get; } = [];

        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        public float[] Vector { get; set; } = [3, 4];

        public bool Unreachable { get; set; }

        /// <summary>Completes when the first request reaches the router.</summary>
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>When set, every answer waits for it.</summary>
        public Task? Release { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Unreachable)
                throw new HttpRequestException("Connection refused");
            var body = await request.Content!.ReadAsStringAsync(ct);
            Requests.Add((request.RequestUri!.AbsolutePath, body));
            Reached.TrySetResult();
            if (Release is { } release)
                await release.WaitAsync(ct);
            if (Status != HttpStatusCode.OK)
                return new HttpResponseMessage(Status) { Content = new StringContent("{}") };
            var answer = request.RequestUri.AbsolutePath == "/v1/embeddings"
                ? JsonSerializer.Serialize(new FakeEmbeddingAnswer { Data = [new FakeEmbeddingData { Embedding = Vector }] }, FakeEmbeddingJson.Default.FakeEmbeddingAnswer)
                : """{"success":true}""";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer, Encoding.UTF8, "application/json") };
        }
    }

    private static LlamaCppTextEmbedder Embedder(Router router, Action<EmbeddingOptions>? configure = null, TimeProvider? clock = null)
    {
        var options = new EmbeddingOptions { Endpoint = "http://embedding.test", Model = "embeddinggemma-2-q8_0" };
        configure?.Invoke(options);
        return new LlamaCppTextEmbedder(Options.Create(options), NullLogger<LlamaCppTextEmbedder>.Instance, router, clock ?? TimeProvider.System);
    }

    private static FakeEmbeddingBody Asked(Router router) =>
        JsonSerializer.Deserialize(router.Requests.Single(r => r.Path == "/v1/embeddings").Body, FakeEmbeddingJson.Default.FakeEmbeddingBody)!;

    [Fact]
    public async Task A_query_is_phrased_as_the_model_card_asks_and_named_for_the_router()
    {
        var router = new Router();

        await Embedder(router).EmbedAsync(new EmbeddingInput(EmbeddingKinds.Query, "wifi password?"), CancellationToken.None);

        Asked(router).Should().Be(new FakeEmbeddingBody { Model = "embeddinggemma-2-q8_0", Input = "task: search result | query: wifi password?" });
    }

    [Fact]
    public async Task A_document_carries_its_title_or_none()
    {
        var titled = new Router();
        var untitled = new Router();

        await Embedder(titled).EmbedAsync(new EmbeddingInput(EmbeddingKinds.Document, "pass: hunter2", "Flat wifi"), CancellationToken.None);
        await Embedder(untitled).EmbedAsync(new EmbeddingInput(EmbeddingKinds.Document, "pass: hunter2"), CancellationToken.None);

        Asked(titled).Input.Should().Be("title: Flat wifi | text: pass: hunter2");
        Asked(untitled).Input.Should().Be("title: none | text: pass: hunter2");
    }

    [Fact]
    public async Task A_long_text_is_cut_before_it_is_phrased()
    {
        var router = new Router();

        await Embedder(router, o => o.MaxInputChars = 5).EmbedAsync(new EmbeddingInput(EmbeddingKinds.Query, "abcdefghij"), CancellationToken.None);

        Asked(router).Input.Should().Be("task: search result | query: abcde");
    }

    [Fact]
    public async Task The_vector_is_normalised_and_kept_under_the_model()
    {
        var made = await Embedder(new Router { Vector = [3, 4] }).EmbedAsync(new EmbeddingInput(EmbeddingKinds.Query, "x"), CancellationToken.None);

        made!.Model.Should().Be("embeddinggemma-2-q8_0");
        made.Vector.Should().Equal(0.6f, 0.8f);
    }

    [Fact]
    public async Task A_refused_or_empty_answer_is_no_embedding()
    {
        var refused = await Embedder(new Router { Status = HttpStatusCode.InternalServerError })
            .EmbedAsync(new EmbeddingInput(EmbeddingKinds.Query, "x"), CancellationToken.None);
        var empty = await Embedder(new Router { Vector = [0, 0] })
            .EmbedAsync(new EmbeddingInput(EmbeddingKinds.Query, "x"), CancellationToken.None);
        var unreachable = await Embedder(new Router { Unreachable = true })
            .EmbedAsync(new EmbeddingInput(EmbeddingKinds.Query, "x"), CancellationToken.None);

        refused.Should().BeNull();
        empty.Should().BeNull();
        unreachable.Should().BeNull();
    }

    [Fact]
    public async Task An_embedding_that_outlasts_its_wait_is_no_embedding()
    {
        var never = new TaskCompletionSource();
        var router = new Router { Release = never.Task };
        var clock = new FakeTimeProvider();

        var embedding = Embedder(router, o => o.TimeoutSeconds = 5, clock).EmbedAsync(new EmbeddingInput(EmbeddingKinds.Query, "x"), CancellationToken.None);
        await router.Reached.Task;
        clock.Advance(TimeSpan.FromSeconds(5));

        (await embedding).Should().BeNull();
    }

    [Fact]
    public async Task Unloading_names_the_model_and_a_model_not_loaded_is_already_unloaded()
    {
        var loaded = new Router();
        var notLoaded = new Router { Status = HttpStatusCode.BadRequest };
        var failing = new Router { Status = HttpStatusCode.InternalServerError };

        (await Embedder(loaded).UnloadAsync(CancellationToken.None)).Should().BeTrue();
        (await Embedder(notLoaded).UnloadAsync(CancellationToken.None)).Should().BeTrue();
        (await Embedder(new Router { Unreachable = true }).UnloadAsync(CancellationToken.None)).Should().BeTrue();
        (await Embedder(failing).UnloadAsync(CancellationToken.None)).Should().BeFalse();
        loaded.Requests.Should().ContainSingle().Which.Should().Be(("/models/unload", """{"model":"embeddinggemma-2-q8_0"}"""));
    }
}
