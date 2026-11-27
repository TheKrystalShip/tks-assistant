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
public sealed class NativeCallTests : IDisposable
{
    private const string Plugin = "pocket";
    private const string PhoneHome = "phone-a1b2c3";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "native-" + Guid.NewGuid().ToString("N"));
    private readonly ScriptedEngine _engine = new();
    private readonly ServiceProvider _services;
    private readonly LocalHarness _harness;

    public NativeCallTests()
    {
        var prompts = Path.Combine(_root, "prompts");
        Directory.CreateDirectory(prompts);
        File.WriteAllText(Path.Combine(prompts, "base.default.md"), "BASE");
        File.WriteAllText(Path.Combine(prompts, "base.gemma.md"), "BASE");
        _services = NativeCalls.Build(
            new NativeOpen { StateDirectory = Path.Combine(_root, "state"), PromptsDirectory = prompts, ContextWindow = 8192, Home = PhoneHome },
            _engine);
        _harness = _services.GetRequiredService<LocalHarness>();
    }

    public void Dispose()
    {
        _services.Dispose();
        Directory.Delete(_root, recursive: true);
    }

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

        var listed = Read(await CallAsync("memories.list", new MemoriesCall("owner"), NativeJsonContext.Default.MemoriesCall), NativeJsonContext.Default.MemoriesReply);
        listed.Memories!.Memories.Should().ContainSingle(m => m.Key == "colour" && m.Summary == "Likes green.");

        await CallAsync("memories.forget", new ForgetMemoryCall("owner", "colour"), NativeJsonContext.Default.ForgetMemoryCall);
        Read(await CallAsync("memories.list", new MemoriesCall("owner"), NativeJsonContext.Default.MemoriesCall), NativeJsonContext.Default.MemoriesReply)
            .Memories!.Memories.Should().BeEmpty();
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
    public async Task AConversation_NamesTheInstallsIdAsItsHome_RefusesATurnOnceItMovedAway_AndTakesItBackWhenMovedHere_EvenOneItHoldsNothingOf()
    {
        await TurnAsync("c1", "m1", "turn on the flashlight", "Done.");
        var store = _services.GetRequiredService<IConversationStore>();
        var key = Conversations.ConversationKeys.Of("owner", "c1");
        (await store.GetHomeAsync(Plugin, key)).Should().Be(PhoneHome);

        await store.MoveAsync(Plugin, key, "server");
        var hash = Read(
            await CallAsync("profiles.register", new RegisterProfileCall(Plugin, Profile()), NativeJsonContext.Default.RegisterProfileCall),
            NativeJsonContext.Default.RegisterProfileReply).Hash!;
        var request = new TurnRequest
        {
            MessageId = "m2", ProfileHash = hash, ConversationId = "c1", Person = new TurnPerson { Subject = "owner" }, Prompt = "again",
        };
        var refused = Read(
            await CallAsync("turns.start", new StartTurnCall(Plugin, request), NativeJsonContext.Default.StartTurnCall),
            NativeJsonContext.Default.StartTurnReply);
        refused.Error!.Error.Should().Be(HarnessErrors.ConversationElsewhere);
        refused.Error.Home.Should().Be("server");

        var moved = Read(
            await CallAsync("conversations.move", new MoveCall(Plugin, "owner", "c1"), NativeJsonContext.Default.MoveCall),
            NativeJsonContext.Default.MoveReply);
        moved.Error.Should().BeNull();
        moved.Conversation!.Home.Should().Be(PhoneHome);
        await TurnAsync("c1", "m3", "and again", "Yes.");

        // One the install holds nothing of (the server's turns never reached it) is taken here all the same.
        Read(await CallAsync("conversations.move", new MoveCall(Plugin, "owner", "nope"), NativeJsonContext.Default.MoveCall), NativeJsonContext.Default.MoveReply)
            .Conversation!.Home.Should().Be(PhoneHome);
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
        listed[0].Home.Should().Be(PhoneHome);
        listed[0].Title.Should().Be("turn on the flashlight");
        listed[1].Hidden.Should().BeTrue();

        var blank = Read(
            await CallAsync("conversations.list", new ListConversationsCall(Plugin, ""), NativeJsonContext.Default.ListConversationsCall),
            NativeJsonContext.Default.ListConversationsReply);
        blank.Error!.Error.Should().Be(HarnessErrors.BadRequest);
    }

    [Fact]
    public async Task AConversation_IsReadAsItsHistory_WithItsHome_AndAnUnknownOne_IsEmpty()
    {
        await TurnAsync("c1", "m1", "turn on the flashlight", "Done.");

        var read = Read(
            await CallAsync("conversations.read", new ReadConversationCall(Plugin, "owner", "c1"), NativeJsonContext.Default.ReadConversationCall),
            NativeJsonContext.Default.ReadConversationReply);
        read.Error.Should().BeNull();
        read.Conversation!.Id.Should().Be("c1");
        read.Conversation.Home.Should().Be(PhoneHome);
        read.Conversation.Entries.Should().ContainSingle().Which.Turn!.Prompt.Should().Be("turn on the flashlight");
        read.Conversation.Entries.Should().ContainSingle().Which.Turn!.Writer.Should().Be(PhoneHome);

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
    public async Task TheSyncCalls_ReadTheStoresAfterACursor_AndWritingWhatIsHeldAddsNothing()
    {
        await TurnAsync("c1", "m1", "turn on the flashlight", "Done.");
        await CallAsync("memories.write", new WriteMemoryCall(Plugin, "owner", "colour", new MemoryWrite { Summary = "Likes green." }), NativeJsonContext.Default.WriteMemoryCall);
        var pull = new SyncPullCall(Plugin, "owner", 0, 100);

        var conversations = Read(await CallAsync("sync.conversations.pull", pull, NativeJsonContext.Default.SyncPullCall), NativeJsonContext.Default.SyncConversationsReply);
        var memory = Read(await CallAsync("sync.memory.pull", pull, NativeJsonContext.Default.SyncPullCall), NativeJsonContext.Default.SyncKeyedReply);
        var profile = Read(await CallAsync("sync.profile.pull", pull, NativeJsonContext.Default.SyncPullCall), NativeJsonContext.Default.SyncKeyedReply);
        var approvals = Read(await CallAsync("sync.approvals.pull", pull, NativeJsonContext.Default.SyncPullCall), NativeJsonContext.Default.SyncApprovalsReply);

        conversations.Page!.Entries.Select(e => e.Kind).Should().Contain(["moved", "turn"]);
        conversations.Page.Entries.Should().OnlyContain(e => e.Conversation == "c1");
        memory.Page!.Entries.Should().ContainSingle().Which.Key.Should().Be("colour");
        profile.Page!.Entries.Should().BeEmpty();
        approvals.Page!.Entries.Should().BeEmpty();

        var pushed = Read(
            await CallAsync("sync.conversations.push", new SyncPushConversationsCall(Plugin, "owner",
                new ConversationSyncPush { Entries = conversations.Page.Entries, Attachments = conversations.Page.Attachments }), NativeJsonContext.Default.SyncPushConversationsCall),
            NativeJsonContext.Default.SyncWriteReply);
        pushed.Result!.Added.Should().Be(0);
        pushed.Result.Held.Should().Be(conversations.Page.Entries.Count);
        Read(
            await CallAsync("sync.memory.push", new SyncPushKeyedCall(Plugin, "owner", new KeyedSyncPush { Entries = memory.Page.Entries }), NativeJsonContext.Default.SyncPushKeyedCall),
            NativeJsonContext.Default.SyncWriteReply).Result!.Held.Should().Be(1);

        Read(await CallAsync("sync.memory.pull", pull with { After = -1 }, NativeJsonContext.Default.SyncPullCall), NativeJsonContext.Default.SyncKeyedReply)
            .Error!.Error.Should().Be(HarnessErrors.BadRequest);
    }

    private sealed class ScriptedEngine : ILiteRtLmEngine
    {
        public Queue<LiteRtLmChunk[]> Answers { get; } = new();

        public List<LiteRtLmConversation> Opens { get; } = [];

        public List<LiteRtLmMessage> Sent { get; } = [];

        public ImageInput Pictures => ImageInput.None;

        public Task OpenAsync(LiteRtLmConversation conversation, CancellationToken cancellationToken)
        {
            Opens.Add(conversation);
            return Task.CompletedTask;
        }

        public async IAsyncEnumerable<LiteRtLmChunk> SendAsync(
            LiteRtLmMessage message, int? maxTokens, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Sent.Add(message);
            await Task.Yield();
            foreach (var chunk in Answers.Dequeue())
                yield return chunk;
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
