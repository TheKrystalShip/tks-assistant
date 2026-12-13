using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

using FluentAssertions;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Tools;
using TheKrystalShip.Llm.Interfaces;
using EmbeddingPriority = TheKrystalShip.Embedding.EmbeddingPriority;
using ITextEmbedder = TheKrystalShip.Embedding.ITextEmbedder;
using TheKrystalShip.Harness.Embedding;

namespace TheKrystalShip.Harness.Native.Tests;

/// <summary>
/// The index of the app's indexed mount through the C interface: the host answers the harness's storage calls outside a turn
/// (<c>tks_harness_set_files</c>), its embedder embeds pictures, and each pass and each of the person's calls is a method.
/// </summary>
public sealed class NativeIndexTests : IDisposable
{
    private const string Plugin = "pocket";
    private const string Subject = "owner";

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    /// <summary>The app's mount as the host answers it: a photo, a screenshot and a PDF's name, with the bytes of the pictures.</summary>
    private sealed class PhoneMount : IMountHost
    {
        public List<string> Tools { get; } = [];

        public Dictionary<string, (string Kind, string Version)> Files { get; } = new()
        {
            ["DCIM/Camera/dog.jpg"] = (FileKinds.Picture, "1"),
            ["DCIM/Screenshots/pass.png"] = (FileKinds.Picture, "1"),
        };

        public Task<AgentCallResult> CallAsync(string plugin, string subject, string tool, JsonElement arguments, CancellationToken cancellationToken)
        {
            Tools.Add(tool);
            subject.Should().Be(Subject);
            switch (tool)
            {
                case AgentFileTools.Changes:
                    var answer = new FilesChangesAnswer
                    {
                        Changed = [.. Files.Select(f => new FileChange
                        {
                            Path = f.Key, Version = f.Value.Version, Kind = f.Value.Kind, MimeType = "image/png", Day = "2026-12-01", Place = "Girona, Spain",
                        })],
                        Cursor = "cursor-1",
                    };
                    return Task.FromResult(new AgentCallResult { Text = JsonSerializer.Serialize(answer, AgentContractsJsonContext.Default.FilesChangesAnswer) });
                case AgentFileTools.Bytes:
                    var path = arguments.GetProperty("path").GetString()!;
                    return Task.FromResult(new AgentCallResult
                    {
                        Text = JsonSerializer.Serialize(
                            new FilesBytesAnswer { MimeType = "image/png", Data = [0x89, 0x50, 0x4E, 0x47, (byte)(path.Contains("dog", StringComparison.Ordinal) ? 1 : 0)] },
                            AgentContractsJsonContext.Default.FilesBytesAnswer),
                    });
                default:
                    return Task.FromResult(AgentCallResult.Failure($"{tool} is not answered here."));
            }
        }
    }

    /// <summary>A model that embeds a text as the same vector, a picture by its fifth byte, and records what it was asked.</summary>
    private sealed class PictureEmbedder : ITextEmbedder
    {
        public string? Model => "embeddinggemma-2-text-vision-440m";

        public bool EmbedsPictures => true;

        public List<byte> Pictures { get; } = [];

        public Task<IReadOnlyList<float[]>?> EmbedAsync(IReadOnlyList<string> texts, EmbeddingPriority priority, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<float[]>?>([.. texts.Select(_ => (float[])[0f, 1f, .. new float[766]])]);

        public Task<float[]?> EmbedPictureAsync(string mimeType, byte[] bytes, CancellationToken cancellationToken)
        {
            Pictures.Add(bytes[4]);
            return Task.FromResult<float[]?>([1f, 0f, .. new float[766]]);
        }
    }

    private readonly string _root = Path.Combine(Path.GetTempPath(), "native-index-" + Guid.NewGuid().ToString("N"));
    private readonly PhoneMount _mount = new();
    private readonly PictureEmbedder _embedder = new();
    private readonly ServiceProvider _services;
    private readonly LocalHarness _harness;

    public NativeIndexTests()
    {
        var prompts = Path.Combine(_root, "prompts");
        Directory.CreateDirectory(prompts);
        File.WriteAllText(Path.Combine(prompts, "base.generic.md"), "BASE");
        _services = NativeCalls.Build(
            new NativeOpen { StateDirectory = Path.Combine(_root, "state"), PromptsDirectory = prompts, ContextWindow = 8192 },
            new NativeCallTests.ScriptedEngine(), embedder: _embedder, files: _mount);
        _harness = _services.GetRequiredService<LocalHarness>();
    }

    public void Dispose()
    {
        _services.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private async Task<T> CallAsync<TCall, T>(
        string method, TCall call, System.Text.Json.Serialization.Metadata.JsonTypeInfo<TCall> request, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> reply) =>
        JsonSerializer.Deserialize(await NativeCalls.Dispatch(_harness, method, JsonSerializer.Serialize(call, request)), reply)!;

    private async Task RegisterAsync(bool indexed = true)
    {
        var profile = new PluginProfile
        {
            Id = Plugin, Version = "1.0.0", PromptAppendix = "You run on the person's phone.",
            Mount = new AgentMount { Path = "/phone", Description = "the phone's photos and files", Indexed = indexed },
        };
        (await CallAsync("profiles.register", new RegisterProfileCall(Plugin, profile), NativeJsonContext.Default.RegisterProfileCall, NativeJsonContext.Default.RegisterProfileReply))
            .Error.Should().BeNull();
    }

    [Fact]
    public async Task The_host_syncs_embeds_and_lists_the_index_and_the_harness_asks_the_host_for_what_it_needs_outside_a_turn()
    {
        await RegisterAsync();

        var sync = await CallAsync("index.sync", new IndexCall(Plugin, Subject), NativeJsonContext.Default.IndexCall, NativeJsonContext.Default.IndexSyncReply);
        var embed = await CallAsync("index.embed", new IndexPassCall(Plugin, Subject), NativeJsonContext.Default.IndexPassCall, NativeJsonContext.Default.IndexProgressReply);
        var list = await CallAsync("index.list", new IndexListCall(Plugin, Subject), NativeJsonContext.Default.IndexListCall, NativeJsonContext.Default.IndexListReply);

        sync.Result.Should().BeEquivalentTo(new FileIndexSync { Changed = 2, Total = 2 });
        embed.Result.Should().BeEquivalentTo(new FileIndexProgress { Done = 2, Waiting = 0 });
        _embedder.Pictures.Should().BeEquivalentTo(new byte[] { 0, 1 });
        _mount.Tools.Should().Equal(AgentFileTools.Changes, AgentFileTools.Bytes, AgentFileTools.Bytes);
        list.Result!.Mount.Should().Be("/phone");
        list.Result.Rows.Select(r => (r.Path, r.Place, r.Embedded)).Should().BeEquivalentTo(
            [("DCIM/Screenshots/pass.png", "Girona, Spain", true), ("DCIM/Camera/dog.jpg", "Girona, Spain", true)]);
        list.Result.EmbedsPictures.Should().BeTrue();
    }

    [Fact]
    public async Task The_person_writes_a_description_has_it_read_again_and_deletes_it_and_the_index_through_the_interface()
    {
        await RegisterAsync();
        await CallAsync("index.sync", new IndexCall(Plugin, Subject), NativeJsonContext.Default.IndexCall, NativeJsonContext.Default.IndexSyncReply);

        var written = await CallAsync(
            "index.write", new IndexWriteCall(Plugin, Subject, "DCIM/Camera/dog.jpg", "Luna on the beach"),
            NativeJsonContext.Default.IndexWriteCall, NativeJsonContext.Default.IndexRowReply);
        var row = await CallAsync("index.row", new IndexPathCall(Plugin, Subject, "DCIM/Camera/dog.jpg"), NativeJsonContext.Default.IndexPathCall, NativeJsonContext.Default.IndexRowReply);
        var refused = await CallAsync("index.reread", new IndexRereadCall(Plugin, Subject, "DCIM/Camera/dog.jpg"), NativeJsonContext.Default.IndexRereadCall, NativeJsonContext.Default.IndexSyncReply);
        var forgotten = await CallAsync("index.forget", new IndexPathCall(Plugin, Subject, "DCIM/Camera/dog.jpg"), NativeJsonContext.Default.IndexPathCall, NativeJsonContext.Default.DoneReply);
        var again = await CallAsync("index.reread", new IndexRereadCall(Plugin, Subject), NativeJsonContext.Default.IndexRereadCall, NativeJsonContext.Default.IndexSyncReply);
        var deleted = await CallAsync("index.delete", new IndexCall(Plugin, Subject), NativeJsonContext.Default.IndexCall, NativeJsonContext.Default.DoneReply);
        var empty = await CallAsync("index.list", new IndexListCall(Plugin, Subject), NativeJsonContext.Default.IndexListCall, NativeJsonContext.Default.IndexListReply);

        written.Result!.TextBy.Should().Be(FileTextSources.Person);
        row.Result!.Text.Should().Be("Luna on the beach");
        refused.Error!.Error.Should().Be(HarnessErrors.BadRequest);
        forgotten.Error.Should().BeNull();
        again.Result!.Changed.Should().Be(1, "the deleted description is read again once the person asks for everything");
        deleted.Error.Should().BeNull();
        empty.Result!.Rows.Should().BeEmpty();
    }

    [Fact]
    public async Task A_harness_given_no_files_keeps_no_index_of_a_mount_it_cannot_reach()
    {
        using var services = NativeCalls.Build(
            new NativeOpen { StateDirectory = Path.Combine(_root, "state-2"), PromptsDirectory = Path.Combine(_root, "prompts"), ContextWindow = 8192 },
            new NativeCallTests.ScriptedEngine());
        var harness = services.GetRequiredService<LocalHarness>();
        await RegisterAsync();
        await harness.RegisterProfileAsync(
            Plugin, new PluginProfile { Id = Plugin, Version = "1.0.0", Mount = new AgentMount { Path = "/phone", Indexed = true } }, CancellationToken.None);

        var sync = await NativeCalls.Dispatch(harness, "index.sync", JsonSerializer.Serialize(new IndexCall(Plugin, Subject), NativeJsonContext.Default.IndexCall));

        JsonSerializer.Deserialize(sync, NativeJsonContext.Default.IndexSyncReply)!.Error!.Error.Should().Be(HarnessErrors.BackendUnavailable);
    }

    // ---- through the host's function pointers -------------------------------------------------------

    private static readonly List<NativeFilesRequest> Called = [];
    private static readonly List<NativeEmbedRequest> Embedded = [];

    [UnmanagedCallersOnly]
    private static unsafe byte* Call(byte* request)
    {
        var asked = JsonSerializer.Deserialize(Marshal.PtrToStringUTF8((nint)request)!, NativeJsonContext.Default.NativeFilesRequest)!;
        lock (Called)
            Called.Add(asked);
        return Allocated(JsonSerializer.Serialize(
            asked.Tool == AgentFileTools.Changes ? new NativeFilesAnswer("""{"changed":[{"path":"a.png","version":"7","kind":"picture"}],"cursor":"c"}""") : new NativeFilesAnswer("no such file", true),
            NativeJsonContext.Default.NativeFilesAnswer));
    }

    [UnmanagedCallersOnly]
    private static unsafe byte* EmbedPicture(byte* request)
    {
        var asked = JsonSerializer.Deserialize(Marshal.PtrToStringUTF8((nint)request)!, NativeJsonContext.Default.NativeEmbedRequest)!;
        lock (Embedded)
            Embedded.Add(asked);
        return Allocated(JsonSerializer.Serialize(new NativeEmbedAnswer("host-model", [1f, 0f], null), NativeJsonContext.Default.NativeEmbedAnswer));
    }

    [UnmanagedCallersOnly]
    private static unsafe void Free(byte* text) => NativeMemory.Free(text);

    private static unsafe byte* Allocated(string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json + "\0");
        var native = (byte*)NativeMemory.Alloc((nuint)bytes.Length);
        bytes.CopyTo(new Span<byte>(native, bytes.Length));
        return native;
    }

    private static unsafe FilesFunctions FilesFunctions() => new() { Call = &Call, Free = &Free };

    [UnmanagedCallersOnly]
    private static unsafe byte* HostModel() => Allocated("host-model");

    private static unsafe EmbedderFunctions EmbedderFunctions() => new() { Model = &HostModel, Embed = &EmbedPicture, Free = &Free };

    [Fact]
    public async Task The_hosts_files_function_is_called_with_the_tool_and_its_arguments_and_answers_text_or_a_refusal()
    {
        var host = new NativeMountHost(FilesFunctions());
        using var arguments = JsonDocument.Parse("""{"since":"c0","limit":500}""");

        var changes = await host.CallAsync(Plugin, Subject, AgentFileTools.Changes, arguments.RootElement.Clone(), CancellationToken.None);
        var bytes = await host.CallAsync(Plugin, Subject, AgentFileTools.Bytes, JsonDocument.Parse("""{"path":"a.png"}""").RootElement.Clone(), CancellationToken.None);

        changes.IsError.Should().BeFalse();
        JsonSerializer.Deserialize(changes.Text, AgentContractsJsonContext.Default.FilesChangesAnswer)!.Changed.Should().ContainSingle().Which.Path.Should().Be("a.png");
        (bytes.IsError, bytes.Text).Should().Be((true, "no such file"));
        lock (Called)
            Called.Should().BeEquivalentTo(
            [
                new NativeFilesRequest(Plugin, Subject, AgentFileTools.Changes, """{"since":"c0","limit":500}"""),
                new NativeFilesRequest(Plugin, Subject, AgentFileTools.Bytes, """{"path":"a.png"}"""),
            ]);
    }

    [Fact]
    public async Task A_picture_is_embedded_through_the_hosts_embed_function_as_a_picture_request_only_when_the_model_embeds_pictures()
    {
        var functions = EmbedderFunctions();
        var capable = new NativeEmbedder(functions, pictures: true);
        var incapable = new NativeEmbedder(functions, pictures: false);

        var made = await capable.EmbedPictureAsync("image/png", [1, 2, 3], CancellationToken.None);
        var none = await incapable.EmbedPictureAsync("image/png", [1, 2, 3], CancellationToken.None);

        made.Should().Equal(1f, 0f);
        none.Should().BeNull();
        capable.EmbedsPictures.Should().BeTrue();
        incapable.EmbedsPictures.Should().BeFalse();
        lock (Embedded)
            Embedded.Should().ContainSingle().Which.Should().BeEquivalentTo(new NativeEmbedRequest(NativeEmbedRequest.PictureKind, "", "image/png", [1, 2, 3]));
    }
}
