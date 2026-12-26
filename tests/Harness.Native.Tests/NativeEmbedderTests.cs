using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

using FluentAssertions;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Native.Tests;

/// <summary>
/// The host's embedder through its function pointers: <c>memories.embed</c> embeds the entries that wait, each as a document
/// phrased with its title as the model's family words it, and a turn's message is embedded as a query.
/// </summary>
public sealed class NativeEmbedderTests : IDisposable
{
    private const string Plugin = "pocket";

    private static readonly List<NativeEmbedRequest> Asked = [];

    private readonly string _root = Path.Combine(Path.GetTempPath(), "native-embed-" + Guid.NewGuid().ToString("N"));
    private readonly NativeCallTests.ScriptedEngine _engine = new();
    private readonly ServiceProvider _services;
    private readonly LocalHarness _harness;

    // The host's embed: every text the same vector of a model of its own.
    [UnmanagedCallersOnly]
    private static unsafe byte* Embed(byte* request)
    {
        var asked = JsonSerializer.Deserialize(Marshal.PtrToStringUTF8((nint)request)!, NativeJsonContext.Default.NativeEmbedRequest)!;
        lock (Asked)
            Asked.Add(asked);
        var answer = Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(new NativeEmbedAnswer("embeddinggemma-2-text-270m", [0.6f, 0.8f, .. new float[766]], null), NativeJsonContext.Default.NativeEmbedAnswer) + "\0");
        var native = (byte*)NativeMemory.Alloc((nuint)answer.Length);
        answer.CopyTo(new Span<byte>(native, answer.Length));
        return native;
    }

    [UnmanagedCallersOnly]
    private static unsafe void Free(byte* text) => NativeMemory.Free(text);

    [UnmanagedCallersOnly]
    private static unsafe byte* Model()
    {
        var id = "embeddinggemma-2-text-270m\0"u8;
        var native = (byte*)NativeMemory.Alloc((nuint)id.Length);
        id.CopyTo(new Span<byte>(native, id.Length));
        return native;
    }

    private static unsafe EmbedderFunctions Functions() => new() { Model = &Model, Embed = &Embed, Free = &Free };

    [UnmanagedCallersOnly]
    private static unsafe byte* ReaderModel()
    {
        var id = "reader-model\0"u8;
        var native = (byte*)NativeMemory.Alloc((nuint)id.Length);
        id.CopyTo(new Span<byte>(native, id.Length));
        return native;
    }

    [UnmanagedCallersOnly]
    private static unsafe byte* Read(byte* request)
    {
        var answer = Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(new NativeReadAnswer("WiFi CasaMar_5G", null), NativeJsonContext.Default.NativeReadAnswer) + "\0");
        var native = (byte*)NativeMemory.Alloc((nuint)answer.Length);
        answer.CopyTo(new Span<byte>(native, answer.Length));
        return native;
    }

    private static unsafe ReaderFunctions Reader() => new() { Model = &ReaderModel, Read = &Read, Free = &Free };

    public NativeEmbedderTests()
    {
        var prompts = Path.Combine(_root, "prompts");
        Directory.CreateDirectory(prompts);
        File.WriteAllText(Path.Combine(prompts, "base.generic.md"), "BASE");
        _services = NativeCalls.Build(
            new NativeOpen
            {
                StateDirectory = Path.Combine(_root, "state"), PromptsDirectory = prompts, ContextWindow = 8192,
                Jobs =
                [
                    new ModelJobStatus { Job = ModelJobs.SpeechRecognition, Plugin = "android", Available = true },
                    new ModelJobStatus { Job = ModelJobs.Voice, Plugin = "android", Model = "Speech Services by Google", Available = false },
                ],
            },
            _engine, embedder: new NativeEmbedder(Functions()), reader: new NativeImageReader(Reader()));
        _harness = _services.GetRequiredService<LocalHarness>();
    }

    public void Dispose()
    {
        _services.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    // A host whose model changed while it embedded: it names one model and answers with another's vector.
    [UnmanagedCallersOnly]
    private static unsafe byte* EmbedWithAnother(byte* request)
    {
        var answer = Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(new NativeEmbedAnswer("granite-embedding-311m", [0.6f, 0.8f], null), NativeJsonContext.Default.NativeEmbedAnswer) + "\0");
        var native = (byte*)NativeMemory.Alloc((nuint)answer.Length);
        answer.CopyTo(new Span<byte>(native, answer.Length));
        return native;
    }

    [Fact]
    public async Task A_vector_made_by_another_model_than_the_one_named_is_no_vector()
    {
        EmbedderFunctions functions;
        unsafe
        {
            functions = new EmbedderFunctions { Model = &Model, Embed = &EmbedWithAnother, Free = &Free };
        }

        var embedder = new NativeEmbedder(functions, pictures: true);

        (await embedder.EmbedAsync(["title: none | text: x"], TheKrystalShip.Embedding.EmbeddingPriority.Document, CancellationToken.None)).Should().BeNull();
        (await embedder.EmbedPictureAsync("image/png", [1, 2, 3], CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task Memories_embed_embeds_each_waiting_entry_as_a_document_through_the_host_and_then_none_wait()
    {
        var write = new WriteMemoryCall(Plugin, "owner", "flat", new MemoryWrite { Summary = "Holiday flat", Body = "WiFi CasaMar_5G", Always = false });
        await NativeCalls.Dispatch(_harness, "memories.write", JsonSerializer.Serialize(write, NativeJsonContext.Default.WriteMemoryCall));

        var first = JsonSerializer.Deserialize(
            await NativeCalls.Dispatch(_harness, "memories.embed", JsonSerializer.Serialize(new EmbedMemoriesCall(Plugin, "owner"), NativeJsonContext.Default.EmbedMemoriesCall)),
            NativeJsonContext.Default.EmbedMemoriesReply)!;
        var again = JsonSerializer.Deserialize(
            await NativeCalls.Dispatch(_harness, "memories.embed", JsonSerializer.Serialize(new EmbedMemoriesCall(Plugin, "owner"), NativeJsonContext.Default.EmbedMemoriesCall)),
            NativeJsonContext.Default.EmbedMemoriesReply)!;

        first.Should().Be(new EmbedMemoriesReply(1, 0, null));
        again.Should().Be(new EmbedMemoriesReply(0, 0, null));
        lock (Asked)
            Asked.Should().Contain(new NativeEmbedRequest("document", "title: Holiday flat | text: WiFi CasaMar_5G"));
    }

    [Fact]
    public async Task Past_index_embeds_what_was_said_past_read_says_how_it_stands_and_past_set_empties_it()
    {
        Task<string> CallAsync<T>(string method, T call, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type) =>
            NativeCalls.Dispatch(_harness, method, JsonSerializer.Serialize(call, type));

        async Task<IndexPastReply> IndexAsync(int limit) => JsonSerializer.Deserialize(
            await CallAsync("past.index", new IndexPastCall(Plugin, "owner", limit), NativeJsonContext.Default.IndexPastCall), NativeJsonContext.Default.IndexPastReply)!;

        async Task<PastReply> SetAsync(bool? on) => JsonSerializer.Deserialize(
            await CallAsync("past.set", new SetPastCall(Plugin, "owner", on), NativeJsonContext.Default.SetPastCall), NativeJsonContext.Default.PastReply)!;

        var said = new ConversationTurnRecord
        {
            ConversationId = "owner:c1", StartedAt = new DateTimeOffset(2026, 3, 3, 9, 0, 0, TimeSpan.Zero), CompletedAt = new DateTimeOffset(2026, 3, 3, 9, 0, 2, TimeSpan.Zero),
            UserPrompt = "The plumber is Ramon.", Tools = [], Final = "Noted.", Outcome = TurnOutcome.Ok, SystemPromptHash = "x", Iterations = 1, Think = false,
        };
        await _services.GetRequiredService<IConversationStore>().AppendTurnAsync(Plugin, said);

        (await IndexAsync(0)).Should().Be(new IndexPastReply(0, 2, null), "the passage and the sentence");
        (await IndexAsync(32)).Should().Be(new IndexPastReply(2, 0, null));
        lock (Asked)
            Asked.Should().Contain(r => r.Kind == "document" && r.Text.Contains("The plumber is Ramon.", StringComparison.Ordinal));
        var stands = JsonSerializer.Deserialize(
            await CallAsync("past.read", new PastCall(Plugin, "owner"), NativeJsonContext.Default.PastCall), NativeJsonContext.Default.PastReply)!;
        stands.Past.Should().Be(new PastConversations { On = true, Conversations = 1, Since = said.StartedAt });

        (await SetAsync(false)).Past.Should().Be(new PastConversations());
        (await IndexAsync(32)).Should().Be(new IndexPastReply(0, 0, null));
        (await SetAsync(null)).Error!.Error.Should().Be(HarnessErrors.BadRequest);
        (await SetAsync(true)).Past!.Reading.Should().Be(new PastReading { Read = 0, Of = 1 });
        (await IndexAsync(32)).Should().Be(new IndexPastReply(2, 0, null));
    }

    [Fact]
    public async Task Models_list_names_the_hosts_embedding_model_and_image_reader_and_the_apps_own_jobs_as_declared()
    {
        var reply = JsonSerializer.Deserialize(await NativeCalls.Dispatch(_harness, "models.list", "{}"), NativeJsonContext.Default.ModelsReply)!;

        var jobs = reply.Models!.Jobs.ToDictionary(j => j.Job);
        jobs[ModelJobs.Language].Plugin.Should().Be("litert-lm");
        jobs[ModelJobs.Embedding].Should().BeEquivalentTo(
            new ModelJobStatus { Job = ModelJobs.Embedding, Plugin = ModelPlugins.Host, Model = "embeddinggemma-2-text-270m", Available = true, Pictures = false });
        jobs[ModelJobs.ImageReader].Should().BeEquivalentTo(
            new ModelJobStatus { Job = ModelJobs.ImageReader, Plugin = ModelPlugins.Host, Model = "reader-model", Available = true });
        jobs[ModelJobs.ImageGenerator].Should().BeEquivalentTo(
            new ModelJobStatus { Job = ModelJobs.ImageGenerator, Plugin = ModelPlugins.None, Available = false });
        jobs[ModelJobs.SpeechRecognition].Should().BeEquivalentTo(
            new ModelJobStatus { Job = ModelJobs.SpeechRecognition, Plugin = "android", Available = true });
        jobs[ModelJobs.Voice].Model.Should().Be("Speech Services by Google");
        jobs[ModelJobs.Voice].Available.Should().BeFalse();
        reply.Models.Jobs.Select(j => j.Job).Should().Equal(ModelJobs.All);
    }
}
