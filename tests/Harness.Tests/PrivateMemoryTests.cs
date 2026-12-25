using System.Net;
using System.Net.Http.Json;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Person;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// Private entries: kept only where the host seals them, found by their summary alone, and opened for a turn only by the
/// host's answer to <c>memory.open</c>.
/// </summary>
public class PrivateMemoryTests
{
    private const string Una = "user-1";

    private static readonly byte[] SealedText = [0x51, 0x02, 0x9f, 0x44, 0x10, 0x07];
    private static readonly byte[] SealedPicture = [0x51, 0x02, 0x01, 0x02, 0x03];

    // A harness whose host seals, as an app's is.
    private static HarnessFixture Sealing() => new(new Dictionary<string, string?> { ["Harness:PrivateMemory"] = "true" });

    private static async Task<HttpResponseMessage> PutAsync(HarnessFixture fx, string key, MemoryWrite write)
    {
        using var client = fx.Client("kgsm");
        return await client.PutAsJsonAsync(HarnessRoutes.Memory(Una, key), write, AgentContractsJsonContext.Default.MemoryWrite);
    }

    private static async Task<MemoryList> ListAsync(HarnessFixture fx)
    {
        using var client = fx.Client("kgsm");
        return (await client.GetFromJsonAsync(HarnessRoutes.Memories(Una), AgentContractsJsonContext.Default.MemoryList))!;
    }

    private static MemoryWrite PrivatePolicy() => new()
    {
        Summary = "Car insurance policy.",
        Private = true,
        SealedBody = SealedText,
        SealedFiles = [new MemorySealedFile { Name = "policy.png", MimeType = "image/png", Kind = "image", Bytes = SealedPicture }],
    };

    [Fact]
    public async Task A_harness_whose_host_seals_nothing_refuses_a_private_entry()
    {
        await using var fx = new HarnessFixture();

        var put = await PutAsync(fx, "policy", PrivatePolicy());

        put.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await put.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.HarnessError))!.Message.Should()
            .Contain("only where the person's device seals them");
        (await ListAsync(fx)).Memories.Should().BeEmpty();
    }

    [Fact]
    public async Task A_private_entry_keeps_its_summary_in_clear_and_its_text_and_files_as_sealed()
    {
        await using var fx = Sealing();

        var put = await PutAsync(fx, "policy", PrivatePolicy());

        put.StatusCode.Should().Be(HttpStatusCode.OK, await put.Content.ReadAsStringAsync());
        var entry = (await ListAsync(fx)).Memories.Single();
        entry.Private.Should().BeTrue();
        entry.Summary.Should().Be("Car insurance policy.");
        entry.Body.Should().BeEmpty();
        entry.Always.Should().BeFalse("a private entry is found by recall alone");
        entry.Read.Should().BeTrue("nothing waits on reading a sealed picture");
        var file = entry.Files.Should().ContainSingle().Subject;
        file.Kind.Should().Be("image");
        file.Name.Should().Be("policy.png");

        using var client = fx.Client();
        (await client.GetByteArrayAsync(HarnessRoutes.MemoryFile(Una, "policy", file.Id))).Should().Equal(SealedPicture);
        var harness = fx.Services.GetRequiredService<LocalHarness>();
        var sealedContent = (await harness.ReadSealedMemoryAsync("kgsm", Una, "policy", CancellationToken.None)).Value!;
        sealedContent.Body.Should().Equal(SealedText);
        sealedContent.Files.Should().ContainSingle(f => f.Id == file.Id).Which.Bytes.Should().Equal(SealedPicture);

        // A rewrite that gives nothing sealed keeps what is sealed.
        (await PutAsync(fx, "policy", new MemoryWrite { Summary = "Car insurance, renewed.", Private = true })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await harness.ReadSealedMemoryAsync("kgsm", Una, "policy", CancellationToken.None)).Value!.Body.Should().Equal(SealedText);
        (await ListAsync(fx)).Memories.Single().Files.Should().ContainSingle();
    }

    [Fact]
    public async Task A_private_write_takes_its_text_and_files_sealed_and_nothing_else()
    {
        await using var fx = Sealing();

        (await PutAsync(fx, "policy", new MemoryWrite { Summary = "Policy.", Private = true, Body = "in clear" }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await PutAsync(fx, "policy", new MemoryWrite { Summary = "Policy.", SealedBody = SealedText }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest, "sealed bytes belong to a private entry");
        var bad = await PutAsync(fx, "policy", new MemoryWrite
        {
            Summary = "Policy.", Private = true, SealedFiles = [new MemorySealedFile { Name = "x", MimeType = "image/png", Kind = "video", Bytes = [1] }],
        });
        bad.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await bad.Content.ReadAsStringAsync()).Should().Contain("kind is image, text or document");
        (await ListAsync(fx)).Memories.Should().BeEmpty();
    }

    [Fact]
    public async Task A_private_entry_stands_neither_in_the_block_nor_by_its_text_and_recall_lists_it_by_its_summary()
    {
        await using var fx = Sealing();
        await PutAsync(fx, "policy", PrivatePolicy());
        await PutAsync(fx, "home", new MemoryWrite { Summary = "Lives in Girona." });
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Call(("recall", """{"query":"insurance"}""")), Steps.Say("You keep it private."));

        await using var stream = await fx.OpenTurnAsync(hash);
        var frames = await stream.ReadToEndAsync();

        var block = fx.Scheduler.Requests.First().Messages[1].Content;
        block.Should().Contain("- Lives in Girona.").And.NotContain("insurance");
        frames.Single(f => f.Type == "tool.success").Str("text").Should()
            .Contain("- key policy: Car insurance policy. (private, opening it asks the person; saved ");
        frames.Should().NotContain(f => f.Type == FrameTypes.MemoryOpen, "a search opens nothing");
    }

    [Fact]
    public async Task Recall_of_a_private_key_asks_the_host_and_shows_what_it_opened_for_the_turn_alone()
    {
        await using var fx = Sealing();
        await PutAsync(fx, "policy", PrivatePolicy());
        var file = (await ListAsync(fx)).Memories.Single().Files.Single();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(
            Steps.Call(("recall", """{"query":"policy"}""")),
            Steps.Call(("recall", """{"query":"policy","offset":2}""")),
            Steps.Say("Policy 998877."));
        var harness = fx.Services.GetRequiredService<LocalHarness>();

        await using var stream = await fx.OpenTurnAsync(hash);
        var turnId = (await stream.NextAsync())!.Str("turnId")!;
        Frame? asked;
        while ((asked = await stream.NextAsync()) is not null && asked.Type != FrameTypes.MemoryOpen)
        {
        }

        asked!.Str("key").Should().Be("policy");
        asked.Str("summary").Should().Be("Car insurance policy.");
        harness.OpenMemory("kgsm", turnId, asked.Str("callId")!, new MemoryOpening
        {
            Body = "Insurer Mapfre\nPolicy 998877",
            Pictures = [new MemoryFileBytes { Id = file.Id, Bytes = [9, 9, 9] }],
        }).Should().BeNull();
        harness.OpenMemory("kgsm", turnId, asked.Str("callId")!, new MemoryOpening { Body = "again" })!.Error.Should().Be(HarnessErrors.CallClosed);
        var rest = await stream.ReadToEndAsync();

        rest.Should().NotContain(f => f.Type == FrameTypes.MemoryOpen, "the turn's later pages read what was opened");
        var results = rest.Where(f => f.Type == "tool.success").Select(f => f.Str("text")!).ToList();
        results[0].Should().StartWith("key policy: Car insurance policy. (private, opened by the person for this turn; saved ")
            .And.Contain("Insurer Mapfre\nPolicy 998877").And.Contain("Its picture is attached below for this turn.");
        RecallTool.OpenedPrivate(results[0]).Should().BeTrue();
        results[1].Should().Contain("Policy 998877").And.NotContain("Insurer Mapfre");
        fx.Scheduler.Requests.ElementAt(1).Messages.Last(m => m.Role == Llm.Models.LlmRole.User).Images.Should().ContainSingle()
            .Which.Bytes.Should().Equal(9, 9, 9);

        // What was opened is the turn's: the memory still holds it sealed.
        var entry = (await ListAsync(fx)).Memories.Single();
        entry.Body.Should().BeEmpty();
        (await harness.ReadSealedMemoryAsync("kgsm", Una, "policy", CancellationToken.None)).Value!.Body.Should().Equal(SealedText);
    }

    [Fact]
    public async Task A_private_entry_the_person_did_not_unlock_stays_closed_and_is_not_asked_again_in_the_turn()
    {
        await using var fx = Sealing();
        await PutAsync(fx, "policy", PrivatePolicy());
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(
            Steps.Call(("recall", """{"query":"policy"}""")),
            Steps.Call(("recall", """{"query":"policy"}""")),
            Steps.Say("It stays closed."));
        var harness = fx.Services.GetRequiredService<LocalHarness>();

        await using var stream = await fx.OpenTurnAsync(hash);
        var turnId = (await stream.NextAsync())!.Str("turnId")!;
        Frame? asked;
        while ((asked = await stream.NextAsync()) is not null && asked.Type != FrameTypes.MemoryOpen)
        {
        }

        harness.OpenMemory("kgsm", turnId, asked!.Str("callId")!, new MemoryOpening { Refused = "maybe" })!.Error.Should().Be(HarnessErrors.BadRequest);
        harness.OpenMemory("kgsm", turnId, "no-such-call", new MemoryOpening { Refused = MemoryOpenRefusals.Declined })!.Error
            .Should().Be(HarnessErrors.CallUnknown);
        harness.OpenMemory("kgsm", turnId, asked.Str("callId")!, new MemoryOpening { Refused = MemoryOpenRefusals.Declined }).Should().BeNull();
        var rest = await stream.ReadToEndAsync();

        rest.Should().NotContain(f => f.Type == FrameTypes.MemoryOpen);
        var results = rest.Where(f => f.Type == "tool.success").Select(f => f.Str("text")!).ToList();
        results.Should().HaveCount(2).And.AllSatisfy(r => r.Should()
            .StartWith("policy is a private entry, \"Car insurance policy.\", and stays closed: the person did not unlock it."));
    }

    [Fact]
    public async Task A_private_entry_nobody_is_there_to_unlock_stays_closed_and_says_so()
    {
        await using var fx = Sealing();
        await PutAsync(fx, "policy", PrivatePolicy());
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Call(("recall", """{"query":"policy"}""")), Steps.Say("Later."));
        var harness = fx.Services.GetRequiredService<LocalHarness>();

        await using var stream = await fx.OpenTurnAsync(hash);
        var turnId = (await stream.NextAsync())!.Str("turnId")!;
        Frame? asked;
        while ((asked = await stream.NextAsync()) is not null && asked.Type != FrameTypes.MemoryOpen)
        {
        }

        harness.OpenMemory("kgsm", turnId, asked!.Str("callId")!, new MemoryOpening { Refused = MemoryOpenRefusals.Away }).Should().BeNull();
        (await stream.ReadToEndAsync()).Single(f => f.Type == "tool.success").Str("text").Should()
            .Contain("stays closed: nobody is at the device to unlock it.");
    }

    [Fact]
    public async Task Making_an_entry_private_rewrites_the_results_that_showed_it_in_clear_and_writing_it_in_clear_opens_it()
    {
        await using var fx = Sealing();
        await PutAsync(fx, "pin", new MemoryWrite { Summary = "Bank card PIN.", Body = "PIN 4321", Always = false });
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Call(("recall", """{"query":"pin"}""")), Steps.Say("Noted."));
        await using (var stream = await fx.OpenTurnAsync(hash, prompt: "What is my PIN?"))
            await stream.ReadToEndAsync();

        (await PutAsync(fx, "pin", new MemoryWrite { Summary = "Bank card PIN.", Private = true, SealedBody = SealedText }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        using var client = fx.Client();
        var history = (await client.GetFromJsonAsync(HarnessRoutes.Conversation(Una, "c1"), AgentContractsJsonContext.Default.ConversationHistory))!;
        history.Entries.Single().Turn!.Tools.Single(t => t.Tool == "recall").Summary
            .Should().Be("A memory entry stood here; the person has since made it private.");
        fx.Scheduler.Requests.First().Messages[^1].Content.Should().Contain("PIN 4321", "it stood beside the message too");
        fx.Scheduler.Enqueue(Steps.Say("Welcome."));
        await using (var stream = await fx.OpenTurnAsync(hash, messageId: "m-2", prompt: "Thanks a lot."))
            await stream.ReadToEndAsync();
        string.Join("\n", fx.Scheduler.Requests.Last().Messages.Select(m => m.Content)).Should().NotContain("4321");
        (await ListAsync(fx)).Memories.Single().Private.Should().BeTrue();

        // Written in clear again, it is opened: its sealed text gives way to the text written.
        (await PutAsync(fx, "pin", new MemoryWrite { Summary = "Bank card PIN.", Body = "PIN 4321", Always = false }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        var opened = (await ListAsync(fx)).Memories.Single();
        opened.Private.Should().BeFalse();
        opened.Body.Should().Be("PIN 4321");
    }

    [Fact]
    public async Task Writing_a_private_entry_in_clear_without_files_leaves_none_of_its_sealed_ones()
    {
        await using var fx = Sealing();
        await PutAsync(fx, "policy", PrivatePolicy());

        (await PutAsync(fx, "policy", new MemoryWrite { Summary = "Car insurance policy.", Body = "Policy 998877" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var entry = (await ListAsync(fx)).Memories.Single();
        entry.Private.Should().BeFalse();
        entry.Files.Should().BeEmpty();
    }

    [Fact]
    public async Task A_private_entrys_pictures_are_not_read_and_forgetting_erases_its_sealed_bytes()
    {
        await using var fx = Sealing();
        await PutAsync(fx, "policy", PrivatePolicy());
        var file = (await ListAsync(fx)).Memories.Single().Files.Single();
        var harness = fx.Services.GetRequiredService<LocalHarness>();

        (await harness.ReadMemoryAsync("kgsm", Una, "policy", CancellationToken.None)).Refusal!.Error.Should().Be(HarnessErrors.BadRequest);

        using var client = fx.Client();
        (await client.DeleteAsync(HarnessRoutes.Memory(Una, "policy"))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.GetAsync(HarnessRoutes.MemoryFile(Una, "policy", file.Id))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await harness.ReadSealedMemoryAsync("kgsm", Una, "policy", CancellationToken.None)).Refusal!.Error.Should().Be(HarnessErrors.NotFound);
    }

    [Fact]
    public async Task The_memory_review_saves_nothing_from_a_private_entry_the_person_opened()
    {
        await using var fx = new HarnessFixture(new Dictionary<string, string?>
        {
            ["Harness:PrivateMemory"] = "true", ["Harness:MemoryReviewEvery"] = "1",
        });
        await PutAsync(fx, "policy", PrivatePolicy());
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(
            Steps.Call(("recall", """{"query":"policy"}""")),
            Steps.Say("Policy 998877."),
            Steps.Call(("remember", """{"text":"Insurance policy 998877.","quote":"Insurer Mapfre Policy 998877"}""")),
            Steps.Say("Nothing to save."));
        var harness = fx.Services.GetRequiredService<LocalHarness>();

        await using (var stream = await fx.OpenTurnAsync(hash))
        {
            var turnId = (await stream.NextAsync())!.Str("turnId")!;
            Frame? asked;
            while ((asked = await stream.NextAsync()) is not null && asked.Type != FrameTypes.MemoryOpen)
            {
            }

            harness.OpenMemory("kgsm", turnId, asked!.Str("callId")!, new MemoryOpening { Body = "Insurer Mapfre\nPolicy 998877" }).Should().BeNull();
            await stream.ReadToEndAsync();
        }

        await harness.ReviewsIdleAsync();
        fx.Scheduler.Requests.Last().Messages.Last(m => m.Role == Llm.Models.LlmRole.Tool).Content
            .Should().Contain("No message of the person and no tool result in this conversation holds");
        (await ListAsync(fx)).Memories.Should().ContainSingle(m => m.Key == "policy");
    }
}
