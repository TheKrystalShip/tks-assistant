using System.Text.Json;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Harness.Acp.Tests;

/// <summary>The agent of our own surfaces: how a message is taken, and that a turn is told whole.</summary>
public class SurfaceTests
{
    // A surface on the connection, initialized.
    private static async Task<FakeClient> OpenAsync()
    {
        var client = new FakeClient(surface: true);
        await client.InitializeAsync();
        return client;
    }

    private static long IdOf(string ask) => JsonSerializer.Deserialize<JsonElement>(ask).GetProperty("id").GetInt64();

    [Fact]
    public async Task A_message_is_taken_on_the_terms_it_names_and_answered_with_its_turn()
    {
        await using var client = await OpenAsync();
        client.Request(2, "session/prompt", """
            {"sessionId":"c1","idempotencyKey":"m1","prompt":[{"type":"text","text":"Look"},{"type":"resource_link","name":"f","uri":"tks-file:f%201"}],
             "_meta":{"thekrystalship.com/message":{"rewindThrough":0,"speak":true,"speechFormat":"pcm","style":"voice"}}}
            """.ReplaceLineEndings(""));
        var turn = JsonSerializer.Deserialize((await client.ChangeAsync()).Body, AgentContractsJsonContext.Default.TurnRequest)!;
        (turn.MessageId, turn.ConversationId, turn.Prompt, turn.RewindThrough, turn.Speak, turn.SpeechFormat, turn.Switches.VoiceStyle)
            .Should().Be(("m1", "c1", "Look", 0L, true, "pcm", true));
        turn.Attachments.Should().Equal("f 1");
        (await client.UntilAsync("\"id\":2"))[^1].Should().Contain("""{"messageId":"m1","_meta":{"thekrystalship.com/turnId":"t1"}}""");

        (client.Harness.Opens, client.Harness.Ahead) = (null, "t0");
        client.Request(3, "session/prompt", """{"sessionId":"c1","prompt":[{"type":"text","text":"Later"}],"_meta":{"thekrystalship.com/message":{"delivery":"steer"}}}""");
        (await client.ChangeAsync()).Body.Should().Contain("\"delivery\":\"steer\"");
        (await client.UntilAsync("\"id\":3"))[^1].Should().Contain("\"thekrystalship.com/turnId\":\"t0\",\"thekrystalship.com/held\":true");
    }

    [Theory]
    [InlineData("""{"sessionId":"c1","prompt":[]}""")]
    [InlineData("""{"sessionId":"c1","prompt":[{"type":"text","text":"x"}],"_meta":{"thekrystalship.com/message":{"continue":true}}}""")]
    [InlineData("""{"sessionId":"c1","prompt":[],"_meta":{"thekrystalship.com/message":{"continue":true,"rewindThrough":1}}}""")]
    [InlineData("""{"sessionId":"c1","prompt":[{"type":"text","text":"x"}],"_meta":{"thekrystalship.com/message":{"delivery":"soon"}}}""")]
    [InlineData("""{"sessionId":"c1","prompt":[{"type":"resource_link","name":"x","uri":"https://x.test"}]}""")]
    public async Task A_message_that_cannot_be_taken_is_refused(string message)
    {
        await using var client = await OpenAsync();
        client.Request(2, "session/prompt", message);
        (await client.UntilAsync("\"id\":2"))[^1].Should().Contain("\"code\":-32602");
        client.Harness.Changes.Reader.TryRead(out _).Should().BeFalse();
    }

    // What the protocol says of a frame, and what stands beside it: no frame that a surface draws goes untold.
    [Fact]
    public async Task Every_frame_of_a_turn_is_told()
    {
        await using var client = await OpenAsync();
        client.Request(2, "session/prompt", """{"sessionId":"c1","prompt":[{"type":"text","text":"Go"}]}""");
        await client.UntilAsync("\"id\":2");

        var arguments = JsonSerializer.Deserialize<JsonElement>("""{"a":1}""");
        (HarnessFrame Frame, string Told)[] told =
        [
            (new TurnAdmittedFrame { TurnId = "t1", Unattended = true, Source = new InputSource { Kind = "monitor" } }, "\"unattended\":true,\"source\":{\"kind\":\"monitor\""),
            (new MemoryUsedFrame { Entries = [new MemoryUse { Key = "k1" }] }, "\"memories\":[{\"key\":\"k1\""),
            (new PastFoundFrame { Turns = [new PastTurn { ConversationId = "c7" }] }, "\"pastFound\":[{\"conversationId\":\"c7\""),
            (new ThinkingDeltaFrame { Text = "Hm" }, "agent_thought_chunk"),
            (new TextDeltaFrame { Text = "First" }, "\"content\":{\"type\":\"text\",\"text\":\"First\"}"),
            (new TextResetFrame { Hook = new HistoryHook { Title = "Check" } }, "\"content\":[],\"_meta\":{\"thekrystalship.com/hook\":{"),
            (new AudioDeltaFrame { Mime = "audio/wav", Data = "AAA=" }, "\"type\":\"audio\",\"data\":\"AAA=\",\"mimeType\":\"audio/wav\""),
            (new InputDeliveredFrame { InputId = "i2", MessageId = "m2", Text = "And this" }, "\"thekrystalship.com/inputId\":\"i2\""),
            (new CompactingFrame { Stage = "summarizing" }, "\"thekrystalship.com/stage\":\"summarizing\""),
            (new TurnGatedFrame { Gate = "todo", Open = ["one"] }, "\"gate\":{\"gate\":\"todo\",\"open\":[\"one\"]}"),
            (new TurnResumedFrame { After = 2 }, "\"resumed\":2"),
            (new ToolStartedFrame { CallId = "a", Tool = "shell", Title = "Run", Class = "shell", Arguments = arguments }, "\"status\":\"in_progress\",\"rawInput\":{\"a\":1},\"_meta\":{\"thekrystalship.com/call\":{\"callId\":\"a\",\"class\":\"shell\"}}"),
            (new ToolProgressFrame { CallId = "a", Text = "half" }, "\"progress\":\"half\""),
            (new ImageQueuedFrame { ImageId = "p", Place = 1 }, "\"picture\":{\"state\":\"queued\",\"imageId\":\"p\",\"place\":1}"),
            (new ImageProgressFrame { ImageId = "p", Step = 1, Of = 4 }, "\"state\":\"progress\""),
            (new ImageReadyFrame { ImageId = "p" }, "\"state\":\"ready\""),
            (new ImageFailedFrame { ImageId = "p", Reason = "busy", Message = "Later" }, "\"reason\":\"busy\",\"message\":\"Later\""),
            (new ToolSuccessFrame { CallId = "a", Tool = "shell", Text = "ok", Card = arguments, Outcome = "Fine", DurationMs = 5 }, "\"card\":{\"a\":1},\"outcome\":\"Fine\",\"durationMs\":5"),
            (new ToolConfirmationFrame { CallId = "a", Confirmation = new PendingConfirmation { Handle = "h", Payload = arguments } }, "\"confirmation\":{\"handle\":\"h\""),
            (new QuestionFrame { CallId = "a", Questions = [new AskedQuestion { Question = "Which?" }] }, "\"questions\":[{\"question\":\"Which?\""),
            (new ToolFailedFrame { CallId = "b", Tool = "edit", Text = "No", Refused = true, Hook = new HistoryHook { Title = "Stop" } }, "\"refused\":true"),
            (new StepEndedFrame { Usage = new TurnUsage { UsedTokens = 3, ContextWindow = 9 } }, "\"used\":3,\"size\":9"),
            (new TextDeltaFrame { Text = "Last" }, "\"text\":\"Last\""),
            (new TurnFinalFrame { Text = "Last.", RecordId = 7, Outcome = "ok", Usage = new TurnUsage { UsedTokens = 3 }, Past = [new PastTurn { ConversationId = "c7" }] },
                "\"stopReason\":\"end_turn\",\"_meta\":{\"thekrystalship.com/turnId\":\"t1\",\"thekrystalship.com/turn\":{\"recordId\":7,\"outcome\":\"ok\",\"text\":\"Last.\""),
        ];
        var lines = new List<string>();
        foreach (var (frame, part) in told)
        {
            client.Harness.Publish("t1", frame);
            lines.AddRange(await client.UntilAsync(part));
        }

        lines.Should().NotContain(l => l.Contains("payload"), "how a change is reversed stays with the assistant");
        // A frame that is new to the harness is told here too, or named as one that a surface is not shown.
        var shown = told.Select(t => t.Frame.GetType()).Append(typeof(PermissionAskedFrame)).Append(typeof(PermissionRepliedFrame)).Append(typeof(TurnErrorFrame));
        Type[] untold = [typeof(HeartbeatFrame), typeof(LogGapFrame), typeof(ToolCalledFrame), typeof(InputHeldFrame), typeof(TurnPreparingFrame), typeof(MemoryOpenFrame),
            typeof(ImageKeptFrame), typeof(ImageDiscardedFrame)];
        typeof(HarnessFrame).Assembly.GetTypes().Where(t => t.IsSubclassOf(typeof(HarnessFrame)) && t.Name.EndsWith("Frame", StringComparison.Ordinal))
            .Except(shown).Should().BeEquivalentTo(untold);
    }

    [Fact]
    public async Task The_settings_of_a_conversation_are_thinking_the_model_and_what_it_may_do_unasked()
    {
        await using var client = await OpenAsync();
        const string Model = """{"type":"select","configId":"model","name":"Model","currentValue":"gemma4:12b","options":[{"value":"gemma4:12b","name":"Gemma 4 12B"}],"category":"model"}""";
        static string Rules(bool shell) => $$"""
            ,{"type":"boolean","configId":"allow:shell","name":"Allow here: Run commands","currentValue":{{(shell ? "true" : "false")}},"category":"_allow","description":"Run commands"},
            """.Trim();
        client.Request(2, "session/options", """{"cwd":"/"}""");
        (await client.UntilAsync("\"id\":2"))[^1].Should().Contain(
            "\"configOptions\":[" + """{"type":"boolean","configId":"think","name":"Thinking","currentValue":false,"category":"thought_level"},""" + Model + Rules(false));

        client.Request(3, "session/set_config_option", """{"sessionId":"c1","configId":"think","type":"boolean","value":true}""");
        (await client.UntilAsync("\"id\":3"))[^1].Should().Contain("\"currentValue\":true").And.Contain(Model);
        (await client.ChangeAsync()).Call.Should().Be("think");
        client.Request(4, "session/set_config_option", """{"sessionId":"c1","configId":"model","type":"id","value":"gemma4:12b"}""");
        (await client.UntilAsync("\"id\":4"))[^1].Should().Contain(Model);
        client.Request(5, "session/set_config_option", """{"sessionId":"c1","configId":"model","type":"id","value":"other"}""");
        (await client.UntilAsync("\"id\":5"))[^1].Should().Contain("-32602").And.Contain("There is no model other.");
        client.Request(7, "session/set_config_option", """{"sessionId":"c1","configId":"allow:shell","type":"boolean","value":true}""");
        (await client.UntilAsync("\"id\":7"))[^1].Should().Contain(Rules(true));
        (await client.ChangeAsync()).Call.Should().Be("allow shell");
        client.Request(6, "session/resume", """{"sessionId":"c1","cwd":"/"}""");
        (await client.UntilAsync("\"id\":6"))[^1].Should().Contain("\"currentValue\":true").And.Contain(Model + Rules(true));
    }

    // What the person does with a conversation they have not opened on this connection.
    [Fact]
    public async Task A_conversation_is_named_and_deleted_and_its_command_stopped_without_being_opened()
    {
        await using var client = await OpenAsync();
        client.Harness.Conversations.Add(new ConversationInfo { Id = "c1", Title = "Old" });
        client.Harness.Shell.Add(new ShellCommandInfo { Id = "sh_1", Command = "npm test" });
        client.Request(2, "session/set_title", """{"sessionId":"c1","title":" New "}""");
        (await client.UntilAsync("\"id\":2"))[^1].Should().Contain("\"result\":{\"title\":\"New\"}");
        client.Request(3, "terminal/cancel", """{"sessionId":"c1","terminalId":"sh_1"}""");
        (await client.UntilAsync("\"id\":3"))[^1].Should().Contain("\"result\":{}");
        client.Request(4, "session/delete", """{"sessionId":"c1"}""");
        (await client.UntilAsync("\"id\":4"))[^1].Should().Contain("\"result\":{}");
        (await client.ChangeAsync(), await client.ChangeAsync(), await client.ChangeAsync()).Should().Be((("name c1", "New"), ("stop sh_1", ""), ("delete c1", "")));

        foreach (var (method, more) in new[] { ("session/set_title", ",\"title\":\"x\""), ("session/delete", ""), ("terminal/cancel", ",\"terminalId\":\"sh_9\"") })
        {
            client.Request(5, method, $$"""{"sessionId":"gone"{{more}}}""");
            (await client.UntilAsync("\"id\":5"))[^1].Should().Contain("\"data\":{\"status\":404,\"code\":\"not-found\"}", method);
        }
    }

    [Fact]
    public async Task An_ask_is_answered_with_the_person_s_words_and_told_as_it_was_answered()
    {
        await using var client = await OpenAsync();
        client.Request(2, "session/prompt", """{"sessionId":"c1","prompt":[{"type":"text","text":"Go"}]}""");
        await client.ChangeAsync();
        client.Harness.Publish("t1", new PermissionAskedFrame { Request = new PermissionRequest { RequestId = "r1", CallId = "a", Tool = "shell", Permission = "shell", Title = "Run it", Patterns = ["ls"] } });
        var ask = (await client.UntilAsync("session/request_permission"))[^1];
        ask.Should().Contain("\"thekrystalship.com/ask\":{\"request\":{\"requestId\":\"r1\"").And.Contain("\"patterns\":[\"ls\"]");

        client.Write($$$$"""{"jsonrpc":"2.0","id":{{{{IdOf(ask)}}}},"result":{"outcome":{"outcome":"selected","optionId":"reject"},"_meta":{"thekrystalship.com/words":" Not there "}}}""");
        var reply = await client.ChangeAsync();
        reply.Should().Be(("reply t1/r1", "reject: Not there"));
        client.Harness.Publish("t1", new PermissionRepliedFrame { RequestId = "r1", CallId = "a", Reply = "reject", Source = "Cinema" });
        (await client.UntilAsync("\"reply\":{"))[^1].Should().Contain("\"source\":\"Cinema\"");
    }

    [Fact]
    public async Task An_ask_that_a_surface_leaves_is_not_answered_for_the_person()
    {
        await using var client = await OpenAsync();
        client.Request(2, "session/prompt", """{"sessionId":"c1","prompt":[{"type":"text","text":"Go"}]}""");
        await client.ChangeAsync();
        client.Harness.Publish("t1", new PermissionAskedFrame { Request = new PermissionRequest { RequestId = "r1", CallId = "a", Tool = "shell", Permission = "shell", Title = "Run it" } });
        var ask = (await client.UntilAsync("session/request_permission"))[^1];
        client.Write($$$$"""{"jsonrpc":"2.0","id":{{{{IdOf(ask)}}}},"result":{"outcome":{"outcome":"cancelled"}}}""");
        client.Write("""{"jsonrpc":"2.0","method":"session/cancel","params":{"sessionId":"c1","_meta":{"thekrystalship.com/turnId":"t1"}}}""");
        (await client.ChangeAsync()).Call.Should().Be("cancel t1", "the next that is asked of the harness is the stop, and no answer came before it");
    }

    [Fact]
    public async Task A_conversation_that_is_opened_shows_what_runs_in_it_and_what_begins_after()
    {
        await using var client = await OpenAsync();
        client.Harness.Running.Add(new TurnStartedEvent { TurnId = "t5", ConversationId = "c1" });
        client.Harness.Running.Add(new TurnStartedEvent { TurnId = "t6", ConversationId = "c2" });
        client.Harness.Publish("t5", new TextDeltaFrame { Text = "So far" });
        client.Harness.Publish("t4", new TurnFinalFrame { Text = "Earlier", Outcome = "ok" });
        client.Request(2, "session/resume", """{"sessionId":"c1","cwd":"/","_meta":{"thekrystalship.com/turnId":"t4"}}""");
        var lines = await client.UntilAsync("So far");
        lines.Single(l => l.Contains("Earlier")).Should().Contain("\"thekrystalship.com/turnId\":\"t4\"", "it is what the surface came for");

        client.Harness.Publish("t5", new TurnErrorFrame { Code = "cancelled", Message = "Stopped." });
        client.Harness.Begin("t7", "From the phone");
        client.Harness.Publish("t7", new TextDeltaFrame { Text = "Next" });
        lines = await client.UntilAsync("Next");
        lines.Single(l => l.Contains("\"stopReason\":\"cancelled\"")).Should().Contain("\"code\":\"cancelled\"");
        lines.Should().NotContain(l => l.Contains("t6"));
    }
}
