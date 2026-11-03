using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Plugin.Tests;

public class ConfirmationTests
{
    private static Action<IServiceCollection> WithClock(ManualClock clock) => services =>
    {
        services.RemoveAll<TimeProvider>();
        services.AddSingleton<TimeProvider>(clock);
    };

    // The model calls clear_notes; the reply is what the model then says.
    private static async Task<(string Handle, List<BrowserFrame> Frames)> ProposeAsync(
        PluginFixture fx, HttpClient browser, string reply = "I've proposed clearing it. Confirm to go ahead.",
        string conversation = "c1")
    {
        fx.Scheduler.Enqueue(Steps.Call(("clear_notes", "{}")), Steps.Say(reply));
        await using var stream = await fx.TurnAsync(browser, "clear my notes", conversation);
        var frames = await stream.ReadToEndAsync();
        return (frames.Single(f => f.Event == "proposal").Str("handle")!, frames);
    }

    private static Task<HttpResponseMessage> ConfirmAsync(
        HttpClient browser, string handle, string decision = "confirm", bool stream = false)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/assistant/confirm")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { handle, decision }), Encoding.UTF8, "application/json"),
        };
        if (stream)
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        return browser.SendAsync(request);
    }

    private static async Task<JsonElement> ConfirmationOfAsync(HttpClient browser, string conversation = "c1")
    {
        var history = JsonDocument.Parse(await browser.GetStringAsync($"/assistant/conversations/{conversation}")).RootElement;
        return history.GetProperty("entries")[0].GetProperty("turn").GetProperty("tools")[0].GetProperty("confirmation").Clone();
    }

    private static async Task<string> CodeOfAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("code").GetString()!;

    [Fact]
    public async Task A_staged_tool_proposes_instead_of_acting_and_the_person_is_shown_the_proposal()
    {
        await using var fx = await new PluginFixture().StartAsync();
        fx.Notes.Add("u1", "one");
        fx.Notes.Add("u1", "two");
        using var browser = fx.Browser();

        var (handle, frames) = await ProposeAsync(fx, browser);

        frames.Select(f => f.Event).Should().ContainInOrder("tool.start", "tool.result", "proposal", "text.delta", "done");
        var proposal = frames.Single(f => f.Event == "proposal");
        proposal.Str("tool").Should().Be("clear_notes");
        proposal.Str("id").Should().Be(frames.Single(f => f.Event == "tool.start").Str("id"));
        handle.Should().MatchRegex("^[0-9a-f]{32}$");
        proposal.Str("verb").Should().Be("clear");
        proposal.Str("subject").Should().Be("the notebook");
        proposal.Str("target").Should().Be("the notebook");
        proposal.Str("summary").Should().Be("Delete every note in the notebook.");
        DateTimeOffset.Parse(proposal.Str("expiresAt")!).Should().BeAfter(DateTimeOffset.UtcNow.AddMinutes(9));
        fx.Notes.Of("u1").Should().HaveCount(2, "nothing ran");

        var toolMessage = fx.Scheduler.Requests.Last().Messages.Single(m => m.Role == TheKrystalShip.Llm.Models.LlmRole.Tool);
        toolMessage.Content.Should().StartWith("Proposed: waiting for the person to confirm; nothing has run yet.\n");

        var recorded = await ConfirmationOfAsync(browser);
        recorded.GetProperty("handle").GetString().Should().Be(handle);
        recorded.TryGetProperty("resolution", out _).Should().BeFalse();
    }

    [Fact]
    public async Task A_reply_that_claims_the_staged_action_ran_cannot_stand_without_the_note()
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var browser = fx.Browser();

        var (_, frames) = await ProposeAsync(fx, browser, reply: "Done. I cleared your notebook.");

        frames.Last().Str("text").Should().StartWith("Done. I cleared your notebook.")
            .And.Contain("Awaiting your confirmation").And.Contain("has not run yet");
    }

    [Fact]
    public async Task The_person_confirms_and_the_action_runs_once_with_its_progress_and_the_conversation_records_it()
    {
        await using var fx = await new PluginFixture().StartAsync();
        fx.Notes.Add("u1", "one");
        fx.Notes.Add("u1", "two");
        using var browser = fx.Browser();
        var (handle, _) = await ProposeAsync(fx, browser);

        using var response = await ConfirmAsync(browser, handle, stream: true);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("text/event-stream");
        var frames = ParseFrames(await response.Content.ReadAsStringAsync());

        frames.Select(f => f.Event).Should().Equal("progress", "result");
        frames[0].Str("label").Should().Be("clearing the notebook");
        frames[0].Str("status").Should().Be("active");
        frames[1].Str("text").Should().Be("Cleared 2 notes.");
        frames[1].Str("status").Should().Be("confirmed");
        frames[1].Data.GetProperty("success").GetBoolean().Should().BeTrue();
        fx.Notes.Of("u1").Should().BeEmpty();

        var resolution = (await ConfirmationOfAsync(browser)).GetProperty("resolution");
        resolution.GetProperty("status").GetString().Should().Be("confirmed");
        resolution.GetProperty("result").GetString().Should().Be("Cleared 2 notes.");

        using var again = await ConfirmAsync(browser, handle);
        again.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await CodeOfAsync(again)).Should().Be("confirmation-handled");
        using var declined = await ConfirmAsync(browser, handle, "decline");
        declined.StatusCode.Should().Be(HttpStatusCode.Conflict, "an action that ran is not undone by declining it");
    }

    [Fact]
    public async Task A_caller_that_does_not_stream_gets_the_whole_answer()
    {
        await using var fx = await new PluginFixture().StartAsync();
        fx.Notes.Add("u1", "one");
        using var browser = fx.Browser();
        var (handle, _) = await ProposeAsync(fx, browser);

        using var response = await ConfirmAsync(browser, handle);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        body.GetProperty("text").GetString().Should().Be("Cleared 1 notes.");
        body.GetProperty("success").GetBoolean().Should().BeTrue();
        body.GetProperty("decision").GetString().Should().Be("confirm");
    }

    [Fact]
    public async Task Only_the_person_it_was_staged_for_may_redeem_it_and_a_wrong_guess_does_not_spend_it()
    {
        await using var fx = await new PluginFixture().StartAsync();
        fx.Notes.Add("u1", "one");
        using var owner = fx.Browser();
        using var other = fx.Browser("u2", "Dos");
        var (handle, _) = await ProposeAsync(fx, owner);

        using var refused = await ConfirmAsync(other, handle);
        using var refusedDecline = await ConfirmAsync(other, handle, "decline");

        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        refusedDecline.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        fx.Notes.Of("u1").Should().HaveCount(1);
        using var accepted = await ConfirmAsync(owner, handle);
        accepted.StatusCode.Should().Be(HttpStatusCode.OK);
        fx.Notes.Of("u1").Should().BeEmpty();
    }

    [Fact]
    public async Task Declining_discards_the_action_and_the_conversation_says_so()
    {
        await using var fx = await new PluginFixture().StartAsync();
        fx.Notes.Add("u1", "one");
        using var browser = fx.Browser();
        var (handle, _) = await ProposeAsync(fx, browser);

        using var response = await ConfirmAsync(browser, handle, "decline");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("text").GetString().Should().Be("Cancelled.");
        fx.Notes.Of("u1").Should().HaveCount(1);
        (await ConfirmationOfAsync(browser)).GetProperty("resolution").GetProperty("status").GetString().Should().Be("declined");
        using var late = await ConfirmAsync(browser, handle);
        late.StatusCode.Should().Be(HttpStatusCode.Conflict);
        fx.Notes.Of("u1").Should().HaveCount(1, "a declined action can never run");
    }

    [Fact]
    public async Task A_decline_asked_for_as_a_stream_ends_in_its_result_frame()
    {
        await using var fx = await new PluginFixture().StartAsync();
        fx.Notes.Add("u1", "one");
        using var browser = fx.Browser();
        var (handle, _) = await ProposeAsync(fx, browser);

        using var response = await ConfirmAsync(browser, handle, "decline", stream: true);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("text/event-stream");
        var frames = ParseFrames(await response.Content.ReadAsStringAsync());
        frames.Select(f => f.Event).Should().Equal("result");
        frames[0].Str("status").Should().Be("declined");
        frames[0].Str("decision").Should().Be("decline");
        frames[0].Str("text").Should().Be("Cancelled.");
        fx.Notes.Of("u1").Should().HaveCount(1, "a declined action never runs");
    }

    [Fact]
    public async Task An_expired_proposal_is_refused_and_the_conversation_records_that_it_lapsed()
    {
        var clock = new ManualClock();
        await using var fx = await new PluginFixture(services: WithClock(clock)).StartAsync();
        fx.Notes.Add("u1", "one");
        using var browser = fx.Browser();
        var (handle, _) = await ProposeAsync(fx, browser);

        clock.Advance(TimeSpan.FromMinutes(11));
        using var response = await ConfirmAsync(browser, handle);

        response.StatusCode.Should().Be(HttpStatusCode.Gone);
        (await CodeOfAsync(response)).Should().Be("confirmation-expired");
        fx.Notes.Of("u1").Should().HaveCount(1);
        (await ConfirmationOfAsync(browser)).GetProperty("resolution").GetProperty("status").GetString().Should().Be("expired");
        using var again = await ConfirmAsync(browser, handle);
        again.StatusCode.Should().Be(HttpStatusCode.Gone);
    }

    [Fact]
    public async Task A_proposal_nobody_touched_is_recorded_as_lapsed_by_the_sweep()
    {
        var clock = new ManualClock();
        await using var fx = await new PluginFixture(services: WithClock(clock)).StartAsync();
        using var browser = fx.Browser();
        await ProposeAsync(fx, browser);

        await fx.PluginServices.GetRequiredService<ConfirmationService>().SweepAsync();
        (await ConfirmationOfAsync(browser)).TryGetProperty("resolution", out _).Should().BeFalse("it has not lapsed yet");

        clock.Advance(TimeSpan.FromMinutes(11));
        await fx.PluginServices.GetRequiredService<ConfirmationService>().SweepAsync();

        (await ConfirmationOfAsync(browser)).GetProperty("resolution").GetProperty("status").GetString().Should().Be("expired");
    }

    [Fact]
    public async Task The_lifetime_a_tool_asks_for_is_the_one_the_proposal_has()
    {
        await using var fx = await new PluginFixture(services: services =>
            services.Configure<AssistantPluginOptions>(o => o.ConfirmationLifetime = TimeSpan.FromMinutes(3))).StartAsync();
        using var browser = fx.Browser();

        var (_, frames) = await ProposeAsync(fx, browser);

        var left = DateTimeOffset.Parse(frames.Single(f => f.Event == "proposal").Str("expiresAt")!) - DateTimeOffset.UtcNow;
        left.Should().BeLessThan(TimeSpan.FromMinutes(3.1)).And.BeGreaterThan(TimeSpan.FromMinutes(2.5));
    }

    [Fact]
    public async Task The_action_checks_the_person_who_confirms_and_a_refusal_is_recorded_as_a_failure()
    {
        await using var fx = await new PluginFixture().StartAsync();
        fx.Notes.Add("u1", "one");
        using var writer = fx.Browser();
        var (handle, _) = await ProposeAsync(fx, writer);

        // The same person, signed in now with less than they had when they asked.
        using var reader = fx.Browser(role: "reader");
        using var response = await ConfirmAsync(reader, handle);

        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        body.GetProperty("success").GetBoolean().Should().BeFalse();
        body.GetProperty("status").GetString().Should().Be("failed");
        body.GetProperty("text").GetString().Should().Contain("may read notes but not write them");
        fx.Notes.Of("u1").Should().HaveCount(1);
        (await ConfirmationOfAsync(writer)).GetProperty("resolution").GetProperty("status").GetString().Should().Be("failed");
    }

    [Fact]
    public async Task An_action_that_throws_tells_the_person_it_failed_and_nothing_more()
    {
        await using var fx = await new PluginFixture(services: services =>
        {
            services.RemoveAll<IPluginTool>();
            services.AddSingleton<IPluginTool>(new TestTool("add_note", (_, _) => ValueTask.FromResult(PluginToolResult.Ok("x"))));
            services.AddSingleton<IPluginTool>(new TestTool("list_notes", (_, _) => ValueTask.FromResult(PluginToolResult.Ok("x"))));
            services.AddSingleton<IPluginTool>(new TestTool("edit_note", (_, _) => ValueTask.FromResult(PluginToolResult.Ok("x"))));
            services.AddSingleton<IPluginTool>(new TestTool("clear_notes", (_, ctx) => ValueTask.FromResult(ctx.Stage(
                "clear", "the notebook", "Delete everything.", _ => throw new InvalidOperationException("secret detail")))));
        }).StartAsync();
        using var browser = fx.Browser();
        var (handle, _) = await ProposeAsync(fx, browser);

        using var response = await ConfirmAsync(browser, handle);

        var text = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("text").GetString();
        text.Should().Be("The clear failed unexpectedly.");
        (await ConfirmationOfAsync(browser)).GetProperty("resolution").GetProperty("result").GetString().Should().NotContain("secret");
    }

    [Fact]
    public async Task An_action_that_throws_a_refusal_ends_as_failed_with_the_refusals_words_and_no_error_logged()
    {
        await using var fx = await new PluginFixture(services: services =>
        {
            services.RemoveAll<IPluginTool>();
            services.AddSingleton<IPluginTool>(new TestTool("add_note", (_, _) => ValueTask.FromResult(PluginToolResult.Ok("x"))));
            services.AddSingleton<IPluginTool>(new TestTool("list_notes", (_, _) => ValueTask.FromResult(PluginToolResult.Ok("x"))));
            services.AddSingleton<IPluginTool>(new TestTool("edit_note", (_, _) => ValueTask.FromResult(PluginToolResult.Ok("x"))));
            services.AddSingleton<IPluginTool>(new TestTool("clear_notes", (_, ctx) => ValueTask.FromResult(ctx.Stage(
                "clear", "the notebook", "Delete everything.", _ => throw ToolRefusal.NotAllowed("clear a notebook")))));
        }).StartAsync();
        using var browser = fx.Browser();
        var (handle, _) = await ProposeAsync(fx, browser);

        using var response = await ConfirmAsync(browser, handle);

        var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        result.GetProperty("success").GetBoolean().Should().BeFalse();
        result.GetProperty("status").GetString().Should().Be("failed");
        result.GetProperty("text").GetString().Should().StartWith("Refused: the person is not allowed to clear a notebook.")
            .And.NotContain("unexpectedly");
    }

    [Fact]
    public async Task Confirming_needs_a_person_a_handle_and_a_decision_and_an_unknown_handle_is_not_found()
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var browser = fx.Browser();
        using var nobody = fx.Browser(subject: null);

        using var unsigned = await ConfirmAsync(nobody, "x");
        using var empty = await ConfirmAsync(browser, "");
        using var odd = await ConfirmAsync(browser, "x", "maybe");
        using var unknown = await ConfirmAsync(browser, new string('0', 32));

        unsigned.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        empty.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        odd.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await CodeOfAsync(unknown)).Should().Be("confirmation-unknown");
    }

    [Fact]
    public async Task A_proposal_the_harness_refuses_is_shown_to_nobody_and_can_never_be_redeemed()
    {
        // add_note is a write tool in the profile, and only a staged tool may propose.
        await using var fx = await new PluginFixture(services: services =>
        {
            services.RemoveAll<IPluginTool>();
            services.AddSingleton<IPluginTool>(new TestTool("add_note", (_, ctx) => ValueTask.FromResult(ctx.Stage(
                "add", "a note", "Add a note.", _ => Task.FromResult(StagedResult.Ok("added"))))));
            services.AddSingleton<IPluginTool>(new TestTool("list_notes", (_, _) => ValueTask.FromResult(PluginToolResult.Ok("x"))));
            services.AddSingleton<IPluginTool>(new TestTool("edit_note", (_, _) => ValueTask.FromResult(PluginToolResult.Ok("x"))));
            services.AddSingleton<IPluginTool>(new TestTool("clear_notes", (_, _) => ValueTask.FromResult(PluginToolResult.Ok("x"))));
        }).StartAsync();
        using var browser = fx.Browser();
        fx.Scheduler.Enqueue(Steps.Call(("add_note", """{"text":"x"}""")), Steps.Say("I could not."));

        await using var stream = await fx.TurnAsync(browser, "note x");
        var frames = await stream.ReadToEndAsync();

        frames.Select(f => f.Event).Should().NotContain("proposal");
        frames.Single(f => f.Event == "tool.result").Data.GetProperty("isError").GetBoolean().Should().BeTrue();
        fx.PluginServices.GetRequiredService<ConfirmationBook>().Count.Should().Be(0);
    }

    private static List<BrowserFrame> ParseFrames(string body)
    {
        var frames = new List<BrowserFrame>();
        foreach (var block in body.Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            string? name = null, data = null;
            foreach (var line in block.Split('\n'))
            {
                if (line.StartsWith("event: ", StringComparison.Ordinal)) name = line[7..];
                else if (line.StartsWith("data: ", StringComparison.Ordinal)) data = line[6..];
            }

            if (name is not null)
                frames.Add(new BrowserFrame(name, null, JsonDocument.Parse(data ?? "{}").RootElement.Clone()));
        }

        return frames;
    }
}
