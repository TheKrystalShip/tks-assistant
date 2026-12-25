using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// A window that holds the opening and one skill, as a phone's does: a skill gives way when the reply would have no room, and
/// one that gave way is loaded whole when it is asked for again.
/// </summary>
public class SkillsGiveWayTests
{
    private const string Secretary = "Look in the calendar before you answer.";
    private const string System = "One call does what the person asked of the phone.";

    // What the window has beside the opening, in tokens: a skill takes 2,000 and its tools' list some more.
    private const int Room = 3_600;

    private sealed class SetWindow : ILlmContextWindow
    {
        public int Current { get; set; } = 1_000_000;

        public Task<int> GetAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);
    }

    private static ProfileTool Deferred(string name, string toolClass) => new()
    {
        Name = name,
        Description = $"The {name} tool.",
        Parameters = global::System.Text.Json.JsonDocument.Parse("""{"type":"object","properties":{"name":{"type":"string"}},"required":["name"]}""").RootElement.Clone(),
        Class = toolClass,
        Deferred = true,
        ResultLimit = 12_000,
    };

    private static ProfileSkill Skill(string name, string body, params string[] tools) => new()
    {
        Name = name,
        Description = $"What {name} is for.",
        Body = body + "\n" + string.Concat(Enumerable.Repeat($"A step of {name}, written out at some length.\n", 6_000 / 45)),
        AllowedTools = tools,
    };

    private static async Task<(HarnessFixture Harness, string Hash, int Most)> PhoneAsync(string share = "0", string tail = "0.9", string description = "Reads the calendar.")
    {
        var window = new SetWindow();
        var fx = new HarnessFixture(
            new Dictionary<string, string?>
            {
                ["Llm:Tools:DeclareDeferredShare"] = share,
                // The turns before stay as they were said unless a test wants them folded into a summary.
                ["Llm:Context:TailFraction"] = tail,
            },
            configure: b => b.Services.Replace(ServiceDescriptor.Singleton<ILlmContextWindow>(window)));
        var hash = await fx.RegisterAsync(Profiles.Kgsm(
            Profiles.Tool("get_status"),
            Deferred("list_month", ToolClasses.Read) with { Description = description }, Deferred("move_event", ToolClasses.Write), Deferred("set_flashlight", ToolClasses.Write)) with
        {
            Skills = [Skill("secretary", Secretary, "list_month", "move_event"), Skill("system", System, "set_flashlight")],
        });
        var opening = (await fx.Services.GetRequiredService<ContextBreakdowns>().ReadAsync("kgsm", "user-1", "empty", default)).Value!.Tokens!.Value;
        window.Current = (int)((opening + Room) / 0.95);
        fx.Scheduler.Window = window.Current;
        return (fx, hash, window.Current - (int)(window.Current * 0.05));
    }

    private static (string, string) Load(string skill) => ("skill", $$"""{"name":"{{skill}}"}""");

    private static (string, string) Bridge(string tool, string name) =>
        ("tool_call", global::System.Text.Json.JsonSerializer.Serialize(
            new Dictionary<string, string> { ["name"] = tool, ["arguments"] = $$"""{"name":"{{name}}"}""" }, BridgeTestJson.Default.DictionaryStringString));

    // Speaks a turn and answers the calls that reach the host with these texts, in order.
    private static async Task<List<Frame>> SpeakAsync(HarnessFixture fx, string hash, string message, params string[] results)
    {
        await using var stream = await fx.OpenTurnAsync(hash, messageId: message, prompt: message);
        var all = new List<Frame>();
        foreach (var text in results)
        {
            var (called, before) = await stream.UntilAsync(FrameTypes.ToolCalled);
            all.AddRange([.. before, called]);
            (await fx.PostResultAsync(all.First(f => f.Type == "turn.admitted").Str("turnId")!, called.Str("callId")!, new ToolResultPost { Text = text }))
                .EnsureSuccessStatusCode();
        }

        all.AddRange(await stream.ReadToEndAsync());
        return all;
    }

    private static List<string> Read(IReadOnlyList<LlmMessage> messages) => [.. messages.Where(m => m.Role == LlmRole.Tool).Select(m => m.Content)];

    private static void ShouldAllFit(HarnessFixture fx, int most) => fx.Scheduler.Requests.Should().AllSatisfy(r =>
        (r.Messages.Select(FakeTokenCounter.OfMessage).Sum() + r.Tools!.Sum(FakeTokenCounter.OfTool)).Should().BeLessThanOrEqualTo(most));

    [Fact]
    public async Task Two_skills_in_one_turn_leave_room_for_the_month_the_person_asked_for()
    {
        var (fx, hash, most) = await PhoneAsync();
        await using var harness = fx;
        fx.Scheduler.Enqueue(
            Steps.Call(Load("secretary")), Steps.Call(Load("system")), Steps.Call(Bridge("list_month", "December")), Steps.Say("A full month."));
        var month = string.Concat(Enumerable.Range(1, 31).Select(d => $"- {d} December 2026, 10:00: Appointment number {d}, Carrer Major 3, Girona\n"));

        var frames = await SpeakAsync(fx, hash, "What's on my calendar for this month?", month);

        frames.Should().NotContain(f => f.Type == FrameTypes.TurnError);
        ShouldAllFit(fx, most);
        var requests = fx.Scheduler.Requests.ToArray();
        requests.Should().HaveCount(4);
        Read(requests[1].Messages).Single().Should().Contain(Secretary);
        Read(requests[2].Messages)[0].Should().Be("[Skill 'secretary' is no longer loaded; if you need its instructions again, load it with skill, name \"secretary\"]");
        Read(requests[2].Messages)[1].Should().Contain(System).And.EndWith("</skill_tools>", "a skill is read whole");
        Read(requests[3].Messages)[2].Should().Be(month);
    }

    // What Gemma 4 E2B does on a phone: it loads the skill again, reads its tools in the answer and calls one of them.
    [Fact]
    public async Task A_skill_loaded_twice_stays_by_its_tools_and_then_makes_room_for_the_month()
    {
        var (fx, hash, most) = await PhoneAsync(description: new string('d', 2_400));
        await using var harness = fx;
        fx.Scheduler.Enqueue(
            Steps.Call(Load("secretary")), Steps.Call(Load("secretary")), Steps.Call(Load("secretary")),
            Steps.Call(Bridge("secretary:list_month", "December")), Steps.Say("One dentist."));
        var month = string.Concat(Enumerable.Repeat("- Monday 14 December 2026, 10:00: Dentist, Carrer Major 3, Girona\n", 100));

        await SpeakAsync(fx, hash, "What's on my calendar for this month?", month);

        ShouldAllFit(fx, most);
        var requests = fx.Scheduler.Requests.ToArray();
        Read(requests[1].Messages).Single().Should().Contain(Secretary).And.Contain("<tool name=\"list_month\">");
        Read(requests[2].Messages)[0].Should().Be("[Skill 'secretary' is loaded again below]");
        Read(requests[2].Messages)[1].Should().StartWith("Skill 'secretary' is loaded: act on the request with its tools.")
            .And.Contain("<tool name=\"list_month\">").And.EndWith("</skill_tools>");
        Read(requests[3].Messages)[^1].Should().Be(Read(requests[2].Messages)[1], "it is answered with what stands of it");
        Read(requests[4].Messages)[^1].Should().Be(month);
    }

    // Asked for over and over it brings nothing new, and the turn ends on an answer.
    [Fact]
    public async Task A_skill_loaded_in_circles_is_not_loaded_for_ever()
    {
        var (fx, hash, _) = await PhoneAsync(description: new string('d', 2_400));
        await using var harness = fx;
        fx.Scheduler.Enqueue([.. Enumerable.Range(0, 30).Select(_ => Steps.Call(Load("secretary")))]);

        var end = (await SpeakAsync(fx, hash, "What's on my calendar for this month?"))[^1];

        fx.Scheduler.Requests.Take(10).Should().Contain(r => r.Options!.ToolChoice == "none", "the model is asked to answer from what it has");
        end.Type.Should().Be(FrameTypes.TurnFinal);
        end.Str("text").Should().NotBeNullOrWhiteSpace("the person reads why it stopped");
        fx.Scheduler.Refused.Should().Be(0);
    }

    [Fact]
    public async Task A_skill_of_an_earlier_turn_gives_way_and_a_third_question_loads_it_whole()
    {
        var (fx, hash, most) = await PhoneAsync();
        await using var harness = fx;
        fx.Scheduler.Enqueue(
            Steps.Call(Load("system")), Steps.Call(Bridge("set_flashlight", "on")), Steps.Say("It is on."),
            Steps.Call(Load("secretary")), Steps.Call(Bridge("list_month", "December")), Steps.Say("One dentist."),
            Steps.Call(Load("system")), Steps.Call(Bridge("set_flashlight", "off")), Steps.Say("It is off."));

        await SpeakAsync(fx, hash, "Turn on the flashlight", "on");
        await SpeakAsync(fx, hash, "What's on my calendar this month?", "Dentist, 14 December");
        var third = await SpeakAsync(fx, hash, "Turn it off again", "off");

        ShouldAllFit(fx, most);
        third.Should().Contain(f => f.Type == "tool.success" && f.Str("tool") == "set_flashlight");
        var requests = fx.Scheduler.Requests.ToArray();
        Read(requests[4].Messages)[0].Should().StartWith("[Skill 'system' is no longer loaded;");
        Read(requests[4].Messages)[^1].Should().Contain(Secretary);
        Read(requests[7].Messages)[^1].Should().Contain(System).And.Contain("set_flashlight").And.EndWith("</skill_tools>");
        Read(requests[7].Messages).Should().Contain("Dentist, 14 December").And.NotContain(m => m.Contains(Secretary));
    }

    [Fact]
    public async Task A_skill_that_gave_way_in_the_turn_is_loaded_whole_again()
    {
        var (fx, hash, most) = await PhoneAsync();
        await using var harness = fx;
        fx.Scheduler.Enqueue(
            Steps.Call(Load("secretary")), Steps.Call(Load("system")), Steps.Call(Load("secretary")), Steps.Call(Load("secretary")), Steps.Say("Ready."));

        await SpeakAsync(fx, hash, "hello");

        ShouldAllFit(fx, most);
        var requests = fx.Scheduler.Requests.ToArray();
        Read(requests[3].Messages)[^1].Should().Contain(Secretary).And.Contain("list_month").And.EndWith("</skill_tools>");
        Read(requests[3].Messages)[1].Should().StartWith("[Skill 'system' is no longer loaded;");
        Read(requests[4].Messages)[^1].Should().StartWith("Skill 'secretary' is already loaded above", "it stands above now");
    }

    [Theory]
    [InlineData("0")]
    [InlineData("1")]
    public async Task A_change_of_a_skill_that_gave_way_waits_for_its_steps_and_a_reading_runs(string share)
    {
        var (fx, hash, most) = await PhoneAsync(share);
        await using var harness = fx;
        fx.Scheduler.Enqueue(
            Steps.Call(Load("secretary")), Steps.Say("Ready."),
            Steps.Call(Load("system")), Steps.Say("Ready too."),
            Steps.Call(Call("list_month", "December")), Steps.Call(Call("move_event", "Dentist")), Steps.Call(Call("move_event", "Dentist")), Steps.Say("Moved."));

        await SpeakAsync(fx, hash, "one");
        await SpeakAsync(fx, hash, "two");
        var frames = await SpeakAsync(fx, hash, "Move the dentist", "Dentist, 14 December", "moved");

        ShouldAllFit(fx, most);
        frames.Where(f => f.Type == FrameTypes.ToolCalled).Select(f => f.Str("tool")).Should().Equal("list_month", "move_event");
        var requests = fx.Scheduler.Requests.ToArray();
        Read(requests[5].Messages)[^1].Should().Be("Dentist, 14 December", "the room is for what was read");
        Read(requests[6].Messages)[^1].Should().Contain("Nothing was done yet: move_event").And.Contain(Secretary);

        (string, string) Call(string tool, string name) => share == "0" ? Bridge(tool, name) : (tool, $$"""{"name":"{{name}}"}""");
    }

    // A summary written while a turn runs takes the skills of the turns it folds with it.
    [Fact]
    public async Task A_skill_folded_into_a_summary_while_the_turn_runs_is_loaded_whole_again()
    {
        var (fx, hash, _) = await PhoneAsync(tail: "0.01");
        await using var harness = fx;
        fx.Scheduler.Enqueue(Steps.Call(Load("system")), Steps.Say("Ready."));
        await SpeakAsync(fx, hash, "one");
        fx.Scheduler.Enqueue(
            Steps.Call(Load("secretary")), Steps.Call(Load("system")), Steps.Say("Ready too."));
        fx.Scheduler.CompletionText = "## Objective\nThe phone was made ready.";

        await SpeakAsync(fx, hash, "two");

        var requests = fx.Scheduler.Requests.ToArray();
        requests[^1].Messages.Should().Contain(m => m.Content.Contains("The phone was made ready."));
        Read(requests[^1].Messages)[^1].Should().Contain(System).And.Contain("set_flashlight");
    }
}
