using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Llm.Models;
using TheKrystalShip.Testing;

namespace TheKrystalShip.Agent.Plugin.Tests;

/// <summary>
/// A profile the client registers through the plugin: its tools run on the client, which is handed each call as the
/// harness wrote it and answers on the plugin's routes. A tool of the plugin's own profile never reaches a surface.
/// </summary>
public class ClientToolTests
{
    private static readonly AgentContractsJsonContext Contracts = AgentContractsJsonContext.Default;

    private static Action<IServiceCollection> ClientsAllowed => services =>
        services.Configure<AssistantPluginOptions>(o => o.ClientProfiles = true);

    // A phone's profile: one tool of its own, whose calls ask the person first.
    private static PluginProfile PhoneProfile(string rule = PermissionActions.Allow) => new()
    {
        Id = "phone",
        PromptAppendix = "You run on a phone.",
        Tools =
        [
            new ProfileTool
            {
                Name = "read_calendar",
                Description = "Reads the phone's calendar.",
                Parameters = JsonDocument.Parse("""{"type":"object","properties":{"day":{"type":"string"}},"required":["day"]}""").RootElement,
                Class = ToolClasses.Read,
                Title = "Calendar of {day}",
            },
        ],
        Permissions = [new PermissionRule { Permission = "read_calendar", Pattern = "*", Action = rule }],
    };

    private static async Task<ProfileRegistered> RegisterAsync(HttpClient client, PluginProfile profile)
    {
        using var response = await client.PutAsync(
            "/assistant/profiles",
            new StringContent(JsonSerializer.Serialize(profile, Contracts.PluginProfile), Encoding.UTF8, "application/json"));
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync(Contracts.ProfileRegistered))!;
    }

    private static Task<HttpResponseMessage> PostAsync<T>(
        HttpClient client, string path, T body, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type) =>
        client.PostAsync(path, new StringContent(JsonSerializer.Serialize(body, type), Encoding.UTF8, "application/json"));

    [Fact]
    public async Task A_client_registers_its_profile_receives_the_call_answers_it_and_the_turn_completes()
    {
        await using var fx = await new PluginFixture(services: ClientsAllowed).StartAsync();
        using var phone = fx.Browser();
        var registered = await RegisterAsync(phone, PhoneProfile());
        fx.Scheduler.Enqueue(Steps.Call(("read_calendar", """{"day":"monday"}""")), Steps.Say("You are free on Monday."));

        await using var stream = await fx.TurnAsync(phone, "am I free monday?", profileHash: registered.Hash);
        var (called, before) = await stream.UntilAsync("tool.called");

        before.Select(f => f.Event).Should().ContainInOrder("turn.admitted", "tool.started");
        called.Str("tool").Should().Be("read_calendar");
        called.Data.GetProperty("arguments").GetProperty("day").GetString().Should().Be("monday");
        called.Id.Should().NotBeNull();
        var turnId = before.Single(f => f.Event == "turn.admitted").Str("turnId");
        var callId = called.Str("callId");
        callId.Should().Be(before.Single(f => f.Event == "tool.started").Str("callId"));

        var answered = await PostAsync(
            phone, $"/assistant/turns/{turnId}/tools/{callId}",
            new ToolResultPost { Text = "Monday: nothing planned.", Outcome = "no events", DurationMs = 12 }, Contracts.ToolResultPost);
        answered.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var rest = await stream.ReadToEndAsync();
        rest.Select(f => f.Event).Should().ContainInOrder("tool.success", "text.delta", "turn.final");
        rest.Single(f => f.Event == "tool.success").Str("text").Should().Be("Monday: nothing planned.");
        rest.Last().Str("text").Should().Be("You are free on Monday.");
        fx.Scheduler.Requests.Last().Messages.Single(m => m.Role == LlmRole.Tool).Content.Should().Be("Monday: nothing planned.");
    }

    [Fact]
    public async Task The_client_reports_progress_and_asks_leave_from_inside_the_call()
    {
        await using var fx = await new PluginFixture(services: ClientsAllowed).StartAsync();
        using var phone = fx.Browser();
        var registered = await RegisterAsync(phone, PhoneProfile(PermissionActions.Ask));
        fx.Scheduler.Enqueue(Steps.Call(("read_calendar", """{"day":"monday"}""")), Steps.Say("Done."));

        await using var stream = await fx.TurnAsync(phone, "check monday", profileHash: registered.Hash);
        var (called, before) = await stream.UntilAsync("tool.called");
        var turnId = before.Single(f => f.Event == "turn.admitted").Str("turnId");
        var callId = called.Str("callId");
        var call = $"/assistant/turns/{turnId}/tools/{callId}";

        (await PostAsync(phone, call + "/progress", new ToolProgressPost { Text = "opening the calendar" }, Contracts.ToolProgressPost))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        var progress = (await stream.UntilAsync("tool.progress")).Found;
        progress.Str("text").Should().Be("opening the calendar");
        progress.Str("callId").Should().Be(callId);

        using var asked = await PostAsync(
            phone, call + "/permission",
            new PermissionAskPost { Permission = "read_calendar", Patterns = ["monday"], Title = "Read Monday", Summary = "The calendar of Monday." },
            Contracts.PermissionAskPost);
        asked.StatusCode.Should().Be(HttpStatusCode.OK);
        var decision = (await asked.Content.ReadFromJsonAsync(Contracts.PermissionDecision))!;
        decision.Effect.Should().Be(PermissionActions.Ask);

        var ask = (await stream.UntilAsync("permission.asked")).Found;
        ask.Str("request.requestId").Should().Be(decision.RequestId);
        ask.Str("request.title").Should().Be("Read Monday");

        var reply = await phone.PostAsync(
            $"/assistant/turns/{turnId}/permissions/{decision.RequestId}",
            new StringContent("""{"reply":"once"}""", Encoding.UTF8, "application/json"));
        reply.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await stream.UntilAsync("permission.replied")).Found.Str("reply").Should().Be("once");

        (await PostAsync(phone, call, new ToolResultPost { Text = "ok" }, Contracts.ToolResultPost)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await stream.ReadToEndAsync()).Last().Event.Should().Be("turn.final");
    }

    [Fact]
    public async Task A_plugin_whose_profile_the_turn_runs_never_sends_a_surface_a_tool_call()
    {
        await using var fx = await new PluginFixture(services: ClientsAllowed).StartAsync();
        using var browser = fx.Browser();
        fx.Scheduler.Enqueue(Steps.Call(("add_note", """{"text":"milk"}""")), Steps.Say("Saved."));

        await using var stream = await fx.TurnAsync(browser, "note milk");
        var frames = await stream.ReadToEndAsync();

        frames.Select(f => f.Event).Should().NotContain("tool.called").And.Contain("tool.success");
        fx.Notes.Of("u1").Should().Equal("milk");
    }

    [Fact]
    public async Task A_tool_of_the_plugins_own_profile_cannot_be_answered_from_a_surface()
    {
        await using var fx = await new PluginFixture(services: ClientsAllowed).StartAsync();
        using var browser = fx.Browser();
        fx.Scheduler.Enqueue(Steps.Say("Hello."));
        await using var stream = await fx.TurnAsync(browser, "hi");
        var turnId = (await stream.NextAsync())!.Str("turnId");
        await stream.ReadToEndAsync();

        var refused = await PostAsync(browser, $"/assistant/turns/{turnId}/tools/tc_0", new ToolResultPost { Text = "mine" }, Contracts.ToolResultPost);

        refused.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Another_person_cannot_answer_the_clients_call_or_run_its_profile()
    {
        await using var fx = await new PluginFixture(services: ClientsAllowed).StartAsync();
        using var phone = fx.Browser();
        using var other = fx.Browser("u2", "Ben");
        var registered = await RegisterAsync(phone, PhoneProfile());
        fx.Scheduler.Enqueue(Steps.Call(("read_calendar", """{"day":"monday"}""")), Steps.Say("Done."));
        await using var stream = await fx.TurnAsync(phone, "monday?", profileHash: registered.Hash);
        var (called, before) = await stream.UntilAsync("tool.called");
        var turnId = before.Single(f => f.Event == "turn.admitted").Str("turnId");

        var stolen = await PostAsync(
            other, $"/assistant/turns/{turnId}/tools/{called.Str("callId")}", new ToolResultPost { Text = "forged" }, Contracts.ToolResultPost);
        stolen.StatusCode.Should().Be(HttpStatusCode.NotFound);

        await using var theirs = await fx.TurnAsync(other, "monday?", messageId: "m-other", profileHash: registered.Hash);
        var turn = theirs.Response.StatusCode;
        turn.Should().Be(HttpStatusCode.Conflict, "a profile is held for the person who registered it");

        (await PostAsync(phone, $"/assistant/turns/{turnId}/tools/{called.Str("callId")}", new ToolResultPost { Text = "ok" }, Contracts.ToolResultPost))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        await stream.ReadToEndAsync();
    }

    [Fact]
    public async Task A_profile_the_plugin_does_not_hold_is_one_to_register_again()
    {
        await using var fx = await new PluginFixture(services: ClientsAllowed).StartAsync();
        using var phone = fx.Browser();

        await using var stream = await fx.TurnAsync(phone, "hi", profileHash: "0".PadLeft(64, '0'));

        stream.Response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var body = await stream.Response.Content.ReadAsStringAsync();
        body.Should().Contain(HarnessErrors.ProfileUnknown);
    }

    [Fact]
    public async Task A_harness_that_lost_the_profile_makes_the_client_register_it_again()
    {
        await using var fx = await new PluginFixture(
            services: ClientsAllowed, harnessSettings: new Dictionary<string, string?> { ["Harness:MaxProfilesPerPlugin"] = "1" }).StartAsync();
        using var phone = fx.Browser();
        var registered = await RegisterAsync(phone, PhoneProfile());
        // The plugin's own profile used since takes the harness's one place.
        fx.Scheduler.Enqueue(Steps.Say("Hello."));
        await using (var own = await fx.TurnAsync(phone, "hi"))
            await own.ReadToEndAsync();

        await using var stream = await fx.TurnAsync(phone, "monday?", messageId: "m-late", profileHash: registered.Hash);

        stream.Response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await stream.Response.Content.ReadAsStringAsync()).Should().Contain(HarnessErrors.ProfileUnknown);
    }

    [Fact]
    public async Task A_plugin_that_runs_its_own_tools_takes_no_profile_and_no_hash()
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var browser = fx.Browser();

        using var put = await browser.PutAsync(
            "/assistant/profiles", new StringContent(JsonSerializer.Serialize(PhoneProfile(), Contracts.PluginProfile), Encoding.UTF8, "application/json"));
        put.StatusCode.Should().Be(HttpStatusCode.NotFound);

        await using var stream = await fx.TurnAsync(browser, "hi", profileHash: "abc");
        stream.Response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_profile_the_harness_refuses_is_a_bad_request_naming_the_faults()
    {
        await using var fx = await new PluginFixture(services: ClientsAllowed).StartAsync();
        using var phone = fx.Browser();
        var broken = PhoneProfile();
        broken.Tools[0].Name = "Not A Valid Name";

        using var response = await phone.PutAsync(
            "/assistant/profiles", new StringContent(JsonSerializer.Serialize(broken, Contracts.PluginProfile), Encoding.UTF8, "application/json"));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain(HarnessErrors.ProfileInvalid);
    }

    [Fact]
    public async Task The_browsers_time_zone_is_the_turns_and_no_clock_block_is_sent()
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var browser = fx.Browser();
        fx.Scheduler.Enqueue(Steps.Say("Hello."));

        await using (var stream = await fx.TurnAsync(browser, "what time is it?", timeZone: "Asia/Tokyo"))
            await stream.ReadToEndAsync();

        var reminder = fx.Scheduler.Requests.Single().Messages.Last(m => m.Role == LlmRole.User).Content;
        reminder.Should().Contain("+09:00").And.NotContain("""<context name="clock">""");
    }
}
