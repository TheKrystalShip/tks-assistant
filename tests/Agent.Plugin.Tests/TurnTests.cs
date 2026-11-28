using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Llm.Models;
using TheKrystalShip.Testing;

namespace TheKrystalShip.Agent.Plugin.Tests;

public class TurnTests
{
    private static ValueTask<PluginToolResult> Ok(string text) => ValueTask.FromResult(PluginToolResult.Ok(text));

    [Fact]
    public async Task A_turn_runs_a_tool_of_the_plugin_and_the_person_sees_it_start_and_finish()
    {
        await using var fx = await new PluginFixture().StartAsync();
        fx.Scheduler.Enqueue(Steps.Call(("add_note", """{"text":"buy milk"}""")), Steps.Say("Saved it."));

        await using var stream = await fx.TurnAsync(fx.Browser(), "note: buy milk");
        var frames = await stream.ReadToEndAsync();

        frames.Select(f => f.Event).Should().ContainInOrder("turn.admitted", "tool.started", "tool.success", "text.delta", "turn.final");
        frames.Select(f => f.Event).Should().NotContain(["tool.called", "verify.called", "heartbeat"]);

        var start = frames.Single(f => f.Event == "tool.started");
        start.Str("tool").Should().Be("add_note");
        start.Data.GetProperty("arguments").GetProperty("text").GetString().Should().Be("buy milk");
        start.Str("title").Should().Be("Note \"buy milk\"");
        start.Str("class").Should().Be("write");
        var result = frames.Single(f => f.Event == "tool.success");
        result.Str("callId").Should().Be(start.Str("callId"));
        result.Str("text").Should().Be("Saved note 1.");
        result.Str("outcome").Should().Be("note 1");
        result.Data.GetProperty("card").GetProperty("count").GetInt32().Should().Be(1);
        result.Data.GetProperty("durationMs").GetInt64().Should().BeGreaterThanOrEqualTo(0);

        var done = frames.Last();
        done.Event.Should().Be("turn.final");
        done.Str("text").Should().Be("Saved it.");
        done.Data.GetProperty("recordId").GetInt64().Should().BeGreaterThan(0);

        frames.All(f => f.Id is not null).Should().BeTrue();
        frames.Select(f => f.Id!.Value).Should().BeInAscendingOrder();
        frames.All(f => f.Data.GetProperty("type").GetString() == f.Event).Should().BeTrue();
        fx.Notes.Of("u1").Should().Equal("buy milk");

        var toolMessage = fx.Scheduler.Requests.Last().Messages.Single(m => m.Role == LlmRole.Tool);
        toolMessage.Content.Should().Be("Saved note 1.");
    }

    [Fact]
    public async Task A_tool_the_harness_runs_itself_is_shown_starting_too()
    {
        await using var fx = await new PluginFixture().StartAsync();
        fx.Scheduler.Enqueue(Steps.Call(("forget", """{"text":"milk"}""")), Steps.Say("Nothing saved."));

        await using var stream = await fx.TurnAsync(fx.Browser(), "what about milk?");
        var frames = await stream.ReadToEndAsync();

        var start = frames.Single(f => f.Event == "tool.started");
        start.Str("tool").Should().Be("forget");
        start.Str("title").Should().Be("Forget");
        frames.Single(f => f.Event == "tool.success").Str("callId").Should().Be(start.Str("callId"));
    }

    [Fact]
    public async Task The_plugins_principal_reaches_the_tool_which_refuses_what_the_person_lacks()
    {
        await using var fx = await new PluginFixture().StartAsync();
        fx.Scheduler.Enqueue(Steps.Call(("add_note", """{"text":"x"}""")), Steps.Say("I could not."));

        await using var stream = await fx.TurnAsync(fx.Browser(role: "reader"), "note x");
        var frames = await stream.ReadToEndAsync();

        var result = frames.Single(f => f.Event == "tool.failed");
        result.Str("text").Should().Contain("may read notes but not write them");
        fx.Notes.Of("u1").Should().BeEmpty();
    }

    [Fact]
    public async Task The_plugins_live_context_reaches_the_model_after_the_conversation()
    {
        await using var fx = await new PluginFixture().StartAsync();
        fx.Notes.Add("u1", "an old note");
        fx.Scheduler.Enqueue(Steps.Say("Hello."));

        await using var stream = await fx.TurnAsync(fx.Browser(), "hi");
        await stream.ReadToEndAsync();

        var last = fx.Scheduler.Requests.Single().Messages.Last(m => m.Role == LlmRole.User).Content;
        last.Should().Contain("""<context name="notebook">""").And.Contain("1 notes");
    }

    [Fact]
    public async Task A_slow_tool_reports_progress_which_the_person_sees_before_its_result()
    {
        await using var fx = await new PluginFixture(extraTools: true, services: ExtraHandlers(new TestTool("import_notes", async (_, ctx) =>
        {
            await ctx.ReportProgressAsync("reading the file");
            await ctx.ReportProgressAsync("filing 3 notes");
            return PluginToolResult.Ok("Imported 3 notes.");
        }))).StartAsync();
        fx.Scheduler.Enqueue(Steps.Call(("import_notes", "{}")), Steps.Say("Imported."));

        await using var stream = await fx.TurnAsync(fx.Browser(), "import");
        var frames = await stream.ReadToEndAsync();

        var progress = frames.Where(f => f.Event == "tool.progress").ToList();
        progress.Select(f => f.Str("text")).Should().Equal("reading the file", "filing 3 notes");
        progress.All(f => f.Str("tool") == "import_notes").Should().BeTrue();
        frames.Select(f => f.Event).Should().ContainInOrder("tool.started", "tool.progress", "tool.progress", "tool.success", "turn.final");
    }

    [Fact]
    public async Task A_tool_that_throws_becomes_an_error_result_naming_the_tool_and_the_turn_goes_on()
    {
        await using var fx = await new PluginFixture(extraTools: true, services: ExtraHandlers(new TestTool(
            "explode", (_, _) => throw new InvalidOperationException("secret detail")))).StartAsync();
        fx.Scheduler.Enqueue(Steps.Call(("explode", "{}")), Steps.Say("That failed."));

        await using var stream = await fx.TurnAsync(fx.Browser(), "boom");
        var frames = await stream.ReadToEndAsync();

        var result = frames.Single(f => f.Event == "tool.failed");
        result.Str("text").Should().Be("Failed: nothing was done.\nThe explode tool failed unexpectedly.");
        frames.Last().Event.Should().Be("turn.final");
        fx.Scheduler.Requests.Last().Messages.Single(m => m.Role == LlmRole.Tool).Content
            .Should().Contain("explode").And.NotContain("secret detail");
    }

    [Fact]
    public async Task Cancelling_the_turn_cancels_the_tool_that_is_running()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fx = await new PluginFixture(extraTools: true, services: ExtraHandlers(new TestTool("slow", async (_, ctx) =>
        {
            started.SetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, ctx.CancellationToken);
            }
            catch (OperationCanceledException)
            {
                cancelled.SetResult();
                throw;
            }

            return PluginToolResult.Ok("never");
        }))).StartAsync();
        fx.Scheduler.Enqueue(Steps.Call(("slow", "{}")));

        using var browser = fx.Browser();
        await using var stream = await fx.TurnAsync(browser, "wait");
        var (started1, before) = await stream.UntilAsync("tool.started");
        var turnId = before.Single(f => f.Event == "turn.admitted").Str("turnId");
        started1.Str("tool").Should().Be("slow");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var cancel = await browser.DeleteAsync($"/assistant/turns/{turnId}");

        cancel.StatusCode.Should().Be(HttpStatusCode.NoContent);
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var rest = await stream.ReadToEndAsync();
        rest.Last().Event.Should().Be("turn.error");
        rest.Last().Str("code").Should().Be("cancelled");
    }

    [Fact]
    public async Task A_reply_rejected_on_review_is_taken_back_with_a_text_reset_and_left_out_of_done()
    {
        await using var fx = await new PluginFixture().StartAsync();
        fx.Scheduler.Enqueue(Steps.Say("I archived your notes."), Steps.Say("Nothing is archived yet."));

        await using var stream = await fx.TurnAsync(fx.Browser(), "archive my notes");
        var frames = await stream.ReadToEndAsync();

        var events = frames.Select(f => f.Event).ToList();
        events.Should().ContainInOrder("text.delta", "text.reset", "text.delta", "turn.final");
        var reset = events.IndexOf("text.reset");
        string.Concat(frames.Skip(reset).Where(f => f.Event == "text.delta").Select(f => f.Str("text")))
            .Should().Be("Nothing is archived yet.");
        frames.Last().Str("text").Should().Be("Nothing is archived yet.");
    }

    [Fact]
    public async Task A_person_who_reconnects_is_replayed_what_they_missed()
    {
        await using var fx = await new PluginFixture().StartAsync();
        fx.Scheduler.Enqueue(Steps.Say("Hello there!", pieces: 2));
        using var browser = fx.Browser();
        string turnId;
        await using (var stream = await fx.TurnAsync(browser, "hi"))
        {
            var frames = await stream.ReadToEndAsync();
            turnId = frames[0].Str("turnId")!;
            frames.Select(f => f.Event).Should().Equal("turn.admitted", "text.delta", "text.delta", "step.ended", "turn.final");
        }

        await using var again = await Reattach(browser, turnId, after: 1);
        var replayed = await again.ReadToEndAsync();
        replayed.Select(f => f.Event).Should().Equal("text.delta", "text.delta", "step.ended", "turn.final");
        replayed.Last().Str("text").Should().Be("Hello there!");
        replayed.Select(f => f.Id!.Value).Should().BeInAscendingOrder().And.OnlyHaveUniqueItems().And.NotContain(1);

        await using var whole = await Reattach(browser, turnId, after: 0);
        (await whole.ReadToEndAsync()).First().Event.Should().Be("turn.admitted");
    }

    [Fact]
    public async Task Another_person_cannot_reattach_to_or_cancel_a_turn()
    {
        await using var fx = await new PluginFixture().StartAsync();
        fx.Scheduler.Enqueue(Steps.Say("Hello."));
        string turnId;
        await using (var stream = await fx.TurnAsync(fx.Browser(), "hi"))
            turnId = (await stream.ReadToEndAsync())[0].Str("turnId")!;

        using var other = fx.Browser("u2", "Ben");
        (await other.GetAsync($"/assistant/turns/{turnId}/events")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await other.DeleteAsync($"/assistant/turns/{turnId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_message_id_used_again_attaches_to_the_turn_and_runs_no_second_one()
    {
        await using var fx = await new PluginFixture().StartAsync();
        fx.Scheduler.Enqueue(Steps.Call(("add_note", """{"text":"once"}""")), Steps.Say("Saved."));
        using var browser = fx.Browser();

        await using (var first = await fx.TurnAsync(browser, "note once", messageId: "m-1"))
            (await first.ReadToEndAsync()).Last().Event.Should().Be("turn.final");
        await using var second = await fx.TurnAsync(browser, "note once", messageId: "m-1");
        var replay = await second.ReadToEndAsync();

        replay.Last().Str("text").Should().Be("Saved.");
        fx.Notes.Of("u1").Should().Equal("once");
        fx.Scheduler.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_restarted_plugin_given_the_same_message_id_runs_only_the_call_still_pending()
    {
        var aStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bRuns = 0;
        await using var fx = await new PluginFixture(extraTools: true, services: ExtraHandlers(new TestTool("slow", async (_, ctx) =>
        {
            aStarted.TrySetResult();
            await Task.Delay(Timeout.Infinite, ctx.CancellationToken);
            return PluginToolResult.Ok("never");
        }))).StartAsync();
        fx.Scheduler.Enqueue(Steps.Call(("add_note", """{"text":"once"}"""), ("slow", "{}")), Steps.Say("Done."));

        await using var first = await fx.TurnAsync(fx.Browser(), "go", messageId: "m-r");
        var turnId = (await first.NextAsync())!.Str("turnId")!;
        await aStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Eventually.Holds(
            async () => (await fx.Harness.PendingAsync(turnId)).Calls.Count == 1, "the answered call leaves the pending list");

        fx.Notes.Of("u1").Should().Equal("once");

        // The second process knows nothing of the first one's calls; the harness is the only memory.
        var restarted = await fx.RestartedPluginAsync(ExtraHandlers(new TestTool("slow", (_, _) =>
        {
            Interlocked.Increment(ref bRuns);
            return Ok("b answered");
        })));
        using var browser = PluginFixture.BrowserOf(restarted);
        await using var retry = await BrowserSse.OpenAsync(browser, new HttpRequestMessage(HttpMethod.Post, "/assistant/turn")
        {
            Content = new StringContent("""{"prompt":"go","conversationId":"c1","messageId":"m-r"}""", Encoding.UTF8, "application/json"),
            Headers = { Accept = { new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("text/event-stream") } },
        });
        var frames = await retry.ReadToEndAsync();

        frames.Last().Event.Should().Be("turn.final");
        bRuns.Should().Be(1);
        restarted.Services.GetRequiredService<Notes.NoteBook>().Of("u1").Should().BeEmpty();
        fx.Notes.Of("u1").Should().Equal("once");
    }

    [Fact]
    public async Task When_the_harness_cannot_say_what_is_pending_a_tool_that_may_not_replay_is_refused()
    {
        var runs = 0;
        await using var fx = await new PluginFixture(extraTools: true, services: ExtraHandlers(new TestTool("guarded", (_, _) =>
        {
            Interlocked.Increment(ref runs);
            return Ok("ran");
        }))).StartAsync();
        fx.Gate.FailPending = true;
        fx.Scheduler.Enqueue(Steps.Call(("guarded", "{}")), Steps.Say("Could not."));

        await using var stream = await fx.TurnAsync(fx.Browser(), "do it");
        var frames = await stream.ReadToEndAsync();

        runs.Should().Be(0);
        var result = frames.Single(f => f.Event == "tool.failed");
        result.Str("text").Should().Contain("guarded").And.Contain("not run");
        frames.Last().Event.Should().Be("turn.final");
    }

    [Fact]
    public async Task When_the_harness_cannot_say_what_is_pending_a_tool_that_may_replay_still_runs()
    {
        var runs = 0;
        await using var fx = await new PluginFixture(extraTools: true, services: ExtraHandlers(new TestTool("import_notes", (_, _) =>
        {
            Interlocked.Increment(ref runs);
            return Ok("ran");
        }))).StartAsync();
        fx.Gate.FailPending = true;
        fx.Scheduler.Enqueue(Steps.Call(("import_notes", "{}")), Steps.Say("Done."));

        await using var stream = await fx.TurnAsync(fx.Browser(), "import");
        var frames = await stream.ReadToEndAsync();

        runs.Should().Be(1);
        frames.Single(f => f.Event == "tool.success").Str("text").Should().Be("ran");
    }

    [Fact]
    public async Task A_call_is_claimed_once_per_process()
    {
        await using var fx = await new PluginFixture().StartAsync();
        var turns = fx.PluginServices.GetRequiredService<PluginTurns>();

        turns.TryBegin("t_1", "tc_0").Should().BeTrue();
        turns.TryBegin("t_1", "tc_0").Should().BeFalse();
        turns.TryBegin("t_1", "tc_1").Should().BeTrue();
        turns.TryBegin("t_2", "tc_0").Should().BeTrue();
    }

    [Fact]
    public async Task A_caller_that_does_not_stream_gets_one_answer()
    {
        await using var fx = await new PluginFixture().StartAsync();
        fx.Scheduler.Enqueue(Steps.Say("Hello."));
        using var browser = fx.Browser();

        var response = await browser.PostAsync(
            "/assistant/turn", new StringContent("""{"prompt":"hi","conversationId":"c1"}""", Encoding.UTF8, "application/json"));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var answer = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        answer.GetProperty("text").GetString().Should().Be("Hello.");
        answer.GetProperty("turnId").GetInt64().Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task A_turn_needs_a_signed_in_person_and_a_prompt()
    {
        await using var fx = await new PluginFixture().StartAsync();

        using var nobody = fx.Browser(subject: null);
        var refused = await nobody.PostAsync("/assistant/turn", new StringContent("""{"prompt":"hi"}""", Encoding.UTF8, "application/json"));
        refused.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        using var browser = fx.Browser();
        var empty = await browser.PostAsync("/assistant/turn", new StringContent("{}", Encoding.UTF8, "application/json"));
        empty.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await empty.Content.ReadAsStringAsync()).Should().Contain("prompt is required");
    }

    [Fact]
    public async Task The_skills_are_listed_by_name_and_description_without_their_instructions()
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var browser = fx.Browser();

        var skills = JsonDocument.Parse(await browser.GetStringAsync("/assistant/skills")).RootElement.GetProperty("skills");

        skills.GetArrayLength().Should().Be(1);
        skills[0].GetProperty("name").GetString().Should().Be("note-style");
        skills[0].GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();
        skills[0].TryGetProperty("body", out _).Should().BeFalse();
    }

    [Fact]
    public async Task The_tool_catalog_lists_each_tool_with_its_parameters()
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var browser = fx.Browser();

        var tools = JsonDocument.Parse(await browser.GetStringAsync("/assistant/tools")).RootElement.GetProperty("tools");

        tools.GetArrayLength().Should().Be(4);
        var add = tools[0];
        add.GetProperty("name").GetString().Should().Be("add_note");
        add.GetProperty("class").GetString().Should().Be("write");
        var text = add.GetProperty("parameters")[0];
        text.GetProperty("name").GetString().Should().Be("text");
        text.GetProperty("required").GetBoolean().Should().BeTrue();
        text.GetProperty("type").GetString().Should().Be("string");
        tools[2].GetProperty("parameters").GetArrayLength().Should().Be(0);
    }

    // The extra catalog (PluginFixture.ExtraTools) lists three tools; the ones a test does not exercise
    // still need a handler.
    private static Action<IServiceCollection> ExtraHandlers(IPluginTool tool) => services =>
    {
        foreach (var name in new[] { "explode", "slow", "import_notes", "guarded" }.Where(n => n != tool.Name))
            services.AddSingleton<IPluginTool>(new TestTool(name, (_, _) => Ok("unused")));
        services.AddSingleton(tool);
    };

    private static Task<BrowserSse> Reattach(HttpClient browser, string turnId, long after) =>
        BrowserSse.OpenAsync(
            browser, new HttpRequestMessage(HttpMethod.Get, $"/assistant/turns/{turnId}/events?after={after}"));

    [Fact]
    public async Task A_caller_waiting_for_a_buffered_reply_that_goes_away_leaves_the_turn_running_to_its_end()
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var browser = fx.Browser();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fx.Scheduler.Enqueue(Steps.SayAfter(release.Task, "Done after you left."));

        using (var leaving = new CancellationTokenSource())
        {
            var waiting = browser.PostAsync(
                "/assistant/turn",
                new StringContent("""{"prompt":"go","conversationId":"c1","messageId":"m-b"}""", Encoding.UTF8, "application/json"),
                leaving.Token);
            await fx.Scheduler.WaitForRequestsAsync(1);
            await leaving.CancelAsync();
            await FluentActions.Awaiting(() => waiting).Should().ThrowAsync<OperationCanceledException>();
        }

        release.SetResult();
        await Eventually.Holds(async () =>
        {
            var history = await browser.GetStringAsync("/assistant/conversations/c1");
            return history.Contains("Done after you left.", StringComparison.Ordinal);
        }, "the reply lands in the conversation");
    }
}
