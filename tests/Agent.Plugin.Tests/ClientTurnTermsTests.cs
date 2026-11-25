using System.Net;
using System.Text;
using System.Text.Json;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Llm.Models;
using TheKrystalShip.Testing;

namespace TheKrystalShip.Agent.Plugin.Tests;

/// <summary>
/// What a turn on a client-registered profile adds: context blocks after the plugin's, deny rules and the thinking
/// switch. A client only narrows, and no other turn takes any of it.
/// </summary>
public class ClientTurnTermsTests
{
    private static readonly AgentContractsJsonContext Contracts = AgentContractsJsonContext.Default;

    private static Action<IServiceCollection> ClientsAllowed => services =>
        services.Configure<AssistantPluginOptions>(o => o.ClientProfiles = true);

    private static PluginProfile PhoneProfile() => new()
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
        Permissions = [new PermissionRule { Permission = "read_calendar", Pattern = "*", Action = PermissionActions.Allow }],
    };

    private static async Task<string> RegisterAsync(HttpClient client)
    {
        using var response = await client.PutAsync(
            "/assistant/profiles",
            new StringContent(JsonSerializer.Serialize(PhoneProfile(), Contracts.PluginProfile), Encoding.UTF8, "application/json"));
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await System.Net.Http.Json.HttpContentJsonExtensions.ReadFromJsonAsync(response.Content, Contracts.ProfileRegistered))!.Hash;
    }

    private static IReadOnlyDictionary<string, object?> Rules(string action, string permission = "read_calendar") =>
        new Dictionary<string, object?> { ["rules"] = new[] { new { permission, pattern = "*", action } } };

    [Fact]
    public async Task A_deny_rule_of_the_client_refuses_the_tools_ask_in_that_turn_only()
    {
        await using var fx = await new PluginFixture(services: ClientsAllowed).StartAsync();
        using var phone = fx.Browser();
        var hash = await RegisterAsync(phone);
        fx.Scheduler.Enqueue(Steps.Call(("read_calendar", """{"day":"monday"}""")), Steps.Say("I cannot read it."));

        await using (var denied = await fx.TurnAsync(phone, "monday?", profileHash: hash, more: Rules(PermissionActions.Deny)))
        {
            var (called, before) = await denied.UntilAsync("tool.called");
            var call = $"/assistant/turns/{before.Single(f => f.Event == "turn.admitted").Str("turnId")}/tools/{called.Str("callId")}";

            (await AskAsync(phone, call)).Effect.Should().Be(PermissionActions.Deny, "the client's rule denies a call the profile allows");
            (await Post(phone, call, new ToolResultPost { Text = "denied", IsError = true })).StatusCode.Should().Be(HttpStatusCode.NoContent);
            (await denied.ReadToEndAsync()).Last().Event.Should().Be("turn.final");
        }

        // The next turn carries no rule, so the profile's own allow stands.
        fx.Scheduler.Enqueue(Steps.Call(("read_calendar", """{"day":"monday"}""")), Steps.Say("Done."));
        await using var open = await fx.TurnAsync(phone, "monday?", messageId: "m2", profileHash: hash);
        var (called2, before2) = await open.UntilAsync("tool.called");
        var call2 = $"/assistant/turns/{before2.Single(f => f.Event == "turn.admitted").Str("turnId")}/tools/{called2.Str("callId")}";
        (await AskAsync(phone, call2)).Effect.Should().Be(PermissionActions.Allow);
        await Post(phone, call2, new ToolResultPost { Text = "ok" });
        await open.ReadToEndAsync();
    }

    private static Task<HttpResponseMessage> Post(HttpClient client, string path, ToolResultPost body) =>
        client.PostAsync(path, new StringContent(JsonSerializer.Serialize(body, Contracts.ToolResultPost), Encoding.UTF8, "application/json"));

    private static async Task<PermissionDecision> AskAsync(HttpClient client, string call)
    {
        using var asked = await client.PostAsync(
            call + "/permission",
            new StringContent(
                JsonSerializer.Serialize(
                    new PermissionAskPost { Permission = "read_calendar", Patterns = ["monday"], Title = "Read Monday" }, Contracts.PermissionAskPost),
                Encoding.UTF8, "application/json"));
        asked.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await System.Net.Http.Json.HttpContentJsonExtensions.ReadFromJsonAsync(asked.Content, Contracts.PermissionDecision))!;
    }

    [Fact]
    public async Task A_resume_is_forwarded_to_the_harness_and_carries_no_prompt()
    {
        await using var fx = await new PluginFixture(services: ClientsAllowed).StartAsync();
        using var phone = fx.Browser();
        var hash = await RegisterAsync(phone);
        var more = new Dictionary<string, object?> { ["resume"] = true };

        // The conversation holds no unfinished turn, which only the harness can say: the refusal is its own.
        await using (var nothing = await fx.TurnAsync(phone, null, profileHash: hash, more: more))
        {
            nothing.Response.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await nothing.Response.Content.ReadAsStringAsync()).Should().Contain(HarnessErrors.NothingToResume);
        }

        await using var withPrompt = await fx.TurnAsync(phone, "monday?", profileHash: hash, more: more);

        withPrompt.Response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await withPrompt.Response.Content.ReadAsStringAsync()).Should().Contain("resume carries no prompt");
    }

    [Theory]
    [InlineData(PermissionActions.Allow)]
    [InlineData(PermissionActions.Ask)]
    public async Task A_client_rule_that_does_not_deny_is_a_bad_request_naming_the_field(string action)
    {
        await using var fx = await new PluginFixture(services: ClientsAllowed).StartAsync();
        using var phone = fx.Browser();
        var hash = await RegisterAsync(phone);

        await using var stream = await fx.TurnAsync(phone, "hi", profileHash: hash, more: Rules(action));

        stream.Response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await stream.Response.Content.ReadAsStringAsync()).Should().Contain("rules").And.Contain("only deny");
    }

    [Fact]
    public async Task A_client_may_deny_a_permission_the_plugin_decides_about()
    {
        // generate_image is the plugin's to allow or deny; a client rule that denies it is taken like any other.
        await using var fx = await new PluginFixture(services: ClientsAllowed).StartAsync();
        using var phone = fx.Browser();
        var hash = await RegisterAsync(phone);
        fx.Scheduler.Enqueue(Steps.Say("Hello."));

        await using var stream = await fx.TurnAsync(phone, "hi", profileHash: hash, more: Rules(PermissionActions.Deny, "generate_image"));

        stream.Response.StatusCode.Should().Be(HttpStatusCode.OK);
        await stream.ReadToEndAsync();
    }

    [Fact]
    public async Task Context_blocks_of_the_client_follow_the_plugins_own_in_the_turns_reminder()
    {
        await using var fx = await new PluginFixture(services: ClientsAllowed).StartAsync();
        using var phone = fx.Browser();
        var hash = await RegisterAsync(phone);
        fx.Scheduler.Enqueue(Steps.Say("Hello."));
        var more = new Dictionary<string, object?>
        {
            ["context"] = new[] { new { name = "switched-off", text = "Calendar and contacts are off." } },
        };

        await using (var stream = await fx.TurnAsync(phone, "hi", profileHash: hash, more: more))
            await stream.ReadToEndAsync();

        var reminder = fx.Scheduler.Requests.Single().Messages.Last(m => m.Role == LlmRole.User).Content;
        reminder.Should().Contain("""<context name="switched-off">""").And.Contain("Calendar and contacts are off.");
    }

    [Fact]
    public async Task Context_beyond_the_limits_is_a_bad_request()
    {
        await using var fx = await new PluginFixture(
            services: s => s.Configure<AssistantPluginOptions>(o =>
            {
                o.ClientProfiles = true;
                o.MaxClientContextBlocks = 2;
                o.MaxClientContextChars = 100;
            })).StartAsync();
        using var phone = fx.Browser();
        var hash = await RegisterAsync(phone);

        var tooMany = new Dictionary<string, object?>
        {
            ["context"] = new[] { new { name = "a", text = "x" }, new { name = "b", text = "x" }, new { name = "c", text = "x" } },
        };
        await using (var stream = await fx.TurnAsync(phone, "hi", profileHash: hash, more: tooMany))
        {
            stream.Response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await stream.Response.Content.ReadAsStringAsync()).Should().Contain("at most 2 blocks");
        }

        var tooLong = new Dictionary<string, object?> { ["context"] = new[] { new { name = "a", text = new string('x', 101) } } };
        await using var long_ = await fx.TurnAsync(phone, "hi", messageId: "m2", profileHash: hash, more: tooLong);
        long_.Response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await long_.Response.Content.ReadAsStringAsync()).Should().Contain("100 characters");
    }

    [Fact]
    public async Task The_thinking_switch_of_the_client_reaches_the_turn()
    {
        await using var fx = await new PluginFixture(services: ClientsAllowed).StartAsync();
        using var phone = fx.Browser();
        var hash = await RegisterAsync(phone);
        fx.Scheduler.Enqueue(Steps.Say("Hello."), Steps.Say("Again."));

        await using (var on = await fx.TurnAsync(phone, "hi", profileHash: hash, more: new Dictionary<string, object?> { ["switches"] = new { think = true } }))
            await on.ReadToEndAsync();
        fx.Scheduler.Requests.Last().Options!.Think.Should().BeTrue();

        await using (var off = await fx.TurnAsync(phone, "hi", messageId: "m2", profileHash: hash, more: new Dictionary<string, object?> { ["switches"] = new { think = false } }))
            await off.ReadToEndAsync();
        fx.Scheduler.Requests.Last().Options!.Think.Should().BeFalse();
    }

    [Theory]
    [InlineData("rules")]
    [InlineData("context")]
    [InlineData("switches")]
    public async Task A_turn_under_the_plugins_own_profile_takes_none_of_them(string field)
    {
        await using var fx = await new PluginFixture(services: ClientsAllowed).StartAsync();
        using var browser = fx.Browser();
        object value = field switch
        {
            "rules" => new[] { new { permission = "add_note", pattern = "*", action = "deny" } },
            "context" => new[] { new { name = "a", text = "b" } },
            _ => new { think = true },
        };

        await using var stream = await fx.TurnAsync(browser, "hi", more: new Dictionary<string, object?> { [field] = value });

        stream.Response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await stream.Response.Content.ReadAsStringAsync()).Should().Contain(field).And.Contain("a profile you registered");
    }

    [Fact]
    public async Task Compaction_runs_under_the_profile_the_client_names_when_the_person_holds_it()
    {
        await using var fx = await new PluginFixture(services: ClientsAllowed).StartAsync();
        using var phone = fx.Browser();
        var hash = await RegisterAsync(phone);
        fx.Scheduler.Enqueue(Steps.Say("Hello."));
        await using (var stream = await fx.TurnAsync(phone, "hi", profileHash: hash))
            await stream.ReadToEndAsync();
        fx.Scheduler.CompletionText = "## Objective\nTalk.";

        var compacted = await phone.PostAsync(
            "/assistant/conversations/c1/compact", new StringContent($$"""{"profileHash":"{{hash}}"}""", Encoding.UTF8, "application/json"));

        compacted.StatusCode.Should().Be(HttpStatusCode.OK);
        fx.Scheduler.Completions.Should().ContainSingle().Which.Family.Should().Be($"notes:{hash}");
    }

    [Fact]
    public async Task Compaction_under_a_profile_the_person_does_not_hold_is_one_to_register_again()
    {
        await using var fx = await new PluginFixture(services: ClientsAllowed).StartAsync();
        using var phone = fx.Browser();
        using var other = fx.Browser("u2", "Ben");
        var hash = await RegisterAsync(phone);

        var stranger = await other.PostAsync(
            "/assistant/conversations/c1/compact", new StringContent($$"""{"profileHash":"{{hash}}"}""", Encoding.UTF8, "application/json"));

        stranger.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await stranger.Content.ReadAsStringAsync()).Should().Contain(HarnessErrors.ProfileUnknown);
    }

    [Fact]
    public async Task A_plugin_that_runs_its_own_tools_compacts_under_no_profile_of_the_callers()
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var browser = fx.Browser();

        var response = await browser.PostAsync(
            "/assistant/conversations/c1/compact", new StringContent("""{"profileHash":"abc"}""", Encoding.UTF8, "application/json"));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }
}
