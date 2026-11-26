using System.Net;
using System.Net.Http.Json;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// A turn has one writer, the harness that started it. Another harness continues the conversation's last turn with a
/// continuation turn of its own, which reads that turn as it stands and writes nothing into it; a prompt on the same
/// conversation runs after it the same way, and a tool that does not answer on an interrupting profile ends its turn.
/// </summary>
public class ContinueTests
{
    private const string ServerPerson = "user-1";
    private const string PhonePerson = "phone-person";
    private const string Phone = "phone-test";
    private const string Plugin = "kgsm";
    private const string Call = """{"name":"terraria-1"}""";
    private const string Second = """{"name":"terraria-2"}""";

    private static readonly IReadOnlyDictionary<string, string?> QuickGrace =
        new Dictionary<string, string?> { ["Harness:DisconnectGrace"] = "00:00:00.3" };

    private static readonly IReadOnlyDictionary<string, string?> OnAPhone =
        new Dictionary<string, string?> { ["Harness:Home"] = Phone };

    private static readonly IReadOnlyDictionary<string, string?> QuickToolTimeout =
        new Dictionary<string, string?> { ["Harness:DefaultToolTimeout"] = "00:00:00.3" };

    private static readonly AgentContractsJsonContext Json = AgentContractsJsonContext.Default;

    private static readonly string CutNote = new ConversationOptions().CutCallNote;

    private static TurnPerson Person(string subject) => new() { Subject = subject, DisplayName = "P" };

    /// <summary>
    /// Opens a turn that calls a tool and goes away before the tool answers; returns once the harness has given the turn up,
    /// so the conversation holds a turn with its call and no end.
    /// </summary>
    private static async Task CutAsync(HarnessFixture fx, string hash, string person)
    {
        fx.Scheduler.Enqueue(Steps.Call(("get_status", Call)));
        await using (var stream = await fx.OpenTurnAsync(hash, "m1", "how is terraria", "c1", shape: r => r.Person = Person(person)))
            await stream.UntilAsync(FrameTypes.ToolCalled);
        await WhenNothingRunsAsync(fx, person);
    }

    private static async Task WhenNothingRunsAsync(HarnessFixture fx, string person)
    {
        using var client = fx.Client();
        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true)
        {
            var running = await client.GetFromJsonAsync(HarnessRoutes.PersonTurns(person), Json.RunningTurns, patience.Token);
            if (running!.Turns.Count == 0)
                return;
            await Task.Delay(20, patience.Token);
        }
    }

    private static async Task MoveAsync(HarnessFixture fx, string person)
    {
        using var client = fx.Client();
        (await client.PostAsync(HarnessRoutes.Move(person, "c1"), new StringContent("{}"))).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private static async Task<IReadOnlyList<string?>> OutcomesAsync(HarnessFixture fx, string person)
    {
        using var client = fx.Client();
        var history = await client.GetFromJsonAsync(HarnessRoutes.Conversation(person, "c1"), Json.ConversationHistory);
        return history!.Entries.Where(e => e.Kind == "turn").Select(e => e.Turn!.Outcome).ToList();
    }

    private static async Task<string> ReplayAsync(HarnessFixture fx, string person) =>
        System.Text.Json.JsonSerializer.Serialize(await fx.Services.GetRequiredService<IConversationStore>()
            .GetModelContextAsync(Plugin, SyncTests.KeyOf(person, "c1")));

    [Fact]
    public async Task A_continuation_on_another_harness_reads_the_unfinished_turn_and_writes_nothing_into_it()
    {
        await using var server = new HarnessFixture(QuickGrace);
        await using var phone = new HarnessFixture(OnAPhone);
        var serverHash = await server.RegisterAsync(Profiles.Kgsm());
        var phoneHash = await phone.RegisterAsync(Profiles.Kgsm());
        await CutAsync(server, serverHash, ServerPerson);
        await SyncTests.SyncAsync(server, ServerPerson, phone, PhonePerson);
        await MoveAsync(phone, PhonePerson);

        phone.Scheduler.Enqueue(Steps.Say("I do not know whether it ran."));
        await using var stream = await phone.OpenTurnAsync(
            phoneHash, "p1", "", "c1", shape: r =>
            {
                r.Continue = true;
                r.Person = Person(PhonePerson);
            });
        var frames = await stream.ReadToEndAsync();

        stream.Status.Should().Be(HttpStatusCode.OK);
        frames.Select(f => f.Type).Should().NotContain(FrameTypes.ToolCalled);
        frames.Last().Type.Should().Be(FrameTypes.TurnFinal);
        var sent = phone.Scheduler.Requests.Last().Messages;
        sent.Where(m => m.Role == LlmRole.User).Should().Contain(m => m.Content.Contains("how is terraria", StringComparison.Ordinal));
        sent.Single(m => m.Role == LlmRole.Tool).Content.Should().Contain("cut off before this call answered");

        // The server takes the continuation back, and its own turn is as it was: still unfinished, nothing ended.
        await SyncTests.SyncAsync(phone, PhonePerson, server, ServerPerson);
        (await OutcomesAsync(server, ServerPerson)).Should().Equal("unfinished", "ok");
        (await OutcomesAsync(phone, PhonePerson)).Should().Equal("unfinished", "ok");
        (await ReplayAsync(phone, PhonePerson)).Should().Be(await ReplayAsync(server, ServerPerson));
    }

    [Fact]
    public async Task A_prompt_on_a_conversation_whose_last_turn_another_harness_left_unfinished_writes_nothing_into_it()
    {
        await using var server = new HarnessFixture(QuickGrace);
        await using var phone = new HarnessFixture(OnAPhone);
        var serverHash = await server.RegisterAsync(Profiles.Kgsm());
        var phoneHash = await phone.RegisterAsync(Profiles.Kgsm());
        await CutAsync(server, serverHash, ServerPerson);
        await SyncTests.SyncAsync(server, ServerPerson, phone, PhonePerson);
        await MoveAsync(phone, PhonePerson);

        phone.Scheduler.Enqueue(Steps.Say("And now?"));
        await using (var stream = await phone.OpenTurnAsync(phoneHash, "p1", "and now?", "c1", shape: r => r.Person = Person(PhonePerson)))
            await stream.ReadToEndAsync();

        (await OutcomesAsync(phone, PhonePerson)).Should().Equal("unfinished", "ok");
        var sent = phone.Scheduler.Requests.Last().Messages;
        sent.Where(m => m.Role == LlmRole.User).Should().Contain(m => m.Content.Contains("how is terraria", StringComparison.Ordinal));
        sent.Single(m => m.Role == LlmRole.Tool).Content.Should().Contain("cut off before this call answered");
    }

    [Fact]
    public async Task A_continuation_of_a_conversation_whose_last_turn_ended_is_nothing_to_continue()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Say("Hello."));
        await using (var first = await fx.OpenTurnAsync(hash))
            await first.ReadToEndAsync();

        await using var stream = await fx.OpenTurnAsync(hash, messageId: "m2", prompt: "", shape: r => r.Continue = true);

        stream.Status.Should().Be(HttpStatusCode.Conflict);
        (await stream.Response.Content.ReadFromJsonAsync(Json.HarnessError))!.Error.Should().Be(HarnessErrors.NothingToContinue);
    }

    [Fact]
    public async Task A_continuation_carries_no_prompt_and_is_not_a_resume()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        await using var stream = await fx.OpenTurnAsync(hash, prompt: "again", shape: r => r.Continue = true);

        stream.Status.Should().Be(HttpStatusCode.BadRequest);
        (await stream.Response.Content.ReadFromJsonAsync(Json.HarnessError))!.Problems
            .Should().ContainSingle().Which.Should().Contain("continues a turn");
    }

    [Fact]
    public async Task A_continuation_does_not_run_a_call_that_has_a_result_and_shows_a_cut_call_as_cut()
    {
        await using var server = new HarnessFixture(QuickGrace);
        await using var phone = new HarnessFixture(OnAPhone);
        var serverHash = await server.RegisterAsync(Profiles.Kgsm());
        var phoneHash = await phone.RegisterAsync(Profiles.Kgsm());

        server.Scheduler.Enqueue(Steps.Call(("get_status", Call)));
        await using (var stream = await server.OpenTurnAsync(serverHash, "m1", "how is terraria", "c1", shape: r => r.Person = Person(ServerPerson)))
        {
            var (called, before) = await stream.UntilAsync(FrameTypes.ToolCalled);
            server.Scheduler.Enqueue(Steps.Call(("get_status", Second)));
            (await server.PostResultAsync(before.First().Str("turnId")!, called.Str("callId")!, new ToolResultPost { Text = "running" }))
                .StatusCode.Should().Be(HttpStatusCode.NoContent);
            await stream.UntilAsync(FrameTypes.ToolCalled);
        }
        await WhenNothingRunsAsync(server, ServerPerson);
        await SyncTests.SyncAsync(server, ServerPerson, phone, PhonePerson);
        await MoveAsync(phone, PhonePerson);

        phone.Scheduler.Enqueue(Steps.Say("Only the first ran."));
        await using var continued = await phone.OpenTurnAsync(
            phoneHash, "p1", "", "c1", shape: r =>
            {
                r.Continue = true;
                r.Person = Person(PhonePerson);
            });
        var frames = await continued.ReadToEndAsync();

        frames.Select(f => f.Type).Should().NotContain(FrameTypes.ToolCalled);
        frames.Last().Type.Should().Be(FrameTypes.TurnFinal);
        phone.Scheduler.Requests.Last().Messages.Where(m => m.Role == LlmRole.Tool).Select(m => m.Content)
            .Should().Equal("running", CutNote);
    }

    [Fact]
    public async Task A_tool_that_does_not_answer_on_an_interrupting_profile_ends_the_turn_as_interrupted_with_the_call_cut()
    {
        await using var fx = new HarnessFixture(QuickToolTimeout);
        var hash = await fx.RegisterAsync(Profiles.Kgsm() with { ToolTimeout = ToolTimeouts.Interrupt });
        fx.Scheduler.Enqueue(Steps.Call(("get_status", Call)));

        await using var stream = await fx.OpenTurnAsync(hash, "m1", "how is terraria", "c1");
        var frames = await stream.ReadToEndAsync();

        frames.Last().Type.Should().Be(FrameTypes.TurnError);
        frames.Last().Str("code").Should().Be("interrupted");
        fx.Scheduler.Requests.Should().ContainSingle("the model is not asked again without the call's answer");
        (await OutcomesAsync(fx, ServerPerson)).Should().Equal("interrupted");
        using var client = fx.Client();
        var history = await client.GetFromJsonAsync(HarnessRoutes.Conversation(ServerPerson, "c1"), Json.ConversationHistory);
        history!.Entries.Should().ContainSingle().Which.Turn!.Tools.Should().ContainSingle().Which.IsError.Should().BeTrue();
    }

    [Fact]
    public async Task A_continuation_picks_up_an_interrupted_turn_on_the_same_harness()
    {
        await using var fx = new HarnessFixture(QuickToolTimeout);
        var hash = await fx.RegisterAsync(Profiles.Kgsm() with { ToolTimeout = ToolTimeouts.Interrupt });
        fx.Scheduler.Enqueue(Steps.Call(("get_status", Call)));
        await using (var cut = await fx.OpenTurnAsync(hash, "m1", "how is terraria", "c1"))
            await cut.ReadToEndAsync();
        fx.Scheduler.Enqueue(Steps.Say("Still nothing from it."));

        await using var stream = await fx.OpenTurnAsync(hash, "m2", "", "c1", shape: r => r.Continue = true);
        var frames = await stream.ReadToEndAsync();

        stream.Status.Should().Be(HttpStatusCode.OK);
        frames.Last().Type.Should().Be(FrameTypes.TurnFinal);
        fx.Scheduler.Requests.Last().Messages.Where(m => m.Role == LlmRole.Tool).Select(m => m.Content).Should().Equal(CutNote);
        (await OutcomesAsync(fx, ServerPerson)).Should().Equal("interrupted", "ok");
    }

    [Fact]
    public async Task A_tool_that_does_not_answer_on_a_profile_that_does_not_interrupt_goes_on_with_an_error_result()
    {
        await using var fx = new HarnessFixture(QuickToolTimeout);
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Call(("get_status", Call)), Steps.Say("It did not answer."));

        await using var stream = await fx.OpenTurnAsync(hash, "m1", "how is terraria", "c1");
        var frames = await stream.ReadToEndAsync();

        frames.Last().Type.Should().Be(FrameTypes.TurnFinal);
        frames.Last().Str("text").Should().Be("It did not answer.");
        fx.Scheduler.Requests.Should().HaveCount(2);
        (await OutcomesAsync(fx, ServerPerson)).Should().Equal("ok");
    }

    [Fact]
    public async Task A_continuation_carries_the_message_id_of_its_own_request_beside_the_turn_it_picks_up()
    {
        await using var server = new HarnessFixture(QuickGrace);
        await using var phone = new HarnessFixture(OnAPhone);
        var serverHash = await server.RegisterAsync(Profiles.Kgsm());
        var phoneHash = await phone.RegisterAsync(Profiles.Kgsm());
        await CutAsync(server, serverHash, ServerPerson);
        await SyncTests.SyncAsync(server, ServerPerson, phone, PhonePerson);
        await MoveAsync(phone, PhonePerson);

        phone.Scheduler.Enqueue(Steps.Say("I do not know whether it ran."));
        await using (var stream = await phone.OpenTurnAsync(
            phoneHash, "p1", "", "c1", shape: r =>
            {
                r.Continue = true;
                r.Person = Person(PhonePerson);
            }))
            await stream.ReadToEndAsync();

        using var client = phone.Client();
        var history = await client.GetFromJsonAsync(HarnessRoutes.Conversation(PhonePerson, "c1"), Json.ConversationHistory);
        history!.Entries.Select(e => e.Turn!.MessageId).Should().Equal("m1", "p1");
        history.Entries[1].Turn!.Continues.Should().NotBeNull();
    }
}
