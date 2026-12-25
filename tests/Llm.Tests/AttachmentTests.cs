using System.Net;
using System.Text;

using FluentAssertions;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using NSubstitute;

using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Backends.LlamaCpp;
using TheKrystalShip.Llm.Context;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

using Xunit;

namespace TheKrystalShip.Llm.Tests;

/// <summary>
/// Files attached to a message: kept by the store under the person who sent them, tied to the
/// conversation a turn used them in, replayed to the model as the turn showed them, and counted against
/// the window at what the backend says an image costs.
/// </summary>
public sealed class AttachmentTests : IDisposable
{
    private const string Owner = "alice";
    private const string Conversation = "alice:c1";

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"kgsm-attachments-{Guid.NewGuid():N}.db");

    private SqliteConversationStore Open() =>
        new(Options.Create(new ConversationOptions { DatabasePath = _dbPath }));

    public void Dispose()
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            try { File.Delete(_dbPath + suffix); } catch { /* best-effort temp cleanup */ }
    }

    private static TurnAttachment Image(string id, string name = "shot.png") =>
        new() { Id = id, Kind = TurnAttachment.Image, Name = name, MimeType = "image/png", Size = 3 };

    private static TurnAttachment Text(string id, string name = "server.properties", long size = 0) =>
        new() { Id = id, Kind = TurnAttachment.Text, Name = name, MimeType = "text/plain", Size = size };

    // ---- the store ----------------------------------------------------------------------------

    [Fact]
    public async Task AClaim_AnswersTheAttachmentsInTheOrderNamed_AndTiesThemToTheConversation()
    {
        var store = Open();
        await store.SaveAsync(TestTurns.Plugin, Owner, Image("a"), [1, 2, 3]);
        await store.SaveAsync(TestTurns.Plugin, Owner, Text("b"), Encoding.UTF8.GetBytes("port=1"));

        var claimed = await store.ClaimAsync(TestTurns.Plugin, Owner, Conversation, ["b", "a"], []);

        claimed!.Select(a => a.Attachment.Id).Should().Equal("b", "a");
        claimed!.Should().OnlyContain(a => a.ConversationId == Conversation);
        (await store.GetAsync(TestTurns.Plugin, "a"))!.ConversationId.Should().Be(Conversation);
        (await store.GetAsync(TestTurns.Plugin, "a"))!.Bytes.Should().Equal(1, 2, 3);
    }

    [Fact]
    public async Task AClaimAgain_InTheSameConversation_AnswersThemAgain()
    {
        var store = Open();
        await store.SaveAsync(TestTurns.Plugin, Owner, Image("a"), [1]);
        await store.ClaimAsync(TestTurns.Plugin, Owner, Conversation, ["a"], []);

        var again = await store.ClaimAsync(TestTurns.Plugin, Owner, Conversation, ["a"], []);

        again!.Single().Attachment.Id.Should().Be("a");
    }

    [Fact]
    public async Task AClaim_ByAnotherPerson_InAnotherConversation_OrOfAnUnknownId_TiesNothing()
    {
        var store = Open();
        await store.SaveAsync(TestTurns.Plugin, Owner, Image("a"), [1]);
        await store.SaveAsync(TestTurns.Plugin, Owner, Image("b"), [2]);
        await store.ClaimAsync(TestTurns.Plugin, Owner, "alice:other", ["b"], []);

        (await store.ClaimAsync(TestTurns.Plugin, "bob", "bob:c1", ["a"], [])).Should().BeNull();
        (await store.ClaimAsync(TestTurns.Plugin, Owner, Conversation, ["a", "b"], [])).Should().BeNull();
        (await store.ClaimAsync(TestTurns.Plugin, Owner, Conversation, ["a", "nope"], [])).Should().BeNull();
        (await store.GetAsync(TestTurns.Plugin, "a"))!.ConversationId.Should().BeNull();
    }

    [Fact]
    public async Task AClaim_OfWhatAConversationItIsMadeFromCarries_AnswersItStillTiedToItsHome()
    {
        var store = Open();
        await store.SaveAsync(TestTurns.Plugin, Owner, Image("a"), [1]);
        await store.ClaimAsync(TestTurns.Plugin, Owner, "alice:parent", ["a"], []);

        (await store.ClaimAsync(TestTurns.Plugin, Owner, Conversation, ["a"], [])).Should().BeNull();
        var claimed = await store.ClaimAsync(TestTurns.Plugin, Owner, Conversation, ["a"], ["alice:parent"]);

        claimed!.Single().ConversationId.Should().Be("alice:parent");
        (await store.GetAsync(TestTurns.Plugin, "a"))!.ConversationId.Should().Be("alice:parent");
        (await store.ClaimAsync(TestTurns.Plugin, "bob", "bob:c1", ["a"], ["alice:parent"])).Should().BeNull("the owner check stays");
    }

    [Fact]
    public async Task AnAttachment_IsAnotherPluginsToNobody()
    {
        var store = Open();
        await store.SaveAsync(TestTurns.Plugin, Owner, Image("a"), [1]);

        (await store.GetAsync("other", "a")).Should().BeNull();
    }

    [Fact]
    public async Task RemovingUnused_TakesOnlyUploadsNoTurnNamed_UploadedBeforeTheCutoff()
    {
        var store = Open();
        await store.SaveAsync(TestTurns.Plugin, Owner, Image("unused"), [1]);
        await store.SaveAsync(TestTurns.Plugin, Owner, Image("used"), [2]);
        await store.ClaimAsync(TestTurns.Plugin, Owner, Conversation, ["used"], []);

        (await store.RemoveUnusedAsync(DateTimeOffset.UtcNow.AddHours(-1))).Should().Be(0);
        (await store.RemoveUnusedAsync(DateTimeOffset.UtcNow.AddMinutes(1))).Should().Be(1);

        (await store.GetAsync(TestTurns.Plugin, "unused")).Should().BeNull();
        (await store.GetAsync(TestTurns.Plugin, "used")).Should().NotBeNull();
    }

    [Fact]
    public async Task ARecordedTurn_ReplaysItsFilesBeforeThePrompt_AndItsImagesBesideIt()
    {
        var store = Open();
        await store.SaveAsync(TestTurns.Plugin, Owner, Text("t", size: 6), Encoding.UTF8.GetBytes("port=1"));
        await store.SaveAsync(TestTurns.Plugin, Owner, Image("i"), [9, 9]);
        await store.AppendTurnAsync(TestTurns.Plugin, TestTurns.Turn(Conversation, "what is wrong?", "it is fine") with
        {
            Attachments = [Text("t", size: 6), Image("i")],
        });

        var context = await Open().GetModelContextAsync(TestTurns.Plugin, Conversation);

        var user = context.Single(m => m.Role == LlmRole.User);
        user.Content.Should().Be("Attached file `server.properties`:\n```\nport=1\n```\n\nwhat is wrong?");
        user.Images!.Single().Bytes.Should().Equal(9, 9);
        user.Images!.Single().Name.Should().Be("shot.png");
    }

    [Fact]
    public async Task AReplayedImage_IsReadWhenTheRequestIsWritten_NotWhenTheContextIsBuilt()
    {
        var store = Open();
        await store.SaveAsync(TestTurns.Plugin, Owner, Image("i"), [9, 9]);
        await store.AppendTurnAsync(TestTurns.Plugin, TestTurns.Turn(Conversation, "look", "ok") with { Attachments = [Image("i")] });
        var image = (await store.GetModelContextAsync(TestTurns.Plugin, Conversation)).Single(m => m.Role == LlmRole.User).Images!.Single();

        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_dbPath};Pooling=False"))
        {
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "UPDATE attachments SET bytes = x'0707' WHERE id = 'i';";
            cmd.ExecuteNonQuery();
        }

        image.Bytes.Should().Equal(7, 7);
    }

    [Fact]
    public void TheMessage_ReadsTheTextFilesItQuotes_AndNoImage()
    {
        var reads = 0;
        var picture = new StoredAttachment(Image("i"), Owner, Conversation, () => { reads++; return [1]; });

        var message = AttachmentMessage.User("what is this?", [picture]);

        reads.Should().Be(0);
        message.Images!.Single().Bytes.Should().Equal(1);
        reads.Should().Be(1);
    }

    [Fact]
    public async Task ARecordedTurn_WhoseAttachmentIsGone_NamesIt()
    {
        var store = Open();
        await store.AppendTurnAsync(TestTurns.Plugin, TestTurns.Turn(Conversation, "look", "ok") with
        {
            Attachments = [Image("gone", "photo.jpg")],
        });

        var user = (await store.GetModelContextAsync(TestTurns.Plugin, Conversation)).Single(m => m.Role == LlmRole.User);

        user.Images.Should().BeNull();
        user.Content.Should().Be(AttachmentMessage.Lost("photo.jpg") + "\n\nlook");
    }

    // ---- the message ----------------------------------------------------------------------------

    [Fact]
    public void AFile_HoldingBackticks_IsFencedLongerThanAnyRunOfThem()
    {
        var file = new StoredAttachment(Text("t"), Owner, Conversation, Encoding.UTF8.GetBytes("a ```` b"));

        var message = AttachmentMessage.User("q", [file]);

        message.Content.Should().Be("Attached file `server.properties`:\n`````\na ```` b\n`````\n\nq");
    }

    // ---- the fitter -----------------------------------------------------------------------------

    private static ContextFitter Fitter(int window, ImageInput images, ContextOptions? options = null) => new(
        new FixedWindow(window), new FixedImages(images),
        new TokenCalibration(Options.Create(new ContextOptions())), new TheKrystalShip.Llm.Backends.NoTokenCounter(), new TestConversationStore(),
        Substitute.For<IConversationCompactor>(), Options.Create(options ?? new ContextOptions()),
        NullLogger<ContextFitter>.Instance);

    private static ContextFitRequest Request(List<LlmMessage> messages, int turnStart) => new()
    {
        Plugin = TestTurns.Plugin,
        ConversationId = Conversation,
        Family = "f",
        Messages = messages,
        TurnStart = turnStart,
        AllowSummary = false,
    };

    private static LlmImage Png(string name) => new("image/png", [1], name);

    [Fact]
    public async Task AnImage_CountsWhatTheBackendSaysOneCosts()
    {
        var messages = new List<LlmMessage> { LlmMessage.System("s"), LlmMessage.User("look", [Png("a.png")]) };

        var fit = await Fitter(100_000, new ImageInput(true, 1800)).FitAsync(Request(messages, 1));

        fit.EstimatedTokens.Should().BeGreaterThan(1800).And.BeLessThan(1900);
    }

    [Fact]
    public async Task OverBudget_TheHistorysImagesAreHiddenOldestFirst_AndTheTurnsOwnStay()
    {
        var messages = new List<LlmMessage>
        {
            LlmMessage.System("s"),
            LlmMessage.User("first", [Png("old.png")]),
            LlmMessage.Assistant("seen"),
            LlmMessage.User("second", [Png("newer.png")]),
            LlmMessage.Assistant("seen too"),
            LlmMessage.User("now", [Png("now.png")]),
        };

        // Room for two images and the words: the oldest gives way.
        await Fitter(4_800, new ImageInput(true, 1800), new ContextOptions { ClearToFraction = 1 }).FitAsync(Request(messages, 5));

        messages[1].Images.Should().BeNull();
        messages[1].Content.Should().Be(AttachmentMessage.Hidden("old.png") + "\n\nfirst");
        messages[3].Images.Should().ContainSingle();
        messages[5].Images.Should().ContainSingle();
    }

    [Fact]
    public async Task PicturesPastTheRequestsBytes_GiveWayOldestFirst_WhateverTheTokens_AndTheTurnsOwnStay()
    {
        static LlmImage Sized(string name) => new("image/png", () => [1], name, Size: 10);
        var messages = new List<LlmMessage>
        {
            LlmMessage.System("s"),
            LlmMessage.User("first", [Sized("a.png"), Sized("b.png")]),
            LlmMessage.Assistant("seen"),
            LlmMessage.User("second", [Sized("c.png")]),
            LlmMessage.Assistant("seen too"),
            LlmMessage.User("now", [Sized("d.png"), Sized("e.png")]),
        };

        // A window with room for every one, and pictures of 50 bytes against 30: the first message's go.
        await Fitter(1_000_000, new ImageInput(true, 1800), new ContextOptions { MaxImageBytes = 30 })
            .FitAsync(Request(messages, 5));

        messages[1].Images.Should().BeNull();
        messages[1].Content.Should().Be(AttachmentMessage.Hidden("a.png") + "\n\n" + AttachmentMessage.Hidden("b.png") + "\n\nfirst");
        messages[3].Images.Should().ContainSingle();
        messages[5].Images.Should().HaveCount(2);
    }

    [Fact]
    public async Task AModelThatReadsNoImages_IsSentNone()
    {
        var messages = new List<LlmMessage> { LlmMessage.System("s"), LlmMessage.User("look", [Png("a.png")]) };

        await Fitter(100_000, ImageInput.None).FitAsync(Request(messages, 1));

        messages[1].Images.Should().BeNull();
        messages[1].Content.Should().StartWith(AttachmentMessage.Hidden("a.png"));
    }

    // ---- what an image costs the server --------------------------------------------------------

    private sealed class Server : HttpMessageHandler
    {
        public bool Vision { get; set; } = true;
        public int Alone { get; set; } = 12;
        public int WithImage { get; set; } = 1_840;
        public bool Fail { get; set; }
        public int Completions { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath == "/props")
                return Json($$$"""{"total_slots":2,"default_generation_settings":{"n_ctx":43008},"modalities":{"vision":{{{(Vision ? "true" : "false")}}}}}""");

            Completions++;
            if (Fail)
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            var body = await request.Content!.ReadAsStringAsync(ct);
            return Json($$$"""{"usage":{"prompt_tokens":{{{(body.Contains("image_url") ? WithImage : Alone)}}}}}""");
        }

        private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };
    }

    private static (LlamaCppContextWindow, LlamaCppImageInput) Backend(Server server)
    {
        var options = Options.Create(new LlmBackendOptions { Endpoint = "http://model.test:8081", ContextWindow = 32_768 });
        var window = new LlamaCppContextWindow(
            options, Options.Create(new LlamaCppOptions()), NullLogger<LlamaCppContextWindow>.Instance, server, TimeProvider.System);
        return (window, new LlamaCppImageInput(
            window, options, Options.Create(new LlamaCppOptions()), NullLogger<LlamaCppImageInput>.Instance, server));
    }

    [Fact]
    public async Task AnImagesCost_IsWhatTheServerCountedForOne()
    {
        var (window, images) = Backend(new Server());
        using (window)
        using (images)
            (await images.GetAsync()).Should().Be(new ImageInput(true, 1_828));
    }

    [Fact]
    public async Task TheCost_IsMeasuredOnceUntilTheServerRestarts()
    {
        var server = new Server();
        var (window, images) = Backend(server);
        using (window)
        using (images)
        {
            await images.GetAsync();
            await images.GetAsync();

            server.Completions.Should().Be(2);
        }
    }

    [Fact]
    public async Task AServerWithoutVision_TakesNoImages_AndIsNotAsked()
    {
        var server = new Server { Vision = false };
        var (window, images) = Backend(server);
        using (window)
        using (images)
        {
            (await images.GetAsync()).Should().Be(ImageInput.None);
            server.Completions.Should().Be(0);
        }
    }

    [Fact]
    public async Task ACostThatCannotBeMeasured_RefusesImages_AndIsTriedAgain()
    {
        var server = new Server { Fail = true };
        var (window, images) = Backend(server);
        using (window)
        using (images)
        {
            (await images.GetAsync()).Should().Be(ImageInput.None);

            server.Fail = false;
            (await images.GetAsync()).Accepted.Should().BeTrue();
        }
    }
}
