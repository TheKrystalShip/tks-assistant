using System.Text.Json;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Turns;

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

    // What the protocol says of an event, and what stands beside it: nothing that a turn does goes untold.
    [Fact]
    public async Task All_that_a_turn_does_is_told()
    {
        await using var client = await OpenAsync();
        client.Request(2, "session/prompt", """{"sessionId":"c1","prompt":[{"type":"text","text":"Go"}]}""");
        await client.UntilAsync("\"id\":2");

        var arguments = JsonSerializer.Deserialize<JsonElement>("""{"a":1}""");
        (TurnEvent Did, string Told)[] told =
        [
            (new TurnAdmitted(true, new InputSource { Kind = "monitor" }), "\"unattended\":true,\"source\":{\"kind\":\"monitor\""),
            (new MemoryUsed([new MemoryUse { Key = "k1" }]), "\"memories\":[{\"key\":\"k1\""),
            (new PastFound([new PastTurn { ConversationId = "c7" }]), "\"pastFound\":[{\"conversationId\":\"c7\""),
            (new ThoughtWritten("Hm"), "agent_thought_chunk"),
            (new TextWritten("First"), "\"content\":{\"type\":\"text\",\"text\":\"First\"}"),
            (new TextTakenBack(new HistoryHook { Title = "Check" }), "\"content\":[],\"_meta\":{\"thekrystalship.com/hook\":{"),
            (new SentenceSpoken("audio/wav", "AAA=", "First."), "\"type\":\"audio\",\"data\":\"AAA=\",\"mimeType\":\"audio/wav\"},\"_meta\":{\"thekrystalship.com/sentence\":\"First.\"}"),
            (new InputDelivered("i2", "And this", "m2"), "\"thekrystalship.com/inputId\":\"i2\""),
            (new MakingRoom("summarizing"), "\"thekrystalship.com/stage\":\"summarizing\""),
            (new TurnGated("todo", ["one"]), "\"gate\":{\"gate\":\"todo\",\"open\":[\"one\"]}"),
            (new TurnResumed(2), "\"resumed\":2"),
            (Did.Start("a", "shell", "Run", "shell", arguments), "\"status\":\"in_progress\",\"rawInput\":{\"a\":1},\"_meta\":{\"thekrystalship.com/call\":{\"callId\":\"a\",\"class\":\"shell\"}}"),
            (new CallProgressed("a", "shell", "half"), "\"progress\":\"half\""),
            (new PictureCourse(new ImageQueuedEvent { ImageId = "p", Place = 1 }), "\"picture\":{\"state\":\"queued\",\"imageId\":\"p\",\"place\":1}"),
            (new PictureCourse(new ImageProgressEvent { ImageId = "p", Step = 1, Of = 4 }), "\"state\":\"progress\""),
            (new PictureCourse(new ImageReadyEvent { ImageId = "p" }), "\"state\":\"ready\""),
            (new PictureCourse(new ImageFailedEvent { ImageId = "p", Reason = "busy", Message = "Later" }), "\"reason\":\"busy\",\"message\":\"Later\""),
            (Did.Succeed("a", "shell", "ok", arguments, "Fine", 5), "\"card\":{\"a\":1},\"outcome\":\"Fine\",\"durationMs\":5"),
            (new ChangeMade("a", new PendingConfirmation { Handle = "h", Payload = arguments }), "\"confirmation\":{\"handle\":\"h\""),
            (new QuestionsAsked("a", [new AskedQuestion { Question = "Which?" }]), "\"questions\":[{\"question\":\"Which?\""),
            (new CallFailed("b", "edit", "No", null, 0, null, false, Refused: true, new HistoryHook { Title = "Stop" }), "\"refused\":true"),
            (new StepEnded(new TurnUsage { UsedTokens = 3, ContextWindow = 9 }), "\"used\":3,\"size\":9"),
            (new TextWritten("Last"), "\"text\":\"Last\""),
            (new TurnReplied("Last.", new TurnUsage { UsedTokens = 3 }, 7, "ok") { Past = [new PastTurn { ConversationId = "c7" }] },
                "\"stopReason\":\"end_turn\",\"_meta\":{\"thekrystalship.com/turnId\":\"t1\",\"thekrystalship.com/turn\":{\"recordId\":7,\"outcome\":\"ok\",\"text\":\"Last.\""),
        ];
        var lines = new List<string>();
        foreach (var (did, part) in told)
        {
            client.Harness.Publish("t1", did);
            lines.AddRange(await client.UntilAsync(part));
        }

        lines.Should().NotContain(l => l.Contains("payload"), "how a change is reversed stays with the assistant");
        // What is new to a turn is told here too.
        typeof(TurnEvent).Assembly.GetTypes().Where(t => t.IsSubclassOf(typeof(TurnEvent)) && !t.IsAbstract)
            .Except(told.Select(t => t.Did.GetType())).Should().BeEquivalentTo([typeof(AskPut), typeof(AskAnswered), typeof(TurnFailed)], "their own tests tell of these");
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
        client.Harness.Publish("t1", new AskPut(new PermissionRequest { RequestId = "r1", CallId = "a", Tool = "shell", Permission = "shell", Title = "Run it", Patterns = ["ls"] }));
        var ask = (await client.UntilAsync("session/request_permission"))[^1];
        ask.Should().Contain("\"thekrystalship.com/ask\":{\"request\":{\"requestId\":\"r1\"").And.Contain("\"patterns\":[\"ls\"]");

        client.Write($$$$"""{"jsonrpc":"2.0","id":{{{{IdOf(ask)}}}},"result":{"outcome":{"outcome":"selected","optionId":"reject"},"_meta":{"thekrystalship.com/words":" Not there "}}}""");
        var reply = await client.ChangeAsync();
        reply.Should().Be(("reply t1/r1", "reject: Not there"));
        client.Harness.Publish("t1", new AskAnswered("r1", "a", "reject", null, "Cinema", null));
        (await client.UntilAsync("\"reply\":{"))[^1].Should().Contain("\"source\":\"Cinema\"");
    }

    [Fact]
    public async Task An_ask_that_a_surface_leaves_is_not_answered_for_the_person()
    {
        await using var client = await OpenAsync();
        client.Request(2, "session/prompt", """{"sessionId":"c1","prompt":[{"type":"text","text":"Go"}]}""");
        await client.ChangeAsync();
        client.Harness.Publish("t1", new AskPut(new PermissionRequest { RequestId = "r1", CallId = "a", Tool = "shell", Permission = "shell", Title = "Run it" }));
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
        client.Harness.Publish("t5", new TextWritten("So far"));
        client.Harness.Publish("t4", Did.Reply("Earlier"));
        client.Request(2, "session/resume", """{"sessionId":"c1","cwd":"/","_meta":{"thekrystalship.com/turnId":"t4"}}""");
        var lines = await client.UntilAsync("So far");
        lines.Single(l => l.Contains("Earlier")).Should().Contain("\"thekrystalship.com/turnId\":\"t4\"", "it is what the surface came for");

        client.Harness.Publish("t5", new TurnFailed("cancelled", "Stopped."));
        client.Harness.Begin("t7", "From the phone");
        client.Harness.Publish("t7", new TextWritten("Next"));
        lines = await client.UntilAsync("Next");
        lines.Single(l => l.Contains("\"stopReason\":\"cancelled\"")).Should().Contain("\"code\":\"cancelled\"");
        lines.Should().NotContain(l => l.Contains("t6"));
    }

    // ---- what the protocol has no method for ---------------------------------------------------

    [Fact]
    public async Task Who_follows_the_person_is_told_how_things_stand_and_then_each_thing_that_happens()
    {
        await using var client = await OpenAsync();
        client.Harness.Publish(new ConversationDeletedEvent { ConversationId = "before" });
        client.Harness.Standing.Turns = [new RunningTurn { TurnId = "t5", ConversationId = "c1" }];

        client.Request(2, "_thekrystalship.com/person/follow", "{}");
        (await client.UntilAsync("\"id\":2"))[^1].Should().Contain("\"turns\":[{").And.Contain("\"turnId\":\"t5\"").And.Contain("\"asks\":[]");
        client.Harness.Publish(new NoticeDueEvent { NoticeId = "n1" });

        var told = await client.UntilAsync("n1");
        told[^1].Should().Contain("""{"method":"_thekrystalship.com/person","params":{"event":{"type":"notice.due",""");
        told.Should().NotContain(l => l.Contains("before"), "what is past stands in the answer");

        client.Request(3, "_thekrystalship.com/person/follow", "{}");
        (await client.UntilAsync("\"id\":3"))[^1].Should().Contain("\"code\":-32600");
    }

    [Fact]
    public async Task A_surface_nobody_can_tell_everything_any_more_is_ended_so_that_it_begins_anew()
    {
        await using var client = await OpenAsync();
        client.Request(2, "_thekrystalship.com/person/follow", "{}");
        await client.UntilAsync("\"id\":2");
        client.Harness.Lost = true;
        client.Harness.Publish(new NoticeDueEvent { NoticeId = "n1" });

        var read = () => client.UntilAsync("n1");

        (await read.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().StartWith("The agent ended");
    }

    [Fact]
    public async Task A_voice_session_is_opened_heard_and_closed_and_sound_is_the_protocol_s()
    {
        await using var client = await OpenAsync();
        client.Request(2, "_thekrystalship.com/voice/open", """{"conversationId":"c1","opener":"button"}""");
        (await client.UntilAsync("\"id\":2"))[^1].Should().Contain("\"sessionId\":\"vs_1\"");
        client.Request(3, "_thekrystalship.com/voice/hear", """{"audio":{"type":"audio","data":"AAAA","mimeType":"audio/L16; rate=16000"}}""");
        (await client.UntilAsync("\"id\":3"))[^1].Should().Contain("\"became\":\"turn\",").And.Contain("\"turnId\":\"t1\"");
        client.Request(4, "_thekrystalship.com/voice/hear", """{"audio":{"type":"audio","data":"not base64!","mimeType":"audio/L16; rate=16000"}}""");
        (await client.UntilAsync("\"id\":4"))[^1].Should().Contain("-32602");
        client.Request(5, "_thekrystalship.com/voice/close", "{}");
        (await client.UntilAsync("\"id\":5"))[^1].Should().Contain("\"result\":{}");
        (await client.ChangeAsync(), await client.ChangeAsync(), await client.ChangeAsync()).Should()
            .Be((("voice open", "c1"), ("voice hear", "3 bytes of audio/L16; rate=16000"), ("voice close", "")));

        client.Harness.Refusal = new HarnessError { Error = HarnessErrors.VoiceClosed };
        client.Request(6, "_thekrystalship.com/voice/hear", """{"text":"hello"}""");
        (await client.UntilAsync("\"id\":6"))[^1].Should().Contain("\"data\":{\"status\":409,\"code\":\"voice-closed\"}");
    }

    [Fact]
    public async Task An_ask_is_answered_and_a_change_decided_by_who_does_not_show_their_turn()
    {
        await using var client = await OpenAsync();
        client.Request(2, "_thekrystalship.com/ask/reply", """{"turnId":"t1","requestId":"r1","reply":"once","source":"a notification"}""");
        (await client.UntilAsync("\"id\":2"))[^1].Should().Contain("\"result\":{}");
        (await client.ChangeAsync()).Should().Be(("reply t1/r1", "once: a notification"));
        client.Request(3, "_thekrystalship.com/change/decide", """{"conversationId":"c1","handle":"h1","decision":"undo"}""");
        (await client.UntilAsync("\"id\":3"))[^1].Should().Contain("\"status\":\"undone\",\"result\":\"Put back.\"");
        (await client.ChangeAsync()).Should().Be(("decide c1/h1", "undo"));

        client.Harness.Refusal = new HarnessError { Error = HarnessErrors.TurnUnknown };
        client.Request(4, "_thekrystalship.com/ask/reply", """{"turnId":"t9","requestId":"r1","reply":"once"}""");
        (await client.UntilAsync("\"id\":4"))[^1].Should().Contain("\"status\":404");
    }

    [Theory]
    [InlineData("_thekrystalship.com/person/follow")]
    [InlineData("_thekrystalship.com/voice/open")]
    [InlineData("_thekrystalship.com/ask/reply")]
    [InlineData("_thekrystalship.com/change/decide")]
    public async Task A_client_that_is_no_surface_of_ours_has_none_of_it(string method)
    {
        await using var client = new FakeClient();
        await client.InitializeAsync();
        client.Request(2, method, "{}");
        (await client.UntilAsync("\"id\":2"))[^1].Should().Contain("\"code\":-32601");
        client.Harness.Changes.Reader.TryRead(out _).Should().BeFalse();
    }
}
