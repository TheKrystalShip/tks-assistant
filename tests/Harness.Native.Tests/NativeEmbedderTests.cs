using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

using FluentAssertions;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Harness.Native.Tests;

/// <summary>
/// The host's embedder through its function pointers: <c>memories.embed</c> embeds the entries that wait, each as a document
/// with its title, and a turn's message is embedded as a query.
/// </summary>
public sealed class NativeEmbedderTests : IDisposable
{
    private const string Plugin = "pocket";

    private static readonly List<NativeEmbedRequest> Asked = [];

    private readonly string _root = Path.Combine(Path.GetTempPath(), "native-embed-" + Guid.NewGuid().ToString("N"));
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
            JsonSerializer.Serialize(new NativeEmbedAnswer("host-model", [0.6f, 0.8f], null), NativeJsonContext.Default.NativeEmbedAnswer) + "\0");
        var native = (byte*)NativeMemory.Alloc((nuint)answer.Length);
        answer.CopyTo(new Span<byte>(native, answer.Length));
        return native;
    }

    [UnmanagedCallersOnly]
    private static unsafe void Free(byte* text) => NativeMemory.Free(text);

    [UnmanagedCallersOnly]
    private static unsafe byte* Model()
    {
        var id = "host-model\0"u8;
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
            new NativeCallTests.ScriptedEngine(), embedder: new NativeEmbedder(Functions()), reader: new NativeImageReader(Reader()));
        _harness = _services.GetRequiredService<LocalHarness>();
    }

    public void Dispose()
    {
        _services.Dispose();
        Directory.Delete(_root, recursive: true);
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
            Asked.Should().Contain(new NativeEmbedRequest("document", "WiFi CasaMar_5G", "Holiday flat"));
    }

    [Fact]
    public async Task Models_list_names_the_hosts_embedding_model_and_image_reader_and_the_apps_own_jobs_as_declared()
    {
        var reply = JsonSerializer.Deserialize(await NativeCalls.Dispatch(_harness, "models.list", "{}"), NativeJsonContext.Default.ModelsReply)!;

        var jobs = reply.Models!.Jobs.ToDictionary(j => j.Job);
        jobs[ModelJobs.Language].Plugin.Should().Be("litert-lm");
        jobs[ModelJobs.Embedding].Should().BeEquivalentTo(
            new ModelJobStatus { Job = ModelJobs.Embedding, Plugin = ModelPlugins.Host, Model = "host-model", Available = true, Pictures = false });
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
