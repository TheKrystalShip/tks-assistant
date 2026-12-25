using System.Runtime.CompilerServices;
using System.Text.Json;

using FluentAssertions;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Llm.Backends.LiteRtLm;
using TheKrystalShip.Llm.Interfaces;

namespace TheKrystalShip.Harness.Native.Tests;

/// <summary>
/// The C interface's calls, made as a host makes them (a method and its JSON), over the harness core and the
/// LiteRT-LM provider, with the engine scripted: a profile registered, a turn run to its tool call, the call
/// answered, the turn's reply read.
/// </summary>
public sealed class NativeCallTests : IAsyncLifetime
{
    private const string Plugin = "pocket";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "native-" + Guid.NewGuid().ToString("N"));
    private readonly ScriptedEngine _engine = new();
    private readonly ServiceProvider _services;
    private readonly LocalHarness _harness;

    public NativeCallTests()
    {
        var prompts = Path.Combine(_root, "prompts");
        Directory.CreateDirectory(prompts);
        File.WriteAllText(Path.Combine(prompts, "base.generic.md"), "BASE");
        File.WriteAllText(Path.Combine(prompts, "base.gemma4-12b.md"), "BASE");
        // A model file whose tokenizer section is the fixture model, as the engine would have loaded.
        _engine.ModelFile = Path.Combine(_root, "model.litertlm");
        File.WriteAllBytes(
            _engine.ModelFile,
            Llm.Tests.Tokenizers.TokenizerBytes.LiteRtLmFile([(4, Llm.Tests.Tokenizers.TokenizerFixtures.Model("bpe"))]));
        _services = NativeCalls.Build(
            new NativeOpen { StateDirectory = Path.Combine(_root, "state"), PromptsDirectory = prompts, ContextWindow = 8192 },
            _engine);
        _harness = _services.GetRequiredService<LocalHarness>();
        NativeCalls.ToolSwitches = _services.GetRequiredService<Profiles.ToolSwitchBook>();
        NativeCalls.Hooks = _services.GetRequiredService<Harness.Hooks.HookBook>();
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => NativeHarnessEnd.EndAsync(_services, _root);

    private static PluginProfile Profile() => new()
    {
        Id = Plugin,
        Version = "1.0.0",
        PromptAppendix = "You run on the person's phone.",
        Tools =
        [
            new ProfileTool
            {
                Name = "current_time",
                Description = "Reads the time on the phone.",
                Parameters = JsonSerializer.SerializeToElement(new ToolParameters(), NativeTestJson.Default.ToolParameters),
                Class = ToolClasses.Read,
            },
        ],
    };

    private Task<string> CallAsync<T>(string method, T request, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type) =>
        NativeCalls.Dispatch(_harness, method, JsonSerializer.Serialize(request, type));

    private static T Read<T>(string json, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type) => JsonSerializer.Deserialize(json, type)!;

    private async Task<List<TurnFrame>> FramesUntilAsync(long reader, string type)
    {
        var seen = new List<TurnFrame>();
        while (seen.All(f => f.Event != type))
        {
            var next = Read(await CallAsync("turns.next", new NextCall(reader, 5000), NativeJsonContext.Default.NextCall), NativeJsonContext.Default.NextReply);
            next.Error.Should().BeNull();
            seen.AddRange(next.Frames!);
            if (next.Finished && seen.All(f => f.Event != type))
                throw new InvalidOperationException($"The turn ended without {type}: {string.Join(", ", seen.Select(f => f.Event))}");
        }

        return seen;
    }

    [Fact]
    public async Task AMountTheHostServes_IsReadThroughToolCalledFrames_AndItsPictureReachesTheModel()
    {
        byte[] picture = [0x89, 0x50, 0x4E, 0x47];
        _engine.Pictures = new ImageInput(true, 256);
        _engine.Answers.Enqueue([new(ToolCalls: [new LiteRtLmToolCall("read", """{"path":"/phone/DCIM/Screenshots/shot.png"}""")]), new(Done: true, PromptTokens: 90, ResponseTokens: 5)]);
        _engine.Answers.Enqueue([new(Text: "A boarding pass."), new(Done: true, PromptTokens: 400, ResponseTokens: 4)]);

        var profile = Profile() with { Mount = new AgentMount { Path = "/phone", Description = "the phone's photos and files" } };
        var registered = Read(
            await CallAsync("profiles.register", new RegisterProfileCall(Plugin, profile), NativeJsonContext.Default.RegisterProfileCall),
            NativeJsonContext.Default.RegisterProfileReply);
        registered.Error.Should().BeNull();
        var request = new TurnRequest
        {
            MessageId = "m1", ProfileHash = registered.Hash!, ConversationId = "c1", Person = new TurnPerson { Subject = "owner" },
            Prompt = "what's in my last screenshot?",
        };
        var started = Read(await CallAsync("turns.start", new StartTurnCall(Plugin, request), NativeJsonContext.Default.StartTurnCall), NativeJsonContext.Default.StartTurnReply);
        var reader = Read(await CallAsync("turns.follow", new FollowCall(Plugin, started.TurnId!, 0), NativeJsonContext.Default.FollowCall), NativeJsonContext.Default.FollowReply).Reader!.Value;

        async Task<ToolCalledFrame> AnswerNextAsync(string text)
        {
            var frames = await FramesUntilAsync(reader, FrameTypes.ToolCalled);
            var called = Read(frames.Last(f => f.Event == FrameTypes.ToolCalled).Json, AgentContractsJsonContext.Default.ToolCalledFrame);
            Read(await CallAsync("tools.answer", new AnswerToolCall(Plugin, started.TurnId!, called.CallId, new ToolResultPost { Text = text }), NativeJsonContext.Default.AnswerToolCall),
                NativeJsonContext.Default.DoneReply).Error.Should().BeNull();
            return called;
        }

        var read = await AnswerNextAsync("""{"kind":"picture","mimeType":"image/png","size":4,"notes":["2026-11-20, Girona."]}""");
        read.Tool.Should().Be(AgentFileTools.Read);
        read.Arguments.GetProperty("path").GetString().Should().Be("DCIM/Screenshots/shot.png");
        var bytes = await AnswerNextAsync($$"""{"mimeType":"image/png","data":"{{Convert.ToBase64String(picture)}}"}""");
        bytes.Tool.Should().Be(AgentFileTools.Bytes);

        var rest = await FramesUntilAsync(reader, FrameTypes.TurnFinal);
        Read(rest.Single(f => f.Event == FrameTypes.TurnFinal).Json, AgentContractsJsonContext.Default.TurnFinalFrame).Text.Should().Be("A boarding pass.");
        await CallAsync("turns.close", new CloseCall(reader), NativeJsonContext.Default.CloseCall);

        // A picture reopens the engine's conversation with it, so the model's second request is the last one opened.
        var model = _engine.Opens.Last().Messages.Concat(_engine.Sent.Skip(1)).ToList();
        model.SelectMany(m => m.ToolResponses ?? []).Single().Content.Should()
            .Contain("/phone/DCIM/Screenshots/shot.png is a picture (image/png, 4 B), attached below for this turn.").And.Contain("2026-11-20, Girona.");
        model.SelectMany(m => m.Images ?? []).Should().ContainSingle().Which.Bytes.Should().Equal(picture);
    }

    [Fact]
    public async Task ATurn_RunsToItsToolCall_TheHostAnswersIt_AndTheReplyComesBack()
    {
        _engine.Answers.Enqueue([new(ToolCalls: [new LiteRtLmToolCall("current_time", "{}")]), new(Done: true, PromptTokens: 90, ResponseTokens: 5)]);
        _engine.Answers.Enqueue([new(Text: "It is "), new(Text: "16:05."), new(Done: true, PromptTokens: 110, ResponseTokens: 6)]);

        var registered = Read(
            await CallAsync("profiles.register", new RegisterProfileCall(Plugin, Profile()), NativeJsonContext.Default.RegisterProfileCall),
            NativeJsonContext.Default.RegisterProfileReply);
        registered.Error.Should().BeNull(string.Join("; ", registered.Error?.Problems ?? []) + registered.Error?.Message);

        var request = new TurnRequest
        {
            MessageId = "m1",
            ProfileHash = registered.Hash!,
            ConversationId = "c1",
            Person = new TurnPerson { Subject = "owner" },
            Prompt = "what time is it?",
        };
        var started = Read(await CallAsync("turns.start", new StartTurnCall(Plugin, request), NativeJsonContext.Default.StartTurnCall), NativeJsonContext.Default.StartTurnReply);
        started.Error.Should().BeNull();
        var followed = Read(await CallAsync("turns.follow", new FollowCall(Plugin, started.TurnId!, 0), NativeJsonContext.Default.FollowCall), NativeJsonContext.Default.FollowReply);
        var reader = followed.Reader!.Value;

        var untilCall = await FramesUntilAsync(reader, FrameTypes.ToolCalled);
        var called = Read(untilCall.Single(f => f.Event == FrameTypes.ToolCalled).Json, AgentContractsJsonContext.Default.ToolCalledFrame);
        called.Tool.Should().Be("current_time");

        var answered = Read(
            await CallAsync("tools.answer", new AnswerToolCall(Plugin, started.TurnId!, called.CallId, new ToolResultPost { Text = """{"time":"16:05"}""" }), NativeJsonContext.Default.AnswerToolCall),
            NativeJsonContext.Default.DoneReply);
        answered.Error.Should().BeNull();

        var rest = await FramesUntilAsync(reader, FrameTypes.TurnFinal);
        Read(rest.Single(f => f.Event == FrameTypes.TurnFinal).Json, AgentContractsJsonContext.Default.TurnFinalFrame).Text.Should().Be("It is 16:05.");
        await CallAsync("turns.close", new CloseCall(reader), NativeJsonContext.Default.CloseCall);

        // The engine opened once: the call's result went to the open conversation.
        _engine.Opens.Should().ContainSingle();
        _engine.Opens[0].SystemInstruction.Should().Contain("BASE").And.Contain("You run on the person's phone.");
        _engine.Opens[0].Tools.Select(t => t.Name).Should().Contain("current_time");
        _engine.Sent.Select(m => m.Role).Should().Equal(LiteRtLmMessage.User, LiteRtLmMessage.ToolRole);
        _engine.Sent[1].ToolResponses!.Single().Content.Should().Contain("16:05");
    }

    // The engine ends a reply at the full window as it ends any other: with its counts and no word about it.
    [Fact]
    public async Task AReplyTheEngineEndsAtTheFullWindow_GoesOn_OrSaysThatItStopsThere()
    {
        LiteRtLmChunk[] full = [new(Text: "On day 2"), new(Done: true, PromptTokens: 7_700, ResponseTokens: 492)];
        _engine.Answers.Enqueue(full);
        _engine.Answers.Enqueue([new(Text: " Nora moved the ladder."), new(Done: true, PromptTokens: 5_000, ResponseTokens: 9)]);
        (await SayAsync("c1", "write it out again")).Should().Be("On day 2 Nora moved the ladder.");

        for (var i = 0; i < 3; i++)
            _engine.Answers.Enqueue(full);
        (await SayAsync("c1", "and once more")).Should().Be("On day 2On day 2On day 2\n\n" + new Llm.Agent.LlmAgentOptions().WindowFullNote);

        _engine.Answers.Enqueue([new(Text: "56."), new(Done: true, PromptTokens: 5_000, ResponseTokens: 2)]);
        (await SayAsync("c1", "what is seven times eight?")).Should().Be("56.");
    }

    private async Task<string?> SayAsync(string conversation, string prompt)
    {
        var registered = Read(
            await CallAsync("profiles.register", new RegisterProfileCall(Plugin, Profile()), NativeJsonContext.Default.RegisterProfileCall),
            NativeJsonContext.Default.RegisterProfileReply);
        var request = new TurnRequest
        {
            MessageId = Guid.NewGuid().ToString("N"), ProfileHash = registered.Hash!, ConversationId = conversation,
            Person = new TurnPerson { Subject = "owner" }, Prompt = prompt,
        };
        var started = Read(await CallAsync("turns.start", new StartTurnCall(Plugin, request), NativeJsonContext.Default.StartTurnCall), NativeJsonContext.Default.StartTurnReply);
        var reader = Read(await CallAsync("turns.follow", new FollowCall(Plugin, started.TurnId!, 0), NativeJsonContext.Default.FollowCall), NativeJsonContext.Default.FollowReply).Reader!.Value;
        var frames = await FramesUntilAsync(reader, FrameTypes.TurnFinal);
        await CallAsync("turns.close", new CloseCall(reader), NativeJsonContext.Default.CloseCall);
        return Read(frames.Single(f => f.Event == FrameTypes.TurnFinal).Json, AgentContractsJsonContext.Default.TurnFinalFrame).Text;
    }

    [Fact]
    public async Task AnUnknownMethod_AndAnUnknownTurn_AreRefusedWithTheirCodes()
    {
        Read(await NativeCalls.Dispatch(_harness, "turns.teleport", "{}"), NativeJsonContext.Default.DoneReply).Error!.Error.Should().Be("unknown-method");
        Read(await CallAsync("turns.follow", new FollowCall(Plugin, "nope", 0), NativeJsonContext.Default.FollowCall), NativeJsonContext.Default.FollowReply)
            .Error!.Error.Should().Be(HarnessErrors.TurnUnknown);
        Read(await CallAsync("tools.answer", new AnswerToolCall(Plugin, "nope", "c", new ToolResultPost { Text = "x" }), NativeJsonContext.Default.AnswerToolCall), NativeJsonContext.Default.DoneReply)
            .Error!.Error.Should().Be(HarnessErrors.TurnUnknown);
    }

    [Fact]
    public async Task ATurnForAnUnregisteredProfile_IsRefused()
    {
        var request = new TurnRequest
        {
            MessageId = "m1", ProfileHash = "unknown", ConversationId = "c1", Person = new TurnPerson { Subject = "owner" }, Prompt = "hi",
        };
        Read(await CallAsync("turns.start", new StartTurnCall(Plugin, request), NativeJsonContext.Default.StartTurnCall), NativeJsonContext.Default.StartTurnReply)
            .Error!.Error.Should().Be(HarnessErrors.ProfileUnknown);
    }

    [Fact]
    public async Task APersonsProfile_IsWritten_Read_AndCleared()
    {
        var written = Read(
            await CallAsync("person.write", new WritePersonFactCall(Plugin, "owner", "name", new PersonFactWrite { Value = "Heisen" }), NativeJsonContext.Default.WritePersonFactCall),
            NativeJsonContext.Default.PersonFactReply);
        written.Error.Should().BeNull();

        var read = Read(await CallAsync("person.read", new PersonCall(Plugin, "owner"), NativeJsonContext.Default.PersonCall), NativeJsonContext.Default.PersonReply);
        read.Person!.Facts.Should().ContainSingle(f => f.Key == "name" && f.Value == "Heisen");

        await CallAsync("person.clear", new ClearPersonFactCall(Plugin, "owner", "name"), NativeJsonContext.Default.ClearPersonFactCall);
        var cleared = Read(await CallAsync("person.read", new PersonCall(Plugin, "owner"), NativeJsonContext.Default.PersonCall), NativeJsonContext.Default.PersonReply);
        cleared.Person!.Facts.Should().BeEmpty();
    }

    [Fact]
    public async Task APersonsMemory_IsWritten_Listed_AndForgotten()
    {
        var written = Read(
            await CallAsync("memories.write", new WriteMemoryCall(Plugin, "owner", "colour", new MemoryWrite { Summary = "Likes green." }), NativeJsonContext.Default.WriteMemoryCall),
            NativeJsonContext.Default.MemoryReply);
        written.Error.Should().BeNull();
        written.Memory!.Source.Should().Be("person");

        var listed = Read(await CallAsync("memories.list", new MemoriesCall(Plugin, "owner"), NativeJsonContext.Default.MemoriesCall), NativeJsonContext.Default.MemoriesReply);
        listed.Memories!.Memories.Should().ContainSingle(m => m.Key == "colour" && m.Summary == "Likes green.");

        // A line no reading proposed a day for has no proposal to answer.
        Read(await CallAsync("memories.proposal", new AnswerMemoryProposalCall(Plugin, "owner", "colour", Accept: true), NativeJsonContext.Default.AnswerMemoryProposalCall),
            NativeJsonContext.Default.MemoryReply).Error!.Error.Should().Be(HarnessErrors.BadRequest);
        Read(await CallAsync("memories.proposal", new AnswerMemoryProposalCall(Plugin, "owner", "nope", Accept: false), NativeJsonContext.Default.AnswerMemoryProposalCall),
            NativeJsonContext.Default.MemoryReply).Error!.Error.Should().Be(HarnessErrors.NotFound);

        await CallAsync("memories.forget", new ForgetMemoryCall(Plugin, "owner", "colour"), NativeJsonContext.Default.ForgetMemoryCall);
        Read(await CallAsync("memories.list", new MemoriesCall(Plugin, "owner"), NativeJsonContext.Default.MemoriesCall), NativeJsonContext.Default.MemoriesReply)
            .Memories!.Memories.Should().BeEmpty();
    }

    [Fact]
    public async Task TheAgentsKnowledge_IsAFolderOfDocuments_ListedLabelledRemovedAndPutBack_WithNoPersonInvolved()
    {
        Read(await CallAsync("knowledge.newFolder", new KnowledgePathCall(Plugin, "valheim"), NativeJsonContext.Default.KnowledgePathCall), NativeJsonContext.Default.DoneReply)
            .Error.Should().BeNull();
        var written = Read(
            await CallAsync("knowledge.newDocument", new KnowledgeDocumentCall(Plugin, new KnowledgeDocumentWrite
            {
                Path = "valheim/join", Text = "# Valheim\n\n## Friends cannot join\n\nOpen the game port.\n",
            }), NativeJsonContext.Default.KnowledgeDocumentCall),
            NativeJsonContext.Default.KnowledgeRowReply);
        written.Error.Should().BeNull();
        written.Document!.Path.Should().Be("valheim/join.md");
        written.Document.State.Should().Be(KnowledgeFileStates.Read);

        var taken = Read(
            await CallAsync("knowledge.newDocument", new KnowledgeDocumentCall(Plugin, new KnowledgeDocumentWrite { Path = "valheim/join.md", Text = "x" }),
                NativeJsonContext.Default.KnowledgeDocumentCall),
            NativeJsonContext.Default.KnowledgeRowReply);
        taken.Error!.Error.Should().Be(HarnessErrors.Conflict);

        var sources = Read(await CallAsync("knowledge.list", new KnowledgeCall(Plugin), NativeJsonContext.Default.KnowledgeCall), NativeJsonContext.Default.KnowledgeSourcesReply);
        sources.Sources!.Sources.Should().ContainSingle(s => s.Id == KnowledgeSourceKinds.FolderId && s.Documents == 1);

        Read(await CallAsync("knowledge.labels", new KnowledgeLabelsCall(Plugin, "folder", new KnowledgeLabels { Path = "valheim", Subject = "Valheim", Kind = "trouble" }),
            NativeJsonContext.Default.KnowledgeLabelsCall), NativeJsonContext.Default.DoneReply).Error.Should().BeNull();
        var document = Read(
            await CallAsync("knowledge.document", new KnowledgeSourceCall(Plugin, "folder", "valheim/join.md"), NativeJsonContext.Default.KnowledgeSourceCall),
            NativeJsonContext.Default.KnowledgeDocumentReply);
        document.Document!.Subject.Should().Be("Valheim");
        document.Document.SubjectFrom.Should().Be(KnowledgeLabelOrigins.Folder);
        document.Document.Editable.Should().BeTrue();

        Read(await CallAsync("knowledge.remove", new KnowledgeSourceCall(Plugin, "folder", "valheim/join.md"), NativeJsonContext.Default.KnowledgeSourceCall),
            NativeJsonContext.Default.DoneReply).Error.Should().BeNull();
        var entries = Read(
            await CallAsync("knowledge.entries", new KnowledgeEntriesCall(Plugin, "folder", "valheim"), NativeJsonContext.Default.KnowledgeEntriesCall),
            NativeJsonContext.Default.KnowledgeEntriesReply).Entries!;
        entries.Documents.Should().BeEmpty();
        entries.Removed.Should().ContainSingle(r => r.Path == "valheim/join.md");
        Read(await CallAsync("knowledge.putBack", new KnowledgeSourceCall(Plugin, "folder", "valheim/join.md"), NativeJsonContext.Default.KnowledgeSourceCall),
            NativeJsonContext.Default.DoneReply).Error.Should().BeNull();
        Read(await CallAsync("knowledge.entries", new KnowledgeEntriesCall(Plugin, "folder", "valheim"), NativeJsonContext.Default.KnowledgeEntriesCall),
            NativeJsonContext.Default.KnowledgeEntriesReply).Entries!.Documents.Should().ContainSingle();

        Read(await CallAsync("knowledge.drafts", new KnowledgeCall(Plugin), NativeJsonContext.Default.KnowledgeCall), NativeJsonContext.Default.KnowledgeDraftsReply)
            .Drafts!.WriteUps.Should().BeEmpty();
        Read(await CallAsync("knowledge.confirm", new WriteUpCall(Plugin, "wu-none"), NativeJsonContext.Default.WriteUpCall), NativeJsonContext.Default.KnowledgeRowReply)
            .Error!.Error.Should().Be(HarnessErrors.NotFound);
        Read(await CallAsync("knowledge.run", new KnowledgeRunCall(Plugin), NativeJsonContext.Default.KnowledgeRunCall), NativeJsonContext.Default.KnowledgePassReply)
            .Error.Should().BeNull();
    }

    // The directories of a phone, which the host lists, states and reads itself.
    private sealed class PhoneDirectories(Dictionary<string, (string Version, byte[] Bytes)> files) : INativeDirectories
    {
        public NativeDirectoryAnswer? Call(NativeDirectoryRequest request) => request.Op switch
        {
            "directories" => request.Path is "/phone/DCIM" or "/phone"
                ? new NativeDirectoryAnswer(Directories: request.Path == "/phone" ? [new NativeDirectoryEntry("DCIM", "/phone/DCIM", 2)] : [])
                : new NativeDirectoryAnswer(Exists: false),
            "files" => new NativeDirectoryAnswer(
                Files: [.. files.Select(f => new NativeDirectoryFile(f.Key, f.Value.Version, f.Key.EndsWith(".md", StringComparison.Ordinal) ? "text" : "picture", f.Value.Bytes.Length, "2026-12-01", "Barcelona", f.Key.EndsWith(".png", StringComparison.Ordinal) ? "image/png" : null))]),
            "read" => files.TryGetValue(request.Path, out var held) ? new NativeDirectoryAnswer(Bytes: held.Bytes) : new NativeDirectoryAnswer(Exists: false),
            _ => null,
        };
    }

    [Fact]
    public async Task ADirectoryTheHostReads_IsAddedBrowsedReadAndTakenOutThroughTheHostsFunctions()
    {
        var phone = new Dictionary<string, (string, byte[])>
        {
            ["/phone/DCIM/notes.md"] = ("v1", "# Trip\n\n## Flight\n\nGate B12.\n"u8.ToArray()),
            ["/phone/DCIM/shot.png"] = ("v1", [137, 80, 78, 71]),
            ["/phone/DCIM/.hidden/x.md"] = ("v1", "x"u8.ToArray()),
        };
        using var services = NativeCalls.Build(
            new NativeOpen { StateDirectory = Path.Combine(_root, "phone-state"), PromptsDirectory = Path.Combine(_root, "prompts"), ContextWindow = 8192 },
            _engine, directories: new NativeDirectories(new PhoneDirectories(phone)));
        var harness = services.GetRequiredService<LocalHarness>();
        Task<string> Call<T>(string method, T request, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type) =>
            NativeCalls.Dispatch(harness, method, JsonSerializer.Serialize(request, type));

        var browse = Read(await Call("knowledge.browse", new KnowledgeBrowseCall(Plugin, "/phone"), NativeJsonContext.Default.KnowledgeBrowseCall), NativeJsonContext.Default.KnowledgeBrowseReply);
        browse.Browse!.Entries.Should().ContainSingle(e => e.Name == "DCIM" && e.Files == 2 && !e.Added);
        var refused = Read(await Call("knowledge.add", new KnowledgeAddCall(Plugin, new KnowledgeDirectoryAdd { Path = "/phone/nowhere" }), NativeJsonContext.Default.KnowledgeAddCall), NativeJsonContext.Default.KnowledgeSourceReply);
        refused.Error!.Error.Should().Be(HarnessErrors.BadRequest);

        var added = Read(
            await Call("knowledge.add", new KnowledgeAddCall(Plugin, new KnowledgeDirectoryAdd { Path = "/phone/DCIM", Subject = "Trip" }), NativeJsonContext.Default.KnowledgeAddCall),
            NativeJsonContext.Default.KnowledgeSourceReply).Source!;
        Read(await Call("knowledge.run", new KnowledgeRunCall(Plugin), NativeJsonContext.Default.KnowledgeRunCall), NativeJsonContext.Default.KnowledgePassReply).Error.Should().BeNull();

        var entries = Read(
            await Call("knowledge.entries", new KnowledgeEntriesCall(Plugin, added.Id, ""), NativeJsonContext.Default.KnowledgeEntriesCall), NativeJsonContext.Default.KnowledgeEntriesReply).Entries!;
        entries.Documents.Select(d => (d.Name, d.FileKind, d.Subject, d.Place, d.Day)).Should().Equal(
            ("notes.md", "text", "Trip", "Barcelona", "2026-12-01"), ("shot.png", "picture", "Trip", "Barcelona", "2026-12-01"));
        var document = Read(
            await Call("knowledge.document", new KnowledgeSourceCall(Plugin, added.Id, "notes.md"), NativeJsonContext.Default.KnowledgeSourceCall), NativeJsonContext.Default.KnowledgeDocumentReply).Document!;
        document.Passages.Should().ContainSingle(p => p.Text.Contains("Gate B12."));

        phone.Remove("/phone/DCIM/shot.png");
        await Call("knowledge.run", new KnowledgeRunCall(Plugin), NativeJsonContext.Default.KnowledgeRunCall);
        Read(await Call("knowledge.entries", new KnowledgeEntriesCall(Plugin, added.Id, ""), NativeJsonContext.Default.KnowledgeEntriesCall), NativeJsonContext.Default.KnowledgeEntriesReply)
            .Entries!.Documents.Should().ContainSingle(d => d.Name == "notes.md");
        Read(await Call("knowledge.removeSource", new KnowledgeSourceCall(Plugin, added.Id), NativeJsonContext.Default.KnowledgeSourceCall), NativeJsonContext.Default.DoneReply).Error.Should().BeNull();
    }

    [Fact]
    public async Task APrivateEntry_IsWrittenSealed_ReadBackSealed_AndOpenedForATurnByTheHostsAnswer()
    {
        var write = new MemoryWrite
        {
            Summary = "Car insurance policy.",
            Private = true,
            SealedBody = [1, 2, 3],
            SealedFiles = [new MemorySealedFile { Name = "policy.png", MimeType = "image/png", Kind = "image", Bytes = [4, 5] }],
        };
        var written = Read(
            await CallAsync("memories.write", new WriteMemoryCall(Plugin, "owner", "policy", write), NativeJsonContext.Default.WriteMemoryCall),
            NativeJsonContext.Default.MemoryReply);
        written.Error.Should().BeNull("the harness in an app keeps private entries");
        written.Memory!.Private.Should().BeTrue();
        written.Memory.Body.Should().BeEmpty();

        var sealedReply = Read(
            await CallAsync("memories.sealed", new SealedMemoryCall(Plugin, "owner", "policy"), NativeJsonContext.Default.SealedMemoryCall),
            NativeJsonContext.Default.SealedMemoryReply);
        sealedReply.Sealed!.Body.Should().Equal(1, 2, 3);
        sealedReply.Sealed.Files.Should().ContainSingle().Which.Bytes.Should().Equal(4, 5);
        Read(await CallAsync("memories.sealed", new SealedMemoryCall(Plugin, "owner", "nope"), NativeJsonContext.Default.SealedMemoryCall),
            NativeJsonContext.Default.SealedMemoryReply).Error!.Error.Should().Be(HarnessErrors.NotFound);

        _engine.Answers.Enqueue([new(ToolCalls: [new LiteRtLmToolCall("recall", """{"query":"policy"}""")]), new(Done: true, PromptTokens: 90, ResponseTokens: 5)]);
        _engine.Answers.Enqueue([new(Text: "Policy 998877."), new(Done: true, PromptTokens: 120, ResponseTokens: 4)]);
        var registered = Read(
            await CallAsync("profiles.register", new RegisterProfileCall(Plugin, Profile()), NativeJsonContext.Default.RegisterProfileCall),
            NativeJsonContext.Default.RegisterProfileReply);
        var request = new TurnRequest
        {
            MessageId = "m1", ProfileHash = registered.Hash!, ConversationId = "c1", Person = new TurnPerson { Subject = "owner" },
            Prompt = "what is my policy number?",
        };
        var started = Read(await CallAsync("turns.start", new StartTurnCall(Plugin, request), NativeJsonContext.Default.StartTurnCall), NativeJsonContext.Default.StartTurnReply);
        var reader = Read(await CallAsync("turns.follow", new FollowCall(Plugin, started.TurnId!, 0), NativeJsonContext.Default.FollowCall), NativeJsonContext.Default.FollowReply).Reader!.Value;

        var asked = Read(
            (await FramesUntilAsync(reader, FrameTypes.MemoryOpen)).Single(f => f.Event == FrameTypes.MemoryOpen).Json,
            AgentContractsJsonContext.Default.MemoryOpenFrame);
        asked.Key.Should().Be("policy");
        var opened = Read(
            await CallAsync(
                "memories.open",
                new OpenMemoryCall(Plugin, started.TurnId!, asked.CallId, new MemoryOpening { Body = "Policy 998877" }),
                NativeJsonContext.Default.OpenMemoryCall),
            NativeJsonContext.Default.DoneReply);
        opened.Error.Should().BeNull();

        var rest = await FramesUntilAsync(reader, FrameTypes.TurnFinal);
        Read(rest.Single(f => f.Event == FrameTypes.TurnFinal).Json, AgentContractsJsonContext.Default.TurnFinalFrame).Text.Should().Be("Policy 998877.");
        _engine.Sent[1].ToolResponses!.Single().Content.Should().Contain("Policy 998877");
        await CallAsync("turns.close", new CloseCall(reader), NativeJsonContext.Default.CloseCall);
    }

    [Fact]
    public async Task AnAttachedFile_IsTaken_AndAPictureTheModelCannotRead_IsRefused()
    {
        var text = Read(
            await CallAsync("attachments.upload", new UploadCall(Plugin, "owner", "notes.txt", "Buy milk."u8.ToArray()), NativeJsonContext.Default.UploadCall),
            NativeJsonContext.Default.UploadReply);
        text.Error.Should().BeNull();
        text.Attachment!.Kind.Should().Be("text");

        // The scripted engine reads no pictures; a PNG's first bytes make one.
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52, 0, 0, 0, 1, 0, 0, 0, 1, 8, 2, 0, 0, 0];
        Read(await CallAsync("attachments.upload", new UploadCall(Plugin, "owner", "p.png", png), NativeJsonContext.Default.UploadCall), NativeJsonContext.Default.UploadReply)
            .Error!.Error.Should().Be(HarnessErrors.AttachmentRefused);
    }

    [Fact]
    public async Task APersonsSavedApprovals_AreListed_AndAnUnknownOne_IsNotFoundToRemove()
    {
        Read(await CallAsync("approvals.list", new ApprovalsCall(Plugin, "owner"), NativeJsonContext.Default.ApprovalsCall), NativeJsonContext.Default.ApprovalsReply)
            .Permissions!.Approvals.Should().BeEmpty();
        Read(await CallAsync("approvals.remove", new RemoveApprovalCall(Plugin, "owner", "nope"), NativeJsonContext.Default.RemoveApprovalCall), NativeJsonContext.Default.DoneReply)
            .Error!.Error.Should().Be(HarnessErrors.NotFound);
    }

    [Fact]
    public async Task TheAgentsTools_AreListedWithTheirSwitches_AndThePersonSwitchesOne_ButNeverAFixedOrUnknownOne()
    {
        Read(await CallAsync("tools.switches", new ToolSwitchesCall(Plugin), NativeJsonContext.Default.ToolSwitchesCall), NativeJsonContext.Default.ToolSwitchesReply)
            .Error!.Error.Should().Be(HarnessErrors.NotFound);
        await CallAsync("profiles.register", new RegisterProfileCall(Plugin, Profile()), NativeJsonContext.Default.RegisterProfileCall);

        var listed = Read(await CallAsync("tools.switches", new ToolSwitchesCall(Plugin), NativeJsonContext.Default.ToolSwitchesCall), NativeJsonContext.Default.ToolSwitchesReply);
        listed.Switches!.Tools.Single(t => t.Name == "monitor").Should().Match<ToolSwitchInfo>(t => t.On && t.Group == ToolGroups.Assistant && t.Standing == 0);
        listed.Switches.Tools.Single(t => t.Name == "current_time").Should().Match<ToolSwitchInfo>(t => t.On && t.Group == ToolGroups.Agent);

        var switched = Read(
            await CallAsync("tools.switch", new SwitchToolCall(Plugin, "owner", "monitor", false), NativeJsonContext.Default.SwitchToolCall),
            NativeJsonContext.Default.ToolSwitchesReply);
        switched.Switches!.Tools.Single(t => t.Name == "monitor").Should().Match<ToolSwitchInfo>(t => !t.On && t.By == "owner");

        Read(await CallAsync("tools.switch", new SwitchToolCall(Plugin, "owner", "question", false), NativeJsonContext.Default.SwitchToolCall), NativeJsonContext.Default.ToolSwitchesReply)
            .Error!.Error.Should().Be(HarnessErrors.BadRequest);
        Read(await CallAsync("tools.switch", new SwitchToolCall(Plugin, "owner", "nope", false), NativeJsonContext.Default.SwitchToolCall), NativeJsonContext.Default.ToolSwitchesReply)
            .Error!.Error.Should().Be(HarnessErrors.NotFound);
    }

    [Fact]
    public async Task TheAgentsHooks_AreListed_AndThePersonSwitchesOne()
    {
        Task<string> ListAsync() => CallAsync("hooks.list", new HooksCall(Plugin), NativeJsonContext.Default.HooksCall);
        HooksReply Hooks(string json) => Read(json, NativeJsonContext.Default.HooksReply);

        Hooks(await ListAsync()).Error!.Error.Should().Be(HarnessErrors.NotFound);
        await CallAsync("profiles.register", new RegisterProfileCall(Plugin, Profile()), NativeJsonContext.Default.RegisterProfileCall);
        Hooks(await ListAsync()).Hooks!.Hooks.Should().Contain(h => h.Name == "fabricated-figure" && h.On);

        Hooks(await CallAsync("hooks.set", new SetHookCall(Plugin, "owner", "fabricated-figure", false), NativeJsonContext.Default.SetHookCall))
            .Hooks!.Hooks.Should().Contain(h => h.Name == "fabricated-figure" && !h.On && h.By == "owner");

        // An app's host runs no scripts, so none is written.
        var hook = new HookWrite { Title = "Ask first", Point = "before-call", Tool = "current_time", Script = "exit 0" };
        Hooks(await ListAsync()).Hooks!.Scripts.Should().BeFalse();
        Hooks(await CallAsync("hooks.write", new WriteHookCall(Plugin, "owner", hook), NativeJsonContext.Default.WriteHookCall))
            .Error!.Error.Should().Be(HarnessErrors.BadRequest);
        Hooks(await CallAsync("hooks.remove", new RemoveHookCall(Plugin, "owner", "own-1"), NativeJsonContext.Default.RemoveHookCall))
            .Error!.Error.Should().Be(HarnessErrors.NotFound);
    }

    [Fact]
    public async Task APersonsMonitors_AreListed_AndOneTheyDoNotHold_IsNotFoundToStop()
    {
        Read(await CallAsync("monitors.list", new MonitorsCall(Plugin, "owner"), NativeJsonContext.Default.MonitorsCall), NativeJsonContext.Default.MonitorsReply)
            .Monitors!.Monitors.Should().BeEmpty();
        Read(await CallAsync("monitors.list", new MonitorsCall(Plugin, "owner", "c1"), NativeJsonContext.Default.MonitorsCall), NativeJsonContext.Default.MonitorsReply)
            .Monitors!.Monitors.Should().BeEmpty();
        Read(await CallAsync("monitors.stop", new StopMonitorCall(Plugin, "owner", "nope"), NativeJsonContext.Default.StopMonitorCall), NativeJsonContext.Default.DoneReply)
            .Error!.Error.Should().Be(HarnessErrors.NotFound);
    }

    /// <summary>Runs one turn that answers <paramref name="reply"/> with no call; answers its <c>recordId</c>.</summary>
    private async Task<long> TurnAsync(string conversationId, string messageId, string prompt, string reply)
    {
        _engine.Answers.Enqueue([new(Text: reply), new(Done: true, PromptTokens: 50, ResponseTokens: 4)]);
        var hash = Read(
            await CallAsync("profiles.register", new RegisterProfileCall(Plugin, Profile()), NativeJsonContext.Default.RegisterProfileCall),
            NativeJsonContext.Default.RegisterProfileReply).Hash!;
        var request = new TurnRequest
        {
            MessageId = messageId, ProfileHash = hash, ConversationId = conversationId, Person = new TurnPerson { Subject = "owner" }, Prompt = prompt,
        };
        var started = Read(await CallAsync("turns.start", new StartTurnCall(Plugin, request), NativeJsonContext.Default.StartTurnCall), NativeJsonContext.Default.StartTurnReply);
        var reader = Read(await CallAsync("turns.follow", new FollowCall(Plugin, started.TurnId!, 0), NativeJsonContext.Default.FollowCall), NativeJsonContext.Default.FollowReply).Reader!.Value;
        var frames = await FramesUntilAsync(reader, FrameTypes.TurnFinal);
        await CallAsync("turns.close", new CloseCall(reader), NativeJsonContext.Default.CloseCall);
        return Read(frames.Single(f => f.Event == FrameTypes.TurnFinal).Json, AgentContractsJsonContext.Default.TurnFinalFrame).RecordId;
    }

    [Fact]
    public async Task ATurnsRating_IsStoredOnTheTurn_WithItsNote_AndAnUnknownTurn_IsNotFound()
    {
        var record = await TurnAsync("c1", "m1", "turn on the flashlight", "Done.");
        record.Should().BePositive();

        var rated = Read(
            await CallAsync("turns.rate", new RateCall(Plugin, "owner", "c1", record, new FeedbackRequest { Rating = "down", Note = "It was already on." }), NativeJsonContext.Default.RateCall),
            NativeJsonContext.Default.DoneReply);
        rated.Error.Should().BeNull();

        var history = await _services.GetRequiredService<IConversationStore>()
            .GetHistoryAsync(Plugin, Conversations.ConversationKeys.Of("owner", "c1"), CancellationToken.None);
        var feedback = history.Single(e => e.Id == record).Feedback!;
        feedback.Rating.Should().Be(Llm.Models.TurnFeedbackRating.Down);
        feedback.Note.Should().Be("It was already on.");

        Read(await CallAsync("turns.rate", new RateCall(Plugin, "owner", "c1", record + 99, new FeedbackRequest { Rating = "up" }), NativeJsonContext.Default.RateCall), NativeJsonContext.Default.DoneReply)
            .Error!.Error.Should().Be(HarnessErrors.NotFound);
        Read(await CallAsync("turns.rate", new RateCall(Plugin, "owner", "c1", record, new FeedbackRequest { Rating = "meh" }), NativeJsonContext.Default.RateCall), NativeJsonContext.Default.DoneReply)
            .Error!.Error.Should().Be(HarnessErrors.BadRequest);
    }

    [Fact]
    public async Task ABranch_KeepsTheTurnsThroughItsCut_AndAskingForItAgain_FindsIt()
    {
        var first = await TurnAsync("c1", "m1", "set a timer for 5 minutes", "Set.");
        await TurnAsync("c1", "m2", "make it 10", "Changed.");

        var branched = Read(
            await CallAsync("conversations.branch", new BranchCall(Plugin, "owner", "c1", new BranchConversationRequest { ConversationId = "c2", ThroughRecordId = first }), NativeJsonContext.Default.BranchCall),
            NativeJsonContext.Default.BranchReply);
        branched.Error.Should().BeNull();
        branched.Created.Should().BeTrue();
        branched.Conversation!.Id.Should().Be("c2");
        branched.Conversation.BranchedFrom!.ConversationId.Should().Be("c1");

        var history = await _services.GetRequiredService<IConversationStore>()
            .GetHistoryAsync(Plugin, Conversations.ConversationKeys.Of("owner", "c2"), CancellationToken.None);
        history.Where(e => e.Turn is not null).Select(e => e.Id).Should().Equal(first);

        var again = Read(
            await CallAsync("conversations.branch", new BranchCall(Plugin, "owner", "c1", new BranchConversationRequest { ConversationId = "c2", ThroughRecordId = first }), NativeJsonContext.Default.BranchCall),
            NativeJsonContext.Default.BranchReply);
        again.Created.Should().BeFalse();

        Read(await CallAsync("conversations.branch", new BranchCall(Plugin, "owner", "nope", new BranchConversationRequest()), NativeJsonContext.Default.BranchCall), NativeJsonContext.Default.BranchReply)
            .Error!.Error.Should().Be(HarnessErrors.NotFound);
    }

    [Fact]
    public async Task HidingAConversation_TakesItOutOfTheList_AndKeepsItsEntries()
    {
        await TurnAsync("c1", "m1", "turn on the flashlight", "Done.");
        var store = _services.GetRequiredService<IConversationStore>();
        var scope = Conversations.ConversationKeys.ScopeOf("owner");

        Read(await CallAsync("conversations.hide", new HideCall(Plugin, "owner", "c1"), NativeJsonContext.Default.HideCall), NativeJsonContext.Default.DoneReply)
            .Error.Should().BeNull();

        (await store.ListConversationsAsync(Plugin, scope)).Should().BeEmpty();
        (await store.ListConversationsAsync(Plugin, scope, includeDeleted: true)).Should().ContainSingle().Which.Deleted.Should().BeTrue();
        Read(await CallAsync("conversations.hide", new HideCall(Plugin, "owner", "c1"), NativeJsonContext.Default.HideCall), NativeJsonContext.Default.DoneReply)
            .Error.Should().BeNull("hiding what is hidden is the state asked for");
    }

    [Fact]
    public async Task TheConversationsAreListed_AndAHiddenOneIsListedAsHidden_WhenTheListIncludesHidden()
    {
        await TurnAsync("c1", "m1", "turn on the flashlight", "Done.");
        await TurnAsync("c2", "m2", "set a timer", "Set.");
        Read(await CallAsync("conversations.hide", new HideCall(Plugin, "owner", "c2"), NativeJsonContext.Default.HideCall), NativeJsonContext.Default.DoneReply)
            .Error.Should().BeNull();

        var list = Read(
            await CallAsync("conversations.list", new ListConversationsCall(Plugin, "owner"), NativeJsonContext.Default.ListConversationsCall),
            NativeJsonContext.Default.ListConversationsReply);
        list.Error.Should().BeNull();
        var listed = list.Conversations!.Conversations.OrderBy(c => c.Id).ToList();
        listed.Select(c => c.Id).Should().Equal("c1", "c2");
        listed[0].Hidden.Should().BeFalse();
        listed[0].Title.Should().Be("turn on the flashlight");
        listed[1].Hidden.Should().BeTrue();

        var blank = Read(
            await CallAsync("conversations.list", new ListConversationsCall(Plugin, ""), NativeJsonContext.Default.ListConversationsCall),
            NativeJsonContext.Default.ListConversationsReply);
        blank.Error!.Error.Should().Be(HarnessErrors.BadRequest);
    }

    [Fact]
    public async Task AConversation_IsReadAsItsHistory_AndAnUnknownOne_IsEmpty()
    {
        await TurnAsync("c1", "m1", "turn on the flashlight", "Done.");

        var read = Read(
            await CallAsync("conversations.read", new ReadConversationCall(Plugin, "owner", "c1"), NativeJsonContext.Default.ReadConversationCall),
            NativeJsonContext.Default.ReadConversationReply);
        read.Error.Should().BeNull();
        read.Conversation!.Id.Should().Be("c1");
        read.Conversation.Entries.Should().ContainSingle().Which.Turn!.Prompt.Should().Be("turn on the flashlight");

        var unknown = Read(
            await CallAsync("conversations.read", new ReadConversationCall(Plugin, "owner", "nope"), NativeJsonContext.Default.ReadConversationCall),
            NativeJsonContext.Default.ReadConversationReply);
        unknown.Error.Should().BeNull();
        unknown.Conversation!.Entries.Should().BeEmpty();

        Read(
            await CallAsync("conversations.read", new ReadConversationCall(Plugin, "", "c1"), NativeJsonContext.Default.ReadConversationCall),
            NativeJsonContext.Default.ReadConversationReply)
            .Error!.Error.Should().Be(HarnessErrors.BadRequest);
    }

    [Fact]
    public async Task TheContextBreakdown_IsRefusedWithoutAProfile_AndItemizesTheConversationOnceThereIsOne()
    {
        Read(
            await CallAsync("context.breakdown", new ContextCall(Plugin, "owner", "c1"), NativeJsonContext.Default.ContextCall),
            NativeJsonContext.Default.ContextReply)
            .Error!.Error.Should().Be(HarnessErrors.AgentUnavailable);

        await TurnAsync("c1", "m1", "turn on the flashlight", "Done.");
        var read = Read(
            await CallAsync("context.breakdown", new ContextCall(Plugin, "owner", "c1"), NativeJsonContext.Default.ContextCall),
            NativeJsonContext.Default.ContextReply);

        read.Error.Should().BeNull();
        var context = read.Context!;
        context.CountAvailable.Should().BeTrue("the engine renders its prompts and its model's tokenizer counts them");
        context.Lines.Should().NotBeEmpty();
        context.Tokens.Should().BePositive().And.Be(context.Lines.Sum(l => l.Tokens));
        context.FreeTokens.Should().Be(8192 - (int)(8192 * 0.15) - context.Tokens);
        context.Lines.Single(l => l.Key == ContextLineKeys.Messages).Tokens.Should().BePositive();
        context.Lines.Single(l => l.Key == ContextLineKeys.SystemPrompt).Tokens.Should().BePositive();
        context.WindowTokens.Should().Be(8192);
        context.Running.Should().BeFalse();
        context.Measured!.PromptTokens.Should().BePositive();
    }

    [Fact]
    public async Task TheContextBreakdown_DescribesTheConversationTheEngineHolds_AndTotalsWhatTheEngineCounts()
    {
        _engine.Holding = true;
        await TurnAsync("c1", "m1", "turn on the flashlight", "Done.");
        await TurnAsync("c1", "m2", "and turn it off", "Off.");

        var held = Read(
            await CallAsync("context.breakdown", new ContextCall(Plugin, "owner", "c1"), NativeJsonContext.Default.ContextCall),
            NativeJsonContext.Default.ContextReply).Context!;
        _engine.Holding = false;
        var replayed = Read(
            await CallAsync("context.breakdown", new ContextCall(Plugin, "owner", "c1"), NativeJsonContext.Default.ContextCall),
            NativeJsonContext.Default.ContextReply).Context!;

        _engine.Continued.Should().BeTrue("the second turn went on from the engine's conversation");
        held.CountAvailable.Should().BeTrue();
        held.Tokens.Should().Be(_engine.Held, "the total is the engine's own count of what it holds");
        held.Tokens.Should().Be(held.Lines.Sum(l => l.Tokens), "the lines add up to it");
        held.Lines.Single(l => l.Key == ContextLineKeys.Messages).Tokens
            .Should().Be(replayed.Lines.Single(l => l.Key == ContextLineKeys.Messages).Tokens, "the history replays the reminders the messages were sent with");
    }

    [Fact]
    public async Task TheContextBreakdown_SaysItCannotCount_WhenTheModelFileCannotBeRead()
    {
        _engine.ModelFile = Path.Combine(_root, "absent.litertlm");
        await TurnAsync("c1", "m1", "turn on the flashlight", "Done.");

        var context = Read(
            await CallAsync("context.breakdown", new ContextCall(Plugin, "owner", "c1"), NativeJsonContext.Default.ContextCall),
            NativeJsonContext.Default.ContextReply).Context!;

        context.CountAvailable.Should().BeFalse("a model whose tokenizer cannot be read has no count");
        context.Lines.Should().BeEmpty();
        context.Tokens.Should().BeNull();
        context.FreeTokens.Should().BeNull();
        context.WindowTokens.Should().Be(8192);
        context.Measured!.PromptTokens.Should().BePositive();
    }

    internal sealed class ScriptedEngine : ILiteRtLmEngine
    {
        public Queue<LiteRtLmChunk[]> Answers { get; } = new();

        public List<LiteRtLmConversation> Opens { get; } = [];

        public List<LiteRtLmMessage> Sent { get; } = [];

        public ImageInput Pictures { get; set; } = ImageInput.None;

        public string? ModelFile { get; set; }

        /// <summary>Whether the engine counts what it holds, as a real one does: it prefills what it is sent and decodes its answers.</summary>
        public bool Holding { get; set; }

        /// <summary>The tokens the engine holds, counted as it prefilled and decoded them.</summary>
        public int Held { get; private set; }

        public bool Continued { get; private set; }

        private bool _prefilled;
        private LiteRtLmConversation? _open;

        public Task OpenAsync(LiteRtLmConversation conversation, CancellationToken cancellationToken)
        {
            Opens.Add(conversation);
            _open = conversation;
            _prefilled = false;
            Held = 0;
            return Task.CompletedTask;
        }

        public Task<LiteRtLmReading> ReadAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new LiteRtLmReading(ModelFile, "scripted", Holding && _prefilled ? Held : null));

        // The scripted engine's template: the instruction, the tool names, then each message's text, one line apiece.
        public Task<LiteRtLmRendering> RenderAsync(LiteRtLmRenderRequest request, CancellationToken cancellationToken)
        {
            var conversation = request.Conversation;
            var lines = new List<string> { conversation.SystemInstruction };
            lines.AddRange(conversation.Tools.Select(t => $"tool {t.Name} {t.Description}"));
            foreach (var message in request.Last is null ? conversation.Messages : [.. conversation.Messages, request.Last])
                lines.Add(Line(message));

            return Task.FromResult(new LiteRtLmRendering(string.Join('\n', lines) + "\n"));
        }

        private static string Line(LiteRtLmMessage message) =>
            $"{message.Role} {message.Text}{string.Join(' ', (message.ToolCalls ?? []).Select(c => c.Name))}"
            + string.Join(' ', (message.ToolResponses ?? []).Select(r => r.Content));

        public async IAsyncEnumerable<LiteRtLmChunk> SendAsync(
            LiteRtLmMessage message, int? maxTokens, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Sent.Add(message);
            await Task.Yield();
            var chunks = Answers.Dequeue();
            if (!Holding)
            {
                foreach (var chunk in chunks)
                    yield return chunk;
                yield break;
            }

            var encoder = Llm.Tokenizers.SentencePieceEncoder.Load(Llm.Tests.Tokenizers.TokenizerFixtures.Model("bpe")).Encoder!;
            Continued = _prefilled;
            var prefill = _prefilled
                ? Line(message) + "\n"
                : (await RenderAsync(new LiteRtLmRenderRequest(_open!, message), cancellationToken)).Text!;
            var prompt = Held + (_prefilled ? 0 : encoder.StartTokens) + encoder.Count(prefill);
            var decoded = encoder.Count(string.Concat(chunks.Select(c => c.Text))) + 1;
            Held = prompt + decoded;
            _prefilled = true;
            foreach (var chunk in chunks)
                yield return chunk.Done ? chunk with { PromptTokens = prompt, ResponseTokens = decoded, Prefill = prefill } : chunk;
        }
    }
}

/// <summary>A tool that takes no parameters, as its JSON Schema.</summary>
public sealed record ToolParameters
{
    public string Type { get; init; } = "object";

    public Dictionary<string, string> Properties { get; init; } = [];
}

[System.Text.Json.Serialization.JsonSourceGenerationOptions(PropertyNamingPolicy = System.Text.Json.Serialization.JsonKnownNamingPolicy.CamelCase)]
[System.Text.Json.Serialization.JsonSerializable(typeof(ToolParameters))]
internal sealed partial class NativeTestJson : System.Text.Json.Serialization.JsonSerializerContext;
