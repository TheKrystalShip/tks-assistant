using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Acp.Tests;

/// <summary>What goes on in a session beside its assistant's words: commands, watches, sub-agents, and questions as forms.</summary>
public sealed class WorkTests
{
    private const string Forms = """{"elicitation":{"form":{}}}""";
    private const string Resume = """{"sessionId":"c1","cwd":"/work","replayFrom":{"type":"start"}}""";

    private static readonly AskedQuestion Which = new()
    {
        Question = "Which one?", Header = "Server", Options = [new QuestionOption { Label = "Alpha" }, new QuestionOption { Label = "Beta", Description = "The new one" }],
    };

    private static ShellCommandInfo Shell(bool background) => new() { Id = "sh_1", Command = "npm test", TurnId = "t1", CallId = "a", Background = background };

    private static string Printed(IEnumerable<string> lines) => string.Concat(
        lines.Select(l => Regex.Match(l, "\"terminal_output_chunk\",\"terminalId\":\"sh_1\",\"data\":\"([^\"]+)\"")).Where(m => m.Success)
            .Select(m => Encoding.UTF8.GetString(Convert.FromBase64String(Regex.Unescape(m.Groups[1].Value)))));

    private static ToolStartedFrame Started(string tool) =>
        JsonSerializer.Deserialize($$$"""{"callId":"a","tool":"{{{tool}}}","title":"{{{tool}}}","arguments":{}}""", AgentContractsJsonContext.Default.ToolStartedFrame)!;

    // ---- commands -----------------------------------------------------------------------------

    [Fact]
    public async Task A_command_is_a_terminal_of_its_call_that_prints_as_it_runs()
    {
        await using var client = new FakeClient();
        await client.OpenAsync();
        client.Harness.Begin("t1", "Test it");
        client.Harness.Publish("t1", Started("shell"));
        await client.UntilAsync("tool_call_update");
        client.Harness.Printed["sh_1"] = "one\n";
        client.Harness.Commands.Add(Shell(background: false));
        client.Harness.TellCommands();

        var lines = await client.UntilAsync("terminal_output_chunk");
        lines[0].Should().Contain("\"terminal_update\",\"terminalId\":\"sh_1\",\"command\":\"npm test\",\"capabilities\":{\"cancel\":{}}");
        lines[1].Should().Contain("\"toolCallId\":\"t1/a\",\"content\":[{\"type\":\"terminal\",\"terminalId\":\"sh_1\"}]");
        client.Harness.Printed["sh_1"] += "two\n";
        client.Harness.Commands[0] = Shell(false) with { EndedAt = DateTimeOffset.UtcNow, End = ShellEnds.Exited, ExitCode = 1 };
        client.Harness.TellCommands();
        lines.AddRange(await client.UntilAsync("exitStatus"));
        Printed(lines).Should().Be("one\ntwo\n");
        lines[^1].Should().Contain("\"exitStatus\":{\"exitCode\":1},\"capabilities\":{}");
        lines.Should().NotContain(l => l.Contains("state_update"), "the assistant waits for it, so it is no work of the background");

        client.Harness.Publish("t1", new ToolSuccessFrame { CallId = "a", Tool = "shell", Text = "one\ntwo\nExit code: 1" });
        (await client.UntilAsync("completed"))[^1].Should().Contain("\"content\":[{\"type\":\"terminal\",\"terminalId\":\"sh_1\"}],\"rawOutput\":\"one\\ntwo");
    }

    [Fact]
    public async Task What_runs_in_the_background_is_in_every_state_until_it_ends_and_is_stopped_alone()
    {
        await using var client = new FakeClient();
        await client.OpenAsync();
        client.Harness.Begin("t1", "Serve it");
        (await client.UntilAsync("state_update"))[^1].Should().Contain("\"background\":[]");
        client.Harness.Commands.Add(Shell(background: true));
        client.Harness.TellCommands();
        var listed = "\"background\":[{\"type\":\"terminal\",\"terminalId\":\"sh_1\"}]";
        (await client.UntilAsync(listed))[0].Should().Contain("terminal_update", "it is told of before it is listed");
        client.Harness.Publish("t1", new TurnFinalFrame { Text = "It serves." });
        (await client.UntilAsync("\"idle\""))[^1].Should().Contain(listed);

        client.Request(3, "terminal/cancel", """{"sessionId":"c1","terminalId":"sh_1"}""");
        (await client.ChangeAsync()).Call.Should().Be("DELETE /people/me/conversations/c1/shell/sh_1");
        await client.UntilAsync("\"id\":3,\"result\"");
        client.Request(4, "terminal/cancel", """{"sessionId":"c1","terminalId":"sh_1"}""");
        (await client.UntilAsync("\"id\":4"))[^1].Should().Contain("-32602", "it is being stopped");
        client.Request(5, "terminal/cancel", """{"sessionId":"c9","terminalId":"sh_1"}""");
        (await client.UntilAsync("\"id\":5"))[^1].Should().Contain("-32002");

        client.Harness.Commands[0] = Shell(true) with { EndedAt = DateTimeOffset.UtcNow, End = ShellEnds.StoppedByThePerson };
        client.Harness.TellCommands();
        var end = await client.UntilAsync("\"background\":[]");
        end[^2].Should().Contain("\"exitStatus\":{}");
        end[^1].Should().Contain("\"idle\",\"stopReason\":\"end_turn\"");
    }

    [Fact]
    public async Task What_the_assistant_watches_is_a_call_that_lasts()
    {
        await using var client = new FakeClient();
        await client.OpenAsync();
        client.Harness.Begin("t1", "Tell me");
        await client.UntilAsync("state_update");
        var watch = new MonitorInfo { Id = "m1", Description = "Ketchup ready", Watches = "the server's status" };
        client.Harness.Publish("person", new MonitorsUpdatedEvent { ConversationId = "c1", Monitors = [watch] });
        var lines = await client.UntilAsync("\"background\":[{\"type\":\"tool_call\",\"toolCallId\":\"monitor/m1\"}]");
        lines[0].Should().Contain("\"title\":\"Ketchup ready\"").And.Contain("in_progress").And.Contain("\"cancel\":{}");

        client.Request(3, "tool_call/cancel", """{"sessionId":"c1","toolCallId":"monitor/m1"}""");
        (await client.ChangeAsync()).Call.Should().Be("DELETE /people/me/monitors/m1");
        client.Request(4, "tool_call/cancel", """{"sessionId":"c1","toolCallId":"t1/a"}""");
        (await client.UntilAsync("\"id\":4"))[^1].Should().Contain("-32602");
        client.Harness.Publish("person", new MonitorsUpdatedEvent
        {
            ConversationId = "c1", Monitors = [watch with { EndedAt = DateTimeOffset.UtcNow, EndedBecause = "stopped by the person" }],
        });
        (await client.UntilAsync("\"background\":[]"))[^2].Should().Contain("\"status\":\"cancelled\"");
    }

    [Fact]
    public async Task A_resumed_session_tells_what_runs_after_its_history()
    {
        await using var client = new FakeClient();
        client.Harness.Conversations.Add(new ConversationInfo { Id = "c1", Title = "Old" });
        client.Harness.Commands.Add(Shell(background: true));
        client.Harness.Commands.Add(Shell(background: true) with { Id = "sh_0", EndedAt = DateTimeOffset.UtcNow });
        await client.InitializeAsync();
        client.Request(2, "session/resume", Resume);

        var lines = await client.UntilAsync("available_commands_update");
        lines.FindIndex(l => l.Contains("replay_complete")).Should().BeLessThan(lines.FindIndex(l => l.Contains("terminal_update")));
        lines.Should().NotContain(l => l.Contains("sh_0")).And.ContainSingle(l => l.Contains("\"background\":[{\"type\":\"terminal\",\"terminalId\":\"sh_1\"}]"));

        client.Request(3, "session/close", """{"sessionId":"c1"}""");
        await client.UntilAsync("\"id\":3");
        client.Harness.TellCommands();
        client.Request(4, "session/list", "{}");
        (await client.UntilAsync("\"id\":4")).Should().ContainSingle("nothing is told of a closed session, and its command runs on");
        client.Harness.Changes.Reader.TryRead(out _).Should().BeFalse();
    }

    // ---- questions ----------------------------------------------------------------------------

    private static async Task AskAsync(FakeClient client, params AskedQuestion[] questions)
    {
        client.Harness.Begin("t1", "Restart it");
        client.Harness.Publish("t1", Started("question"));
        client.Harness.Publish("t1", new QuestionFrame { CallId = "a", Questions = questions });
        client.Harness.Publish("t1", new ToolSuccessFrame { CallId = "a", Tool = "question", Text = "" });
        client.Harness.Publish("t1", new TurnFinalFrame());
        await Task.CompletedTask;
    }

    [Fact]
    public async Task A_question_is_a_form_and_what_is_filled_in_is_the_answer()
    {
        await using var client = new FakeClient();
        await client.OpenAsync(Forms);
        var port = new AskedQuestion { Question = "Which ports?", Multiple = true, Custom = false, Options = [new() { Label = "80" }, new() { Label = "443" }] };
        await AskAsync(client, Which, port);

        var lines = await client.UntilAsync("elicitation/create");
        lines[^2].Should().Contain("requires_action");
        lines.Should().NotContain(l => l.Contains("agent_message"), "the form says it");
        lines[^1].Should().Contain("\"sessionId\":\"c1\",\"toolCallId\":\"t1/a\",\"message\":\"2 questions\"")
            .And.Contain("\"q1\":{\"type\":\"string\",\"title\":\"Which one?\",\"oneOf\":[{\"const\":\"Alpha\",\"title\":\"Alpha\"},{\"const\":\"Beta\",\"title\":\"Beta\",\"description\":\"The new one\"}]}")
            .And.Contain("\"q1_own\":{\"type\":\"string\"")
            .And.Contain("\"q2\":{\"type\":\"array\",\"title\":\"Which ports?\",\"items\":{\"anyOf\":[").And.Contain("\"required\":[\"q2\"]").And.Contain("\"mode\":\"form\"");

        client.Write("""{"jsonrpc":"2.0","id":1,"result":{"action":"accept","content":{"q1_own":" Gamma ","q2":["443","8080"]}}}""");
        var (call, body) = await client.ChangeAsync();
        call.Should().Be("POST /turns");
        var sent = JsonSerializer.Deserialize(body, AgentContractsJsonContext.Default.TurnRequest)!;
        sent.Prompt.Should().BeEmpty();
        sent.Answers.Should().BeEquivalentTo(
            [new QuestionAnswer { Question = "Which one?", Header = "Server", Text = "Gamma" }, new QuestionAnswer { Question = "Which ports?", Labels = ["443"] }]);
        client.Harness.Begin("t1b", "Server: Gamma");
    }

    [Theory]
    [InlineData("""{"action":"decline"}""", "end_turn")]
    [InlineData("""{"action":"cancel"}""", "cancelled")]
    [InlineData("""{"action":"accept","content":{}}""", "end_turn")]
    public async Task A_form_that_is_not_filled_in_ends_the_wait(string result, string reason)
    {
        await using var client = new FakeClient();
        await client.OpenAsync(Forms);
        await AskAsync(client, Which);
        await client.UntilAsync("elicitation/create");
        client.Write($$"""{"jsonrpc":"2.0","id":1,"result":{{result}}}""");
        (await client.UntilAsync("\"idle\""))[^1].Should().Contain($"\"stopReason\":\"{reason}\"");
        client.Harness.Changes.Reader.TryRead(out _).Should().BeFalse();
    }

    [Fact]
    public async Task A_message_or_a_cancel_takes_the_form_back()
    {
        await using var client = new FakeClient();
        await client.OpenAsync(Forms);
        await AskAsync(client, Which);
        await client.UntilAsync("elicitation/create");
        client.Harness.Opens = "t2";
        client.Request(3, "session/prompt", """{"sessionId":"c1","prompt":[{"type":"text","text":"beta"}]}""");
        JsonSerializer.Deserialize((await client.ChangeAsync()).Body, AgentContractsJsonContext.Default.TurnRequest)!.Answers!.Single().Labels.Should().Equal("Beta");
        client.Harness.Begin("t2", "beta");
        (await client.UntilAsync("\"running\"")).Should().ContainSingle(l => l.Contains("$/cancel_request") && l.Contains("\"requestId\":1"))
            .And.Contain(l => l.Contains("user_message"));

        client.Harness.Publish("t2", new QuestionFrame { CallId = "b", Questions = [Which] });
        client.Harness.Publish("t2", new TurnFinalFrame());
        await client.UntilAsync("elicitation/create");
        client.Write("""{"jsonrpc":"2.0","method":"session/cancel","params":{"sessionId":"c1"}}""");
        (await client.UntilAsync("\"idle\"")).Should().Contain(l => l.Contains("\"requestId\":2")).And.Contain(l => l.Contains("\"stopReason\":\"cancelled\""));
    }

    [Fact]
    public async Task A_question_nobody_answered_is_asked_again_when_the_session_is_resumed()
    {
        await using var client = new FakeClient();
        client.Harness.Conversations.Add(new ConversationInfo { Id = "c1", Title = "Old" });
        client.Harness.History = """
            {"turn":{"messageId":"m1","prompt":"Restart it","outcome":"completed","tools":[{"tool":"question","questions":[{"question":"Which one?","options":[{"label":"Alpha"}]}]}]}}
            """;
        await client.InitializeAsync(Forms);
        client.Request(2, "session/resume", Resume);

        var lines = await client.UntilAsync("elicitation/create");
        lines.Should().Contain(l => l.Contains("\"id\":2")).And.NotContain(l => l.Contains("agent_message"));
        lines[^1].Should().Contain("\"message\":\"Which one?\"");
    }

    // ---- sub-agents ---------------------------------------------------------------------------

    [Fact]
    public async Task A_sub_agent_is_a_session_of_its_own_with_its_state_on_its_parent()
    {
        await using var client = new FakeClient();
        await client.OpenAsync();
        client.Harness.Begin("t1", "Look into it");
        client.Harness.Publish("t1", Started("subagent"));
        await client.UntilAsync("tool_call_update");
        var child = new SubagentInfo { Id = "k1", ParentId = "c1", Description = "Backups", State = SubagentStates.Working };
        client.Harness.Publish("person", new SubagentsUpdatedEvent { ConversationId = "c1", Subagents = [child] });
        client.Harness.Publish("person", new TurnStartedEvent
        {
            TurnId = "t9", ConversationId = "k1", Prompt = "Check the backups", StartedAt = DateTimeOffset.UtcNow.AddHours(1), Source = new InputSource { Kind = InputSources.Subagent, Id = "c1" },
        });
        client.Harness.Publish("t9", new PermissionAskedFrame { Request = new PermissionRequest { RequestId = "r1", CallId = "b", Title = "Delete one", Permission = "delete" } });

        var lines = await client.UntilAsync("session/request_permission");
        lines[0].Should().Contain("\"sessionId\":\"c1\"").And.Contain("\"subagent_update\",\"sessionId\":\"k1\",\"title\":\"Backups\",\"capabilities\":{\"cancel\":{}}");
        lines.Should().ContainSingle(l => l.Contains("\"session_message\",\"messageId\":\"t9\",\"senderSessionId\":\"c1\",\"recipientSessionId\":\"k1\"") && l.Contains("Check the backups"));
        lines.Should().Contain(l => l.Contains("\"background\":[{\"type\":\"subagent\",\"sessionId\":\"k1\"}]"));
        lines.Should().Contain(l => l.Contains("\"subagent_update\",\"sessionId\":\"k1\",\"state\":{\"state\":\"requires_action\"") || l.Contains("\"sessionId\":\"k1\",\"state\":{") && l.Contains("requires_action"));
        lines[^1].Should().Contain("\"sessionId\":\"k1\"");

        client.Harness.Publish("t1", new ToolSuccessFrame
        {
            CallId = "a", Tool = "subagent", Text = "Started", Card = JsonSerializer.SerializeToElement(child, AgentContractsJsonContext.Default.SubagentInfo),
        });
        (await client.UntilAsync("completed"))[^1].Should().Contain("{\"type\":\"session\",\"sessionId\":\"k1\"}");

        foreach (var (method, extra) in new[] { ("session/prompt", ",\"prompt\":[{\"type\":\"text\",\"text\":\"Hi\"}]"), ("session/close", ""), ("session/delete", ""), ("session/resume", ",\"cwd\":\"/work\""), ("session/set_title", ",\"title\":\"x\"") })
        {
            client.Request(7, method, $$"""{"sessionId":"k1"{{extra}}}""");
            (await client.UntilAsync("\"id\":7"))[^1].Should().Contain("-32602", method);
        }

        client.Write("""{"jsonrpc":"2.0","method":"session/cancel","params":{"sessionId":"k1"}}""");
        (await client.ChangeAsync()).Call.Should().Be("DELETE /people/me/turns/t9");
        client.Harness.Publish("t9", new TurnErrorFrame { Code = "cancelled", Message = "Stopped" });
        lines = await client.UntilAsync("\"background\":[]}}}");
        lines.Should().Contain(l => l.Contains("$/cancel_request")).And.Contain(l => l.StartsWith("""{"method":"session/update","params":{"sessionId":"k1","update":{"sessionUpdate":"state_update","state":"idle","stopReason":"cancelled"""));
    }

    [Fact]
    public async Task The_sub_agents_of_a_resumed_session_are_told_of_as_they_stand()
    {
        await using var client = new FakeClient();
        client.Harness.Conversations.Add(new ConversationInfo { Id = "c1", Title = "Old" });
        client.Harness.Subagents = """{"id":"k1","parentId":"c1","description":"Backups","state":"failed","reason":"No room"}""";
        await client.InitializeAsync();
        client.Request(2, "session/resume", Resume);
        var lines = await client.UntilAsync("\"id\":2");
        lines.Where(l => l.Contains("subagent_update")).Should().HaveCount(2);
        lines.Last(l => l.Contains("subagent_update")).Should().Contain("\"stopReason\":\"error\"").And.Contain("No room");
    }

    // ---- pictures -----------------------------------------------------------------------------

    [Fact]
    public async Task A_picture_the_assistant_drew_is_a_message_where_it_was_drawn()
    {
        await using var client = new FakeClient();
        client.Harness.Conversations.Add(new ConversationInfo { Id = "c1", Title = "Old" });
        client.Harness.History = """
            {"createdAt":"2026-01-01T10:00:00Z","turn":{"messageId":"m1","prompt":"Draw","outcome":"completed"}},{"createdAt":"2026-01-01T12:00:00Z","turn":{"messageId":"m2","prompt":"Thanks","outcome":"completed"}}
            """;
        client.Harness.Pictures.Add(new ConversationImage { Id = "i1", CreatedAt = DateTimeOffset.Parse("2026-01-01T11:00:00Z") });
        await client.InitializeAsync();
        client.Request(2, "session/resume", Resume);
        var lines = await client.UntilAsync("available_commands_update");
        var at = lines.FindIndex(l => l.Contains("\"agent_message\",\"messageId\":\"image/i1\",\"content\":[{\"type\":\"image\",\"data\":\"AQID\",\"mimeType\":\"image/png\"}]"));
        at.Should().BeGreaterThan(lines.FindIndex(l => l.Contains("Draw"))).And.BeLessThan(lines.FindIndex(l => l.Contains("Thanks")));

        client.Harness.Publish("person", new ImageReadyFrame { ConversationId = "c1", ImageId = "i2" });
        await client.UntilAsync("image/i2");
    }

    // ---- titles -------------------------------------------------------------------------------

    [Fact]
    public async Task A_title_is_given_and_told()
    {
        await using var client = new FakeClient();
        await client.OpenAsync();
        client.Request(3, "session/set_title", """{"sessionId":"c1","title":" Date parser "}""");
        (await client.ChangeAsync()).Should().Be(("PATCH /people/me/conversations/c1", "{\"title\":\"Date parser\"}"));
        (await client.UntilAsync("\"id\":3"))[^1].Should().Contain("\"result\":{\"title\":\"");
        client.Request(4, "session/set_title", """{"sessionId":"c1","title":" "}""");
        (await client.UntilAsync("\"id\":4"))[^1].Should().Contain("-32602");
        client.Request(5, "session/set_title", """{"sessionId":"c9","title":"x"}""");
        (await client.UntilAsync("\"id\":5"))[^1].Should().Contain("-32002");
    }
}
