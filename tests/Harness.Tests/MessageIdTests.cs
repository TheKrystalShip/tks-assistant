using System.Net.Http.Json;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

using TheKrystalShip.Harness.Conversations;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// A turn's history names the message id its plugin's request started it with. A turn no request started, or one
/// written before ids were recorded, carries none, and none is written onto the wire for it.
/// </summary>
public class MessageIdTests
{
    private const string Plugin = "kgsm";
    private const string Una = "user-1";

    private static readonly AgentContractsJsonContext Json = AgentContractsJsonContext.Default;

    [Fact]
    public async Task A_turn_carries_the_message_id_it_started_with()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Say("Hello."));
        await using (var stream = await fx.OpenTurnAsync(hash, messageId: "msg-first"))
            await stream.ReadToEndAsync();

        using var client = fx.Client();
        var history = await client.GetFromJsonAsync(HarnessRoutes.Conversation(Una, "c1"), Json.ConversationHistory);
        history!.Entries.Should().ContainSingle().Which.Turn!.MessageId.Should().Be("msg-first");
    }

    [Fact]
    public async Task A_message_id_opens_one_turn_for_each_person()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Say("For one."));
        await using (var first = await fx.OpenTurnAsync(hash, messageId: "same"))
            await first.ReadToEndAsync();
        fx.Scheduler.Enqueue(Steps.Say("For two."));
        await using (var second = await fx.OpenTurnAsync(
            hash, messageId: "same", shape: r => r.Person = new TurnPerson { Subject = "user-2", DisplayName = "Dos" }))
            await second.ReadToEndAsync();

        using var client = fx.Client();
        var one = await client.GetFromJsonAsync(HarnessRoutes.Conversation(Una, "c1"), Json.ConversationHistory);
        var two = await client.GetFromJsonAsync(HarnessRoutes.Conversation("user-2", "c1"), Json.ConversationHistory);
        one!.Entries.Should().ContainSingle().Which.Turn!.Final.Should().Be("For one.");
        two!.Entries.Should().ContainSingle().Which.Turn!.Final.Should().Be("For two.");
        two.Entries.Single().Turn!.MessageId.Should().Be("same");
    }

    [Fact]
    public async Task A_turn_written_without_a_message_id_has_none_in_its_history_and_none_on_the_wire()
    {
        await using var fx = new HarnessFixture();
        await fx.Services.GetRequiredService<IConversationStore>().AppendTurnAsync(Plugin, new ConversationTurnRecord
        {
            ConversationId = ConversationKeys.Of(Una, "c1"),
            StartedAt = DateTimeOffset.UnixEpoch,
            CompletedAt = DateTimeOffset.UnixEpoch,
            UserPrompt = "made from a form",
            SystemPromptHash = "image-form",
            Tools = [],
            Iterations = 0,
            Outcome = TurnOutcome.Ok,
            Think = false,
        });

        using var client = fx.Client();
        var raw = await client.GetStringAsync(HarnessRoutes.Conversation(Una, "c1"));
        raw.Should().NotContain("messageId");
        var history = await client.GetFromJsonAsync(HarnessRoutes.Conversation(Una, "c1"), Json.ConversationHistory);
        history!.Entries.Should().ContainSingle().Which.Turn!.MessageId.Should().BeNull();
    }
}
