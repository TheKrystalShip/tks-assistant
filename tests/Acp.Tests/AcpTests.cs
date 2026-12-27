using System.Text.Json;
using System.Text.RegularExpressions;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Acp.Tests;

public sealed class AcpTests
{
    private const string Prompt = """{"sessionId":"c1","prompt":[{"type":"text","text":"Hello"}]}""";
    private const string Resume = """{"sessionId":"c1","cwd":"/work","replayFrom":{"type":"start"}}""";

    private static string Idle(string reason) => $"\"state\":\"idle\",\"stopReason\":\"{reason}\"";

    private static string Kinds(IEnumerable<string> lines) =>
        string.Join(' ', lines.Select(l => Regex.Match(l, "\"sessionUpdate\":\"(\\w+)\"") is { Success: true } m ? m.Groups[1].Value : "answer"));

    [Theory]
    [InlineData("""{"protocolVersion":1}""", """code":-32022,"message":"Unsupported protocol version","data":{"requested":1,"supported":[2]}""")]
    [InlineData("""{"protocolVersion":"2"}""", """code":-32602,""")]
    [InlineData("""{"protocolVersion":3,"info":7}""", """result":{"protocolVersion":2,""")]
    public async Task The_version_is_agreed_first(string parameters, string answer)
    {
        await using var client = new FakeClient();
        client.Request(1, "session/list", "{}");
        (await client.UntilAsync("\"id\":1")).Should().ContainSingle().Which.Should().Contain("-32600");

        client.Request(2, "initialize", parameters);
        (await client.UntilAsync("\"id\":2")).Should().ContainSingle().Which.Should().Contain(answer);
    }

    [Fact]
    public async Task A_turn_is_shown_as_it_is_written()
    {
        await using var client = new FakeClient();
        await client.OpenAsync();
        client.Request(3, "session/prompt", Prompt);
        client.Harness.Begin("t1", "Hello");
        client.Harness.Publish("t1", new TextDeltaFrame { Text = "Wait" });
        client.Harness.Publish("t1", JsonSerializer.Deserialize(
            """{"callId":"a","tool":"what_time","arguments":{},"title":"Reads the clock","class":"read"}""", AgentContractsJsonContext.Default.ToolStartedFrame)!);
        client.Harness.Publish("t1", new ToolSuccessFrame { CallId = "a", Tool = "what_time", Text = "Noon" });
        client.Harness.Publish("t1", new TextDeltaFrame { Text = "It is noon." });
        client.Harness.Publish("t1", new TurnFinalFrame { Text = "Wait It is noon." });

        var lines = await client.UntilAsync(Idle("end_turn"));
        var id = Regex.Match(lines.Single(l => l.Contains("\"id\":3")), "\"messageId\":\"(\\w+)\"").Groups[1].Value;
        lines.RemoveAll(l => l.Contains("\"id\":3"));
        Kinds(lines).Should().Be("user_message state_update agent_message_chunk tool_call_update tool_call_update agent_message_chunk state_update");
        lines[0].Should().Contain($"\"messageId\":\"{id}\"").And.Contain("Hello");
        lines[3].Should().Contain("\"title\":\"Reads the clock\",\"kind\":\"read\",\"status\":\"in_progress\"");
        lines[2].Should().Contain($"\"{id}/1\"");
        lines[5].Should().Contain($"\"{id}/2\"", "words after a tool call are a message of their own");
    }

    [Fact]
    public async Task Our_own_client_is_told_the_harness_s_names_for_what_it_shows()
    {
        await using var client = new FakeClient();
        client.Request(1, "initialize", """{"protocolVersion":2,"info":{"name":"page","version":"1"},"capabilities":{},"_meta":{"thekrystalship.com/files":true}}""");
        await client.UntilAsync("\"id\":1");
        client.Request(2, "session/new", """{"cwd":"/","_meta":{"thekrystalship.com/sessionId":"c1"}}""");
        await client.UntilAsync("available_commands_update");
        (await client.ChangeAsync()).Body.Should().Be("""{"conversationId":"c1"}""");

        client.Request(3, "session/prompt", """{"sessionId":"c1","prompt":[{"type":"text","text":"Look"},{"type":"resource_link","name":"a.png","uri":"tks-file:f%201"}]}""");
        (await client.ChangeAsync()).Body.Should().Contain("\"attachments\":[\"f 1\"]").And.Contain("\"prompt\":\"Look\"", "a file the harness holds is no words of the message");
        client.Harness.Begin("t1", "Look");
        client.Harness.Publish("t1", new InputDeliveredFrame { MessageId = "m2", InputId = "i2", Text = "And this" });
        client.Harness.Publish("t1", new PermissionAskedFrame { Request = new PermissionRequest { RequestId = "r1", CallId = "a", Tool = "shell", Permission = "shell", Title = "Run it" } });

        var lines = await client.UntilAsync("session/request_permission");
        lines.Single(l => l.Contains("Look")).Should().Contain("\"_meta\":{\"thekrystalship.com/turnId\":\"t1\"}").And.Contain("tks-file:f%201");
        var opened = Regex.Match(lines.Single(l => l.Contains("\"id\":3")), "\"messageId\":\"(\\w+)\"").Groups[1].Value;
        lines.Single(l => l.Contains("And this")).Should().Contain($"\"_meta\":{{\"thekrystalship.com/steers\":\"{opened}\"}}");
        lines[^1].Should().Contain("\"_meta\":{\"thekrystalship.com/requestId\":\"r1\"}");
    }

    [Fact]
    public async Task A_reply_that_is_taken_back_is_emptied_and_written_again()
    {
        await using var client = new FakeClient();
        await client.OpenAsync();
        client.Harness.Begin("t1", "Hello");
        client.Harness.Publish("t1", new TextDeltaFrame { Text = "Wrong" });
        client.Harness.Publish("t1", new TextResetFrame());
        client.Harness.Publish("t1", new TextDeltaFrame { Text = "Right" });

        var lines = await client.UntilAsync("Right");
        lines[^2].Should().Contain("\"agent_message\",\"messageId\":\"t1/1\",\"content\":[]");
        lines[^1].Should().Contain("\"messageId\":\"t1/2\"");
    }

    [Fact]
    public async Task A_connection_that_breaks_loses_and_repeats_nothing()
    {
        await using var client = new FakeClient();
        await client.OpenAsync();
        client.Harness.Begin("t1", "Hello");
        client.Harness.Publish("t1", new TextDeltaFrame { Text = "One" });
        await client.UntilAsync("One");
        client.Harness.Break("t1");
        client.Harness.Publish("t1", new TextDeltaFrame { Text = "Two" });
        (await client.UntilAsync("Two")).Should().ContainSingle();
    }

    [Fact]
    public async Task A_held_message_is_answered_once_its_turn_begins()
    {
        await using var client = new FakeClient();
        await client.OpenAsync();
        client.Harness.Opens = null;
        client.Harness.Begin("t1", "First");
        await client.UntilAsync("\"running\"");
        client.Request(3, "session/prompt", Prompt);
        (await client.ChangeAsync()).Call.Should().Be("POST /turns");

        client.Harness.Publish("t1", new TurnFinalFrame { Text = "Done" });
        (await client.UntilAsync(Idle("end_turn"))).Should().NotContain(l => l.Contains("\"id\":3"));
        client.Harness.Release("t2");
        client.Harness.Publish("t2", new TurnFinalFrame { Text = "Done" });
        var lines = await client.UntilAsync(Idle("end_turn"));
        lines.Should().ContainSingle(l => l.Contains("\"id\":3") && l.Contains("\"messageId\":\"acp_"));
        lines.Should().ContainSingle(l => l.Contains("user_message") && l.Contains("Hello") && l.Contains("\"messageId\":\"acp_"));
    }

    [Fact]
    public async Task A_cancel_stops_the_turn_and_takes_back_what_waits()
    {
        await using var client = new FakeClient();
        await client.OpenAsync();
        client.Harness.Opens = null;
        client.Harness.Begin("t1", "First");
        await client.UntilAsync("\"running\"");
        client.Request(3, "session/prompt", Prompt);
        await client.ChangeAsync();
        client.Write("""{"jsonrpc":"2.0","method":"session/cancel","params":{"sessionId":"c1"}}""");

        List<string> calls = [(await client.ChangeAsync()).Call, (await client.ChangeAsync()).Call];
        calls.Should().BeEquivalentTo("DELETE /people/me/conversations/c1/inbox/in1", "DELETE /people/me/turns/t1");
        client.Harness.Release(null);
        client.Harness.Publish("t1", new TurnErrorFrame { Code = "cancelled", Message = "Stopped" });
        var lines = await client.UntilAsync(Idle("cancelled"));
        if (!lines.Any(l => l.Contains("\"id\":3")))
            lines.AddRange(await client.UntilAsync("\"id\":3"));
        lines.Single(l => l.Contains("\"id\":3")).Should().Contain("-32800");
        lines.Should().NotContain(l => l.Contains("Hello"));
    }

    [Fact]
    public async Task One_waiting_message_is_taken_back_while_the_turn_goes_on()
    {
        await using var client = new FakeClient();
        await client.OpenAsync();
        client.Harness.Opens = null;
        client.Harness.Begin("t1", "First");
        await client.UntilAsync("\"running\"");
        client.Request(3, "session/prompt", Prompt);
        await client.ChangeAsync();
        // The answer to a message after it says that the first is known to wait.
        client.Harness.Opens = "t2";
        client.Request(4, "session/prompt", Prompt);
        await client.UntilAsync("\"id\":4");
        await client.ChangeAsync();

        client.Write("""{"jsonrpc":"2.0","method":"$/cancel_request","params":{"requestId":3}}""");
        (await client.ChangeAsync()).Call.Should().Be("DELETE /people/me/conversations/c1/inbox/in1");
        client.Harness.Release(null);
        (await client.UntilAsync("\"id\":3"))[^1].Should().Contain("-32800");
    }

    [Theory]
    [InlineData("""{"outcome":{"outcome":"selected","optionId":"once"}}""", "once")]
    [InlineData("""{"outcome":{"outcome":"selected","optionId":"always"}}""", "always")]
    [InlineData("""{"outcome":{"outcome":"selected","optionId":"sure"}}""", "reject")]
    [InlineData("""{"outcome":{"outcome":"cancelled"}}""", "reject")]
    public async Task Only_an_option_that_was_offered_allows(string result, string reply)
    {
        await using var client = new FakeClient();
        await client.OpenAsync();
        client.Harness.Begin("t1", "Stop it");
        client.Harness.Publish("t1", Ask());
        var asked = (await client.UntilAsync("request_permission"))[^1];
        asked.Should().Contain("\"allow_once\"").And.Contain("Always allow server: stop").And.Contain("\"reject_once\"");

        client.Write($$"""{"jsonrpc":"2.0","id":1,"result":{{result}}}""");
        var (call, body) = await client.ChangeAsync();
        call.Should().Be("POST /people/me/turns/t1/permissions/p1");
        body.Should().Contain($"\"reply\":\"{reply}\"");

        client.Harness.Publish("t1", new PermissionRepliedFrame { RequestId = "p1", Reply = reply });
        (await client.UntilAsync("\"running\"")).Should().NotContain(l => l.Contains("cancel_request"));
    }

    [Fact]
    public async Task An_ask_that_is_always_put_is_not_allowed_for_good_and_one_answered_elsewhere_is_withdrawn()
    {
        await using var client = new FakeClient();
        await client.OpenAsync();
        client.Harness.Begin("t1", "Stop it");
        client.Harness.Publish("t1", Ask(rule: "delete"));
        (await client.UntilAsync("request_permission"))[^1].Should().NotContain("allow_always");
        client.Harness.Publish("t1", new PermissionRepliedFrame { RequestId = "p1", Reply = "once" });
        (await client.UntilAsync("\"running\"")).Should().ContainSingle(l => l.Contains("""cancel_request","params":{"requestId":1}"""));
    }

    private static PermissionAskedFrame Ask(string? rule = null) => new()
    {
        Request = new PermissionRequest { RequestId = "p1", CallId = "a", Permission = "server", Always = ["stop"], Title = "Stop the server?", Rule = rule },
    };

    [Fact]
    public async Task The_history_is_replayed_and_a_message_it_holds_is_not_sent_again()
    {
        await using var client = new FakeClient();
        await client.OpenAsync();
        client.Request(3, "session/prompt", Prompt.Replace("}]}", "}],\"idempotencyKey\":\"k\"}"));
        var id = Regex.Match((await client.UntilAsync("\"id\":3"))[^1], "\"messageId\":\"(\\w+)\"").Groups[1].Value;

        await using var later = new FakeClient();
        later.Harness.Conversations.Add(new ConversationInfo { Id = "c1", Title = "Greetings" });
        // The person's events hold the turn's start, from before the session was opened.
        later.Harness.Begin("t1", "Hello", DateTimeOffset.UtcNow.AddHours(-1));
        later.Harness.History = $$$"""
            {"kind":"turn","turn":{"prompt":"Hello","messageId":"{{{id}}}","outcome":"ok","thinking":"Hm","final":"Hi",
             "tools":[{"tool":"what_time","arguments":{},"summary":"Noon"}],"steers":[{"text":"Quick","messageId":"s1","after":1}]}}
            """;
        await later.InitializeAsync();
        later.Request(2, "session/resume", Resume);
        var lines = await later.UntilAsync("\"id\":2");
        Kinds(lines).Should().Be(
            "user_message agent_thought tool_call_update user_message agent_message replay_complete session_info_update state_update answer");
        lines[0].Should().Contain($"\"messageId\":\"{id}\"");
        lines[^2].Should().Contain("\"state\":\"idle\"");

        await later.UntilAsync("available_commands_update");
        later.Request(3, "session/prompt", Prompt.Replace("}]}", "}],\"idempotencyKey\":\"k\"}"));
        (await later.UntilAsync("\"id\":3")).Should().ContainSingle().Which.Should().Contain($"\"messageId\":\"{id}\"");
        later.Harness.Changes.Reader.TryRead(out _).Should().BeFalse();
    }

    [Fact]
    public async Task An_answer_of_the_harness_that_cannot_be_read_is_an_error_of_the_request()
    {
        await using var client = new FakeClient();
        client.Harness.Conversations.Add(new ConversationInfo { Id = "c1" });
        client.Harness.History = "7";
        await client.InitializeAsync();
        client.Request(2, "session/resume", Resume);
        (await client.UntilAsync("\"id\":2")).Should().ContainSingle().Which.Should().Contain("-32603");
        client.Request(3, "session/list", "{}");
        (await client.UntilAsync("\"id\":3"))[0].Should().Contain("\"cwd\":\"/home/me\"");
    }

    [Fact]
    public async Task A_turn_that_runs_is_shown_after_the_resume()
    {
        await using var client = new FakeClient();
        client.Harness.Conversations.Add(new ConversationInfo { Id = "c1", Title = "Greetings" });
        client.Harness.Running.Add(new RunningTurn { TurnId = "t1", ConversationId = "c1", Prompt = "Hello" });
        client.Harness.History = """{"kind":"turn","turn":{"prompt":"Hello","messageId":"m1","outcome":"unfinished"}}""";
        client.Harness.Publish("t1", new TextDeltaFrame { Text = "So far" });
        await client.InitializeAsync();
        client.Request(2, "session/resume", Resume);
        var lines = await client.UntilAsync("\"id\":2");
        Kinds(lines).Should().Be("replay_complete session_info_update state_update answer");
        lines[2].Should().Contain("\"running\"");
        await client.UntilAsync("available_commands_update");
        (await client.UntilAsync("So far"))[0].Should().Contain("\"user_message\",\"messageId\":\"m1\"");
    }

    [Fact]
    public async Task A_question_is_answered_by_the_next_message()
    {
        await using var client = new FakeClient();
        await client.OpenAsync();
        client.Harness.Begin("t1", "Hello");
        client.Harness.Publish("t1", new QuestionFrame { CallId = "q", Questions = [new AskedQuestion { Question = "Which?", Options = [new() { Label = "Red" }, new() { Label = "Blue" }] }] });
        client.Harness.Publish("t1", new TurnFinalFrame());
        (await client.UntilAsync(Idle("end_turn"))).Should().Contain(l => l.Contains("Which?") && l.Contains("- Red"));

        client.Request(3, "session/prompt", Prompt.Replace("Hello", "blue"));
        (await client.ChangeAsync()).Body.Should().Contain("""
            "answers":[{"question":"Which?","labels":["Blue"]}]
            """.Trim());
    }

    [Fact]
    public async Task A_close_is_answered_after_the_work_has_stopped()
    {
        await using var client = new FakeClient();
        await client.OpenAsync();
        client.Request(3, "session/prompt", Prompt);
        await client.UntilAsync("\"id\":3");
        await client.ChangeAsync();
        // The turn is admitted, and the person's events have not told of it.
        client.Request(4, "session/close", """{"sessionId":"c1"}""");
        (await client.ChangeAsync()).Call.Should().Be("DELETE /people/me/turns/t1");
        client.Harness.Begin("t1", "Hello");
        client.Harness.Publish("t1", new TurnErrorFrame { Code = "cancelled" });
        var lines = await client.UntilAsync("\"id\":4");
        lines.Should().ContainSingle(l => l.Contains(Idle("cancelled")));
        client.Request(5, "session/prompt", Prompt);
        (await client.UntilAsync("\"id\":5"))[0].Should().Contain("-32002").And.Contain("\"data\":{\"sessionId\":\"c1\"}");
    }

    [Theory]
    [InlineData("a\nb\nc\n", "a\nB\nc\n", 10, "modify", "--- a//w/server.cfg\n+++ b//w/server.cfg\n@@ -10,3 +10,3 @@\n a\n-b\n+B\n c\n")]
    [InlineData("1\n2\n3\n4\n5\nx\ny", "1\n2\n3\n4\n5\nx\nnew\ny", 1, "modify", "--- a//w/server.cfg\n+++ b//w/server.cfg\n@@ -4,4 +4,5 @@\n 4\n 5\n x\n+new\n y\n")]
    [InlineData("", "one\ntwo\n", null, "add", "--- /dev/null\n+++ b//w/server.cfg\n@@ -0,0 +1,2 @@\n+one\n+two\n")]
    public void An_ask_carries_what_an_edit_changes_as_a_patch(string before, string after, int? line, string operation, string patch)
    {
        var diff = (ToolDiff)ShownTurn.Diff([new ChangeEdit { Path = "/w/server.cfg", Before = before, After = after, StartLine = line }])!.Single();

        diff.Changes.Should().Equal(new DiffChange(operation, "/w/server.cfg"));
        diff.Patch.Text.Should().Be("diff --git a//w/server.cfg b//w/server.cfg\n" + patch);
    }

    [Fact]
    public async Task A_message_carries_its_files_to_the_harness_and_shows_them()
    {
        await using var client = new FakeClient();
        await client.OpenAsync();
        client.Request(3, "session/prompt", """
            {"sessionId":"c1","prompt":[{"type":"text","text":"What is this?"},{"type":"image","data":"AQID","mimeType":"image/png"},
            {"type":"resource","resource":{"uri":"file:///work/my%20notes.txt","mimeType":"text/plain","text":"heron"}}]}
            """.ReplaceLineEndings(""));

        (await client.ChangeAsync()).Call.Should().Be("POST /people/me/attachments?name=picture.png");
        (await client.ChangeAsync()).Should().Be(("POST /people/me/attachments?name=my%20notes.txt", "heron"));
        (await client.ChangeAsync()).Body.Should().Contain("\"attachments\":[\"a1\",\"a2\"]");
        client.Harness.Begin("t1", "What is this?");
        (await client.UntilAsync("user_message"))[^1].Should().Contain("\"type\":\"image\",\"data\":\"AQID\"").And.Contain("\"name\":\"my notes.txt\"");
    }

    [Theory]
    [InlineData("""{"type":"image","data":"%","mimeType":"image/png"}""")]
    [InlineData("""{"type":"resource","resource":{"uri":"file:///a"}}""")]
    [InlineData("""{"type":"audio","data":"AQID","mimeType":"audio/wav"}""")]
    public async Task A_part_that_cannot_be_read_refuses_the_message(string part)
    {
        await using var client = new FakeClient();
        await client.OpenAsync();
        client.Request(3, "session/prompt", $$"""{"sessionId":"c1","prompt":[{{part}}]}""");
        (await client.UntilAsync("\"id\":3"))[^1].Should().Contain("-32602");
    }

    [Fact]
    public async Task The_settings_of_a_session_are_told_and_changed()
    {
        await using var client = new FakeClient();
        await client.InitializeAsync();
        client.Request(2, "session/new", """{"cwd":"/work"}""");
        (await client.UntilAsync("\"id\":2"))[^1].Should().Contain("\"configId\":\"think\"").And.Contain("\"configId\":\"allow:shell\",\"name\":\"Allow here: Run commands\",\"currentValue\":false");
        await client.ChangeAsync();

        client.Request(3, "session/set_config_option", """{"sessionId":"c1","configId":"allow:shell","type":"boolean","value":true}""");
        var changed = await client.UntilAsync("\"id\":3");
        changed[^1].Should().Contain("Run commands\",\"currentValue\":true");
        changed.Should().ContainSingle(l => l.Contains("config_option_update"));
        client.Request(4, "session/set_config_option", """{"sessionId":"c1","configId":"think","type":"boolean","value":true}""");
        (await client.UntilAsync("\"id\":4"))[^1].Should().Contain("\"currentValue\":true,\"category\":\"thought_level\"");
        client.Request(5, "session/set_config_option", """{"sessionId":"c1","configId":"allow:other","type":"boolean","value":true}""");
        (await client.UntilAsync("\"id\":5"))[^1].Should().Contain("-32602");

        client.Harness.Publish("person", new ConversationSwitchesEvent { ConversationId = "c1", Think = false });
        (await client.UntilAsync("config_option_update"))[^1].Should().Contain("\"currentValue\":false,\"category\":\"thought_level\"");
    }

    [Fact]
    public async Task A_session_s_settings_are_known_and_chosen_before_it_begins()
    {
        await using var client = new FakeClient();
        await client.InitializeAsync();
        client.Request(2, "session/options", """{"cwd":"/work"}""");
        (await client.UntilAsync("\"id\":2"))[^1].Should().Contain("\"configId\":\"think\"").And.Contain("\"name\":\"compact\"");
        client.Harness.Changes.Reader.TryRead(out _).Should().BeFalse("asking begins nothing");

        client.Request(3, "session/new", """{"cwd":"/work","configOptions":[{"configId":"allow:shell","type":"boolean","value":true}]}""");
        (await client.UntilAsync("\"id\":3"))[^1].Should().Contain("Run commands\",\"currentValue\":true");
        client.Request(4, "session/new", """{"cwd":"/work","configOptions":[{"configId":"model","type":"id","value":"x"},{"configId":"think","type":"id","value":"x"}]}""");
        (await client.UntilAsync("\"id\":4"))[^1].Should().Contain("\"sessionId\"").And.Contain("\"configId\":\"think\"", "what does not apply is passed over");
        client.Request(5, "session/new", """{"cwd":"/work","configOptions":[{"configId":"think","type":"boolean","value":true},{"configId":"think","type":"boolean","value":true}]}""");
        (await client.UntilAsync("\"id\":5"))[^1].Should().Contain("-32602");
        client.Request(7, "session/new", """{"cwd":"/work","configOptions":[{"configId":"other","type":"boolean","value":"x"}]}""");
        (await client.UntilAsync("\"id\":7"))[^1].Should().Contain("-32602");
        client.Request(8, "session/resume", """{"sessionId":"c1","cwd":"/work","configOptions":[{"configId":"allow:shell","type":"boolean","value":false}]}""");
        (await client.UntilAsync("\"id\":8"))[^1].Should().Contain("Run commands\",\"currentValue\":false");
        client.Request(6, "session/options", """{"cwd":"/work","sessionId":"gone"}""");
        (await client.UntilAsync("\"id\":6"))[^1].Should().Contain("-32002").And.Contain("\"sessionId\":\"gone\"");
    }

    [Fact]
    public async Task A_command_is_offered_and_runs_as_a_message_with_its_answer()
    {
        await using var client = new FakeClient();
        await client.InitializeAsync();
        client.Request(2, "session/new", """{"cwd":"/work"}""");
        (await client.UntilAsync("available_commands_update"))[^1].Should().Contain("\"name\":\"compact\",\"description\":\"Makes room\"").And.NotContain("\"new\"");

        client.Request(3, "session/prompt", """{"sessionId":"c1","prompt":[{"type":"text","text":"/compact"}]}""");
        var lines = await client.UntilAsync(Idle("end_turn"));
        Kinds(lines).Should().Be("answer user_message state_update compaction_update compaction_update agent_message state_update");
        lines[4].Should().Contain("\"status\":\"completed\"").And.Contain("What was said");

        client.Harness.Begin("t1", "Hello");
        await client.UntilAsync("\"running\"");
        client.Request(4, "session/prompt", """{"sessionId":"c1","prompt":[{"type":"text","text":"/compact"}]}""");
        (await client.UntilAsync("\"id\":4"))[^1].Should().Contain("The assistant is at work");
    }

    [Fact]
    public async Task What_a_call_was_given_what_it_changed_and_the_list_it_wrote_are_told()
    {
        await using var client = new FakeClient();
        await client.OpenAsync();
        client.Harness.Begin("t1", "Hello");
        client.Harness.Publish("t1", new CompactingFrame { Stage = "clearing" });
        client.Harness.Publish("t1", Started("""{"callId":"a","tool":"todowrite","arguments":{"todos":[{"content":"Paint","status":"in_progress"}]}}"""));
        client.Harness.Publish("t1", new ToolSuccessFrame { CallId = "a", Tool = "todowrite", Text = "Written" });
        client.Harness.Publish("t1", Started("""{"callId":"b","tool":"edit","arguments":{"path":"/a.txt"}}"""));
        client.Harness.Publish("t1", new ToolSuccessFrame { CallId = "b", Tool = "edit", Text = "Edited" });
        client.Harness.Publish("t1", new ToolConfirmationFrame
        {
            CallId = "b", Tool = "edit", Confirmation = new PendingConfirmation { Edits = [new ChangeEdit { Path = "/a.txt", Before = "x\n", After = "y\n" }] },
        });

        var lines = await client.UntilAsync("git_patch");
        Kinds(lines).Should().Be(
            "user_message state_update compaction_update compaction_update tool_call_update tool_call_update plan_update tool_call_update tool_call_update tool_call_update");
        lines[6].Should().Contain("\"entries\":[{\"content\":\"Paint\",\"status\":\"in_progress\",\"priority\":\"medium\"}]");
        lines[7].Should().Contain("\"rawInput\":{\"path\":\"/a.txt\"},\"locations\":[{\"path\":\"/a.txt\"}]");
        lines[9].Should().Contain("Edited").And.Contain(@"-x\n\u002By\n");
    }

    [Fact]
    public async Task A_session_is_deleted_at_the_harness()
    {
        await using var client = new FakeClient();
        await client.OpenAsync();
        client.Request(3, "session/delete", """{"sessionId":"c1"}""");
        (await client.UntilAsync("\"id\":3"))[^1].Should().Contain("\"result\":{}");
        (await client.ChangeAsync()).Call.Should().Be("DELETE /people/me/conversations/c1");
        client.Request(4, "session/prompt", Prompt);
        (await client.UntilAsync("\"id\":4"))[^1].Should().Contain("-32002");
    }

    private static ToolStartedFrame Started(string frame) => JsonSerializer.Deserialize(frame, AgentContractsJsonContext.Default.ToolStartedFrame)!;
}
