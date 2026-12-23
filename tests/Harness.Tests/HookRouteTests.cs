using System.Net;
using System.Net.Http.Json;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Hooks;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Hooks;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tests;

/// <summary>An agent's hooks as its operators manage them, and as its turns run them.</summary>
public sealed class HookRouteTests
{
    private static readonly AgentContractsJsonContext Json = AgentContractsJsonContext.Default;

    private static PluginProfile Agent() =>
        Profiles.Kgsm(Profiles.Tool("get_status"), Profiles.Tool("remove_server", ToolClasses.Write));

    private static HookWrite Backup(string does = HookActions.Hold) =>
        new() { Title = "Backup first", Does = does, Tools = ["remove_server"], Text = "Make a backup of the server first." };

    private static async Task<IReadOnlyList<HookInfo>> ReadAsync(HttpResponseMessage answer)
    {
        answer.StatusCode.Should().Be(HttpStatusCode.OK, await answer.Content.ReadAsStringAsync());
        return (await answer.Content.ReadFromJsonAsync(Json.HookList))!.Hooks;
    }

    private static async Task<HookInfo> WriteAsync(HttpClient client, HookWrite hook) =>
        (await ReadAsync(await client.PostAsJsonAsync(HarnessRoutes.Hooks, hook, Json.HookWrite)))[^1];

    [Fact]
    public async Task The_harness_s_hooks_are_listed_in_their_order_each_on_and_only_those_that_apply()
    {
        await using var fx = new HarnessFixture();
        await fx.RegisterAsync(Agent());
        using var operators = fx.OperatorClient();

        var hooks = await ReadAsync(await operators.GetAsync(HarnessRoutes.Hooks));

        hooks.Select(h => h.Name).Should().Equal(
            "todo", "unmade-change", "unread-results", "unbacked-follow-up", "deferred-look", "fabricated-figure");
        hooks.Should().OnlyContain(h => h.On && h.Source == HookSources.Assistant && h.Title != "" && h.Description != "" && h.By == null);

        await fx.RegisterAsync(Profiles.Kgsm(Profiles.Tool("get_status")));
        (await ReadAsync(await operators.GetAsync(HarnessRoutes.Hooks))).Should().NotContain(h => h.Name == "unmade-change", "nothing here makes a change");
    }

    [Fact]
    public async Task Only_operators_read_or_change_them()
    {
        await using var fx = new HarnessFixture();
        await fx.RegisterAsync(Agent());
        using var person = fx.Client();

        (await person.GetAsync(HarnessRoutes.Hooks)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await person.PostAsJsonAsync(HarnessRoutes.Hooks, Backup(), Json.HookWrite)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await person.DeleteAsync(HarnessRoutes.HookOf("todo"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_check_switched_off_is_not_asked_from_the_next_turn_on()
    {
        await using var fx = new HarnessFixture();
        await fx.RegisterAsync(Agent());
        using var operators = fx.OperatorClient(subject: "rae");
        fx.Scheduler.Enqueue(Steps.Say("I have just removed the server."), Steps.Say("I did not remove it."));
        await using (var turn = await fx.OpenTurnAsync(hash: ""))
        {
            var frames = await turn.ReadToEndAsync();
            frames[^1].Str("text").Should().Be("I did not remove it.", "the check sent the claim back");
            frames.Single(f => f.Type == FrameTypes.TextReset).Data.GetProperty("hook").GetProperty("title").GetString()
                .Should().Be("A change that wasn't made", "a person is told which check asked");
        }

        var kept = (await fx.Client().GetFromJsonAsync(HarnessRoutes.Conversation("user-1", "c1"), Json.ConversationHistory))!.Entries.Single().Turn!;
        kept.Hooks.Should().ContainSingle().Which.Should().Match<HistoryHook>(h =>
            h.Hook == "unmade-change" && h.Title == "A change that wasn't made" && h.Answer == "taken-back" && h.After == 0);

        var hooks = await ReadAsync(await operators.PutAsJsonAsync(HarnessRoutes.HookOf("unmade-change"), new HookSet { On = false }, Json.HookSet));

        hooks.Single(h => h.Name == "unmade-change").Should().Match<HookInfo>(h => !h.On && h.By == "rae" && h.At == fx.Clock.GetUtcNow());
        fx.Scheduler.Enqueue(Steps.Say("I have just removed the server."));
        await using var next = await fx.OpenTurnAsync(hash: "", messageId: "m2");
        (await next.ReadToEndAsync())[^1].Str("text").Should().Be("I have just removed the server.");
    }

    [Fact]
    public async Task A_written_hook_holds_a_call_back_and_its_turn_says_so_in_the_history()
    {
        await using var fx = new HarnessFixture();
        await fx.RegisterAsync(Agent());
        using var operators = fx.OperatorClient(subject: "rae");
        var written = await WriteAsync(operators, Backup());
        written.Should().Match<HookInfo>(h => h.On && h.Source == HookSources.Operator && h.Point == "before-call" && h.By == "rae" && h.Title == "Backup first");

        fx.Scheduler.Enqueue(Steps.Call(("remove_server", """{"name":"ketchup"}""")), Steps.Say("Shall I make a backup first?"));
        await using var stream = await fx.OpenTurnAsync(hash: "");
        var frames = await stream.ReadToEndAsync();

        frames.Should().NotContain(f => f.Type == FrameTypes.ToolCalled, "the agent never hears of a held call");
        frames.Single(f => f.Type == FrameTypes.ToolFailed).Str("text").Should().Contain("Make a backup of the server first.");
        fx.Scheduler.Requests.Last().Messages.Last(m => m.Role == LlmRole.Tool).Content.Should().Contain("was held back so that you read this first");
        var turn = (await fx.Client().GetFromJsonAsync(HarnessRoutes.Conversation("user-1", "c1"), Json.ConversationHistory))!.Entries.Single().Turn!;
        turn.Hooks.Should().ContainSingle().Which.Should().Match<HistoryHook>(h =>
            h.Hook == written.Name && h.Title == "Backup first" && h.Point == "before-call" && h.Answer == "held" && h.Tool == "remove_server");
    }

    [Fact]
    public async Task A_change_a_hook_refused_counts_as_one_not_made()
    {
        await using var fx = new HarnessFixture();
        await fx.RegisterAsync(Agent());
        using var operators = fx.OperatorClient();
        await WriteAsync(operators, Backup(HookActions.Refuse));

        fx.Scheduler.Enqueue(
            Steps.Call(("remove_server", """{"name":"ketchup"}""")), Steps.Say("The server has been removed."), Steps.Say("It was not removed."));
        await using var stream = await fx.OpenTurnAsync(hash: "");

        (await stream.ReadToEndAsync())[^1].Str("text").Should().Be("It was not removed.");
    }

    [Fact]
    public async Task A_written_hook_is_written_again_switched_and_removed_and_the_harness_s_own_stay()
    {
        await using var fx = new HarnessFixture();
        await fx.RegisterAsync(Agent());
        using var operators = fx.OperatorClient();
        var name = (await WriteAsync(operators, Backup())).Name;

        await operators.PutAsJsonAsync(HarnessRoutes.HookOf(name), new HookSet { On = false }, Json.HookSet);
        var again = (await ReadAsync(await operators.PutAsJsonAsync(
            HarnessRoutes.HookTextOf(name), Backup(HookActions.Note) with { Title = "Players" }, Json.HookWrite)))[^1];
        again.Should().Match<HookInfo>(h => h.Name == name && h.Title == "Players" && h.Point == "after-call" && !h.On, "writing it again switches nothing");

        (await ReadAsync(await operators.DeleteAsync(HarnessRoutes.HookOf(name)))).Should().NotContain(h => h.Name == name);
        (await operators.DeleteAsync(HarnessRoutes.HookOf(name))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await operators.DeleteAsync(HarnessRoutes.HookOf("todo"))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await operators.PutAsJsonAsync(HarnessRoutes.HookOf("nothing"), new HookSet { On = true }, Json.HookSet)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_hook_that_could_not_work_is_refused_with_the_reason()
    {
        await using var fx = new HarnessFixture();
        await fx.RegisterAsync(Agent());
        using var operators = fx.OperatorClient();
        async Task<string> RefusedAsync(HookWrite hook)
        {
            var answer = await operators.PostAsJsonAsync(HarnessRoutes.Hooks, hook, Json.HookWrite);
            answer.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            return (await answer.Content.ReadFromJsonAsync(Json.HarnessError))!.Message!;
        }

        (await RefusedAsync(Backup() with { Title = " " })).Should().Contain("title");
        (await RefusedAsync(Backup("explode"))).Should().Contain("hold, refuse, note or script");
        (await RefusedAsync(Backup() with { Text = "" })).Should().Contain("told");
        (await RefusedAsync(Backup() with { Tools = [] })).Should().Contain("tools");
        (await RefusedAsync(Backup() with { Tools = ["launch_rocket"] })).Should().Contain("launch_rocket");
        (await RefusedAsync(Backup() with { Tools = ["question"] })).Should().Contain("question", "the loop stands on it");
    }

    [Fact]
    public async Task What_was_written_and_switched_is_there_after_a_restart_for_its_agent_alone()
    {
        await using var fx = new HarnessFixture();
        await fx.RegisterAsync(Agent());
        using var operators = fx.OperatorClient();
        await WriteAsync(operators, Backup());
        await operators.PutAsJsonAsync(HarnessRoutes.HookOf("todo"), new HookSet { On = false }, Json.HookSet);

        var kept = new SqliteHookStore(fx.Services.GetRequiredService<IOptions<ConversationOptions>>());

        kept.Written().Should().ContainSingle().Which.Should().Match<WrittenHook>(w => w.Plugin == "kgsm" && w.Text.StartsWith("Make a backup") && w.On);
        kept.Switches().Should().ContainSingle().Which.Should().Match<HookSwitchRecord>(s => s.Plugin == "kgsm" && s.Hook == "todo" && !s.On);
        fx.Services.GetRequiredService<HookBook>().IsOn("galley", "todo").Should().BeTrue();
    }

    [Fact]
    public async Task A_hook_that_breaks_stops_the_work_until_it_is_mended_and_the_turn_goes_on_from_there()
    {
        // A written hook whose words were lost: nothing to tell the model, so asking it throws.
        await using var fx = new HarnessFixture(configure: b => b.Services.AddSingleton<IHookStore>(new Lost()));
        await fx.RegisterAsync(Agent());
        using var operators = fx.OperatorClient();
        fx.Scheduler.Enqueue(Steps.Call(("remove_server", """{"name":"ketchup"}""")));

        await using (var stopped = await fx.OpenTurnAsync(hash: ""))
        {
            var frames = await stopped.ReadToEndAsync();
            frames.Should().NotContain(f => f.Type == FrameTypes.ToolCalled, "the call was not run");
            frames[^1].Type.Should().Be(FrameTypes.TurnError);
            frames[^1].Str("code").Should().Be("interrupted");
            frames[^1].Str("message").Should().StartWith("The hook \"Backup first\" broke before remove_server ran, so it was not run.");
            frames[^1].Data.GetProperty("hook").GetProperty("hook").GetString().Should().Be("own-lost");
        }

        fx.Scheduler.Requests.Should().ContainSingle("the model is asked nothing more");
        (await ReadAsync(await operators.GetAsync(HarnessRoutes.Hooks)))[^1].Broken!.Tool.Should().Be("remove_server");

        (await ReadAsync(await operators.PutAsJsonAsync(HarnessRoutes.HookOf("own-lost"), new HookSet { On = false }, Json.HookSet)))[^1]
            .Broken.Should().BeNull();
        fx.Scheduler.Enqueue(Steps.Say("It was not removed yet."));
        await using var next = await fx.OpenTurnAsync(hash: "", messageId: "m2", prompt: "", shape: r => r.Continue = true);
        (await next.ReadToEndAsync())[^1].Str("text").Should().Be("It was not removed yet.");
        fx.Scheduler.Requests.Last().Messages.Single(m => m.Role == LlmRole.Tool).Content.Should().Be("Error: " + HookText.NotRun);
    }

    private sealed class Lost : IHookStore
    {
        public IReadOnlyList<HookSwitchRecord> Switches() => [];

        public IReadOnlyList<WrittenHook> Written() =>
            [new("kgsm", "own-lost", "Backup first", HookActions.Hold, "before-call", ["remove_server"], "", 0, true, "rae", default, default)];

        public void Save(HookSwitchRecord hookSwitch)
        {
        }

        public void Save(WrittenHook hook)
        {
        }

        public void Remove(string plugin, string name)
        {
        }
    }

    [Fact]
    public async Task A_hook_that_broke_is_shown_broken_until_it_works_or_is_switched()
    {
        await using var fx = new HarnessFixture();
        await fx.RegisterAsync(Agent());
        var book = fx.Services.GetRequiredService<HookBook>();

        var told = book.Broke("kgsm", new HookFault("fabricated-figure", "fabricated-figure", HookPoint.BeforeEnd, "no numbers"));

        told.Title.Should().Be("A number from nowhere", "a person reads its title");
        book.List("kgsm")!.Hooks.Single(h => h.Name == "fabricated-figure").Broken.Should().Be(told);
        fx.Scheduler.Enqueue(Steps.Say("Fine."));
        await using (var turn = await fx.OpenTurnAsync(hash: ""))
            await turn.ReadToEndAsync();
        book.List("kgsm")!.Hooks.Should().OnlyContain(h => h.Broken == null, "a turn ended with it asked");
    }
}
