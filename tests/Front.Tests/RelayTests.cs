using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Assistant.Front.Identity;
using TheKrystalShip.Assistant.Front.Relay;

namespace TheKrystalShip.Assistant.Front.Tests;

public class RelayTests
{
    internal static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    // What the harness answers a turn with: the frames a turn writes, as SSE.
    internal static HttpResponseMessage Turn(string reply) => new()
    {
        Content = new StringContent(
            string.Concat(
                SurfaceStream.Encode(new TurnAdmittedFrame { Seq = 1, TurnId = "t1", ConversationId = "c1" }),
                SurfaceStream.Encode(new TextDeltaFrame { Seq = 2, Text = reply }),
                SurfaceStream.Encode(new TurnFinalFrame { Seq = 3, Text = reply, RecordId = 7 })),
            Encoding.UTF8, "text/event-stream"),
    };

    [Fact]
    public async Task A_request_with_no_token_is_refused_and_asks_the_harness_nothing()
    {
        await using var fx = new FrontFixture();

        var response = await fx.Client().GetAsync("/conversations");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        response.Headers.WwwAuthenticate.ToString().Should().Be("Bearer");
        fx.Harness.Calls.Should().BeEmpty();
        fx.Auth.Exchanges.Should().Be(0);
    }

    [Fact]
    public async Task A_sites_token_reaches_its_own_agent_whatever_the_page_asks_for()
    {
        await using var fx = new FrontFixture();
        var galley = fx.Auth.Site("una", FrontFixture.GalleyAudience);
        var client = fx.Client(galley);
        client.DefaultRequestHeaders.Add("X-Assistant-Agent", "kgsm");

        (await client.GetAsync("/conversations?agent=kgsm")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/memories")).StatusCode.Should().Be(HttpStatusCode.OK);

        var relayed = fx.Harness.Calls.Where(c => c.PathOnly is "/people/una/conversations" or "/people/una/memories").ToList();
        relayed.Should().HaveCount(2);
        relayed.Should().OnlyContain(c => c.Agent == "galley");
        relayed.Should().OnlyContain(c => c.Authorization == null);
    }

    [Fact]
    public async Task The_agent_route_answers_the_callers_own_agent_alone_without_the_harnesss_read_problem()
    {
        await using var fx = new FrontFixture();
        fx.Harness.Answer("GET", "/agents", 200, JsonSerializer.Serialize(
            new AgentList
            {
                Agents =
                [
                    new AgentInfo { Id = "kgsm", Name = "KGSM", ProfileHash = "k1" },
                    new AgentInfo { Id = "galley", Name = "Galley", ProfileHash = "g1", Problem = "connection refused (127.0.0.1:5191)", Memory = false },
                ],
            },
            AgentContractsJsonContext.Default.AgentList));

        var galley = await fx.Client(fx.Auth.Site("una", FrontFixture.GalleyAudience)).GetAsync("/agent?agent=kgsm");
        var kgsm = await fx.Client(fx.Auth.Site("una", FrontFixture.KgsmAudience)).GetAsync("/agent");

        galley.StatusCode.Should().Be(HttpStatusCode.OK);
        var text = await galley.Content.ReadAsStringAsync();
        text.Should().Be("""{"id":"galley","name":"Galley","profileHash":"g1","memory":false}""");
        (await kgsm.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.AgentInfo))!.Should()
            .Match<AgentInfo>(a => a.Id == "kgsm" && a.Memory == null);
    }

    [Fact]
    public async Task The_agent_route_of_an_agent_the_harness_does_not_serve_says_the_assistant_is_unavailable()
    {
        await using var fx = new FrontFixture();
        fx.Harness.Answer("GET", "/agents", 200, """{"agents":[]}""");

        var response = await fx.Client(fx.Auth.Site("una", FrontFixture.GalleyAudience)).GetAsync("/agent");

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task Another_products_token_reaches_that_products_agent_and_nothing_of_the_first()
    {
        await using var fx = new FrontFixture();

        await fx.Client(fx.Auth.Site("una", FrontFixture.KgsmAudience)).GetAsync("/conversations");
        await fx.Client(fx.Auth.Site("una", FrontFixture.GalleyAudience)).GetAsync("/conversations");

        fx.Harness.Calls.Where(c => c.PathOnly == "/people/una/conversations").Select(c => c.Agent)
            .Should().Equal("kgsm", "galley");
    }

    [Fact]
    public async Task A_person_the_front_has_not_seen_has_their_grant_started_and_the_harness_told_their_work_goes_on()
    {
        await using var fx = new FrontFixture();
        var site = fx.Auth.Site("una", FrontFixture.GalleyAudience);

        await fx.Client(site).GetAsync("/conversations");

        fx.Auth.Starts.Should().Be(1);
        fx.Services.GetRequiredService<GrantBook>().Holds("una").Should().BeTrue();
        var calls = fx.Harness.Calls.ToList();
        calls.Where(c => c.PathOnly == "/people/una/resume").Select(c => (c.Method, c.Agent))
            .Should().BeEquivalentTo([("POST", (string?)"galley"), ("POST", (string?)"kgsm")]);
        calls.FindLastIndex(c => c.PathOnly == "/people/una/resume").Should().BeLessThan(
            calls.FindIndex(c => c.PathOnly == "/people/una/conversations"), "the grant stands before the first relayed call");
        calls.Should().OnlyContain(c => c.Authorization == null, "the harness takes no key");
    }

    [Fact]
    public async Task A_grant_that_stands_is_left_alone_and_is_started_again_once_it_has_ended_or_gone_unused()
    {
        await using var fx = new FrontFixture();
        var client = fx.Client(fx.Auth.Site("una", FrontFixture.GalleyAudience, lives: TimeSpan.FromDays(2)));

        await client.GetAsync("/conversations");
        await client.GetAsync("/conversations");
        fx.Auth.Starts.Should().Be(1);

        // The grant ended at the provider, and the front learns it when a call as the person is refused.
        fx.Auth.End("una");
        var refused = await fx.Services.GetRequiredService<HeaderSource>().AnswerAsync(
            new AgentHeadersRequest { Agent = "galley", Subject = "una" }, CancellationToken.None);
        refused.Answer!.Refusal!.Lasting.Should().BeTrue();
        await client.GetAsync("/conversations");
        fx.Auth.Starts.Should().Be(2);

        // A grant long unused is started again too.
        fx.Clock.Advance(TimeSpan.FromHours(13));
        await client.GetAsync("/conversations");
        fx.Auth.Starts.Should().Be(3);
    }

    [Fact]
    public async Task No_token_reaches_a_log()
    {
        await using var fx = new FrontFixture();
        var site = fx.Auth.Site("una", FrontFixture.GalleyAudience);
        fx.Harness.Answer("GET", "/people/una/conversations", 503, """{"error":"agent-unavailable"}""");

        await fx.Client(site).GetAsync("/conversations");
        var caller = await fx.Services.GetRequiredService<SignIns>().ResolveAsync(site.Token, CancellationToken.None);

        fx.Logs.Lines.Should().NotBeEmpty();
        fx.Logs.Lines.Should().NotContain(l => l.Contains(site.Token) || l.Contains(caller.AssistantToken!));
    }

    [Fact]
    public async Task Reviewing_others_conversations_takes_the_agents_review_action_in_the_site_token()
    {
        await using var fx = new FrontFixture();
        var plain = fx.Client(fx.Auth.Site("una", FrontFixture.GalleyAudience, ["galley:recipes.read"]));
        var reviewer = fx.Client(fx.Auth.Site("rae", FrontFixture.GalleyAudience, ["galley:assistant.review"]));
        var otherProductsReviewer = fx.Client(fx.Auth.Site("kai", FrontFixture.KgsmAudience, ["galley:assistant.review"]));

        (await plain.GetAsync("/review/people")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await otherProductsReviewer.GetAsync("/review/people")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        fx.Harness.Calls.Should().NotContain(c => c.PathOnly.StartsWith("/review"));

        (await reviewer.GetAsync("/review/conversations?person=una&limit=5")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await reviewer.GetAsync("/review/people/una/conversations/c1")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await reviewer.GetAsync("/review/people/una/conversations/c1/attachments/a1")).Headers.CacheControl!.ToString().Should().Contain("immutable");

        var reviewed = fx.Harness.Calls.Where(c => c.PathOnly.StartsWith("/review")).ToList();
        reviewed.Select(c => c.Path).Should().Equal(
            "/review/conversations?person=una&limit=5", "/review/people/una/conversations/c1", "/review/people/una/conversations/c1/attachments/a1");
        reviewed.Should().OnlyContain(c => c.Agent == "galley");
    }

    [Fact]
    public async Task Drawing_takes_the_assistant_token_s_images_action_and_a_turn_says_whether_the_person_may()
    {
        await using var fx = new FrontFixture();
        fx.Auth.AssistantActions = subject => subject == "rae" ? ["assistant:images"] : [];
        fx.Harness.Answer("POST", "/turns", _ => Turn("hello"));
        var una = fx.Client(fx.Auth.Site("una", FrontFixture.GalleyAudience));
        var rae = fx.Client(fx.Auth.Site("rae", FrontFixture.GalleyAudience));

        (await una.GetAsync("/images/presets")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await una.PostAsync("/images", Json("""{"conversationId":"c1","job":{"prompt":"a cat"}}"""))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        fx.Harness.Calls.Should().NotContain(c => c.PathOnly.EndsWith("/images/presets") || c.PathOnly.EndsWith("/images"));

        (await rae.GetAsync("/images/presets")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await rae.PostAsync("/images", Json("""{"conversationId":"c1","job":{"prompt":"a cat"}}"""))).StatusCode.Should().Be(HttpStatusCode.OK);
        fx.Harness.Calls.Should().Contain(c => c.Method == "POST" && c.Path == "/people/rae/images");

        // Reading the pictures they hold is open to everybody signed in.
        (await una.GetAsync("/conversations/c1/images")).StatusCode.Should().Be(HttpStatusCode.OK);

        await una.PostAsync("/turn", Json("""{"prompt":"hi"}"""));
        await rae.PostAsync("/turn", Json("""{"prompt":"hi"}"""));
        var turns = fx.Harness.Calls.Where(c => c.Method == "POST" && c.Path == "/turns")
            .Select(c => JsonSerializer.Deserialize(c.Body, AgentContractsJsonContext.Default.TurnRequest)!).ToList();
        turns.Select(t => (t.Person.Subject, t.MayDraw)).Should().Equal(("una", false), ("rae", true));
    }

    [Fact]
    public async Task A_change_to_the_knowledge_is_logged_with_who_made_it_and_for_which_agent_and_a_taken_name_is_a_conflict()
    {
        await using var fx = new FrontFixture();
        fx.Auth.AssistantActions = subject => subject == "rae" ? ["assistant:models"] : [];
        var operators = fx.Client(fx.Auth.Site("rae", FrontFixture.GalleyAudience));
        fx.Harness.Answer("POST", "/knowledge/folder/documents", 409, """{"error":"conflict","message":"A document already stands at notes.md."}""");

        (await operators.GetAsync("/knowledge/drafts")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await operators.PostAsync("/knowledge/folder/folders", Json("""{"path":"games"}"""))).StatusCode.Should().Be(HttpStatusCode.OK);
        var taken = await operators.PostAsync("/knowledge/folder/documents", Json("""{"path":"notes.md","text":"B"}"""));
        (await operators.PostAsync("/knowledge/agents/kgsm/sources/folder/remove", Json("""{"path":"games"}"""))).StatusCode.Should().Be(HttpStatusCode.OK);

        taken.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await taken.Content.ReadAsStringAsync()).Should().Contain("\"code\":\"conflict\"").And.Contain("already stands at notes.md");
        fx.Logs.Lines.Where(l => l.Contains(" changed ")).Should().Equal(
            [
                "rae changed galley: POST /knowledge/folder/folders",
                "rae changed kgsm: POST /knowledge/sources/folder/remove",
            ],
            "a read and a refused write change nothing");
    }

    [Fact]
    public async Task Hooks_take_the_models_action_and_a_change_is_sent_marked_and_logged_with_who_made_it()
    {
        await using var fx = new FrontFixture();
        fx.Auth.AssistantActions = subject => subject == "rae" ? ["assistant:models"] : [];
        var plain = fx.Client(fx.Auth.Site("una", FrontFixture.GalleyAudience));
        var operators = fx.Client(fx.Auth.Site("rae", FrontFixture.GalleyAudience));

        (await plain.GetAsync("/hooks")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await plain.PostAsync("/hooks", Json("{}"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await plain.DeleteAsync("/hooks/own-1")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        fx.Harness.Calls.Should().NotContain(c => c.PathOnly.StartsWith("/hooks"));

        await operators.GetAsync("/hooks");
        await operators.PostAsync("/hooks", Json("""{"title":"t"}"""));
        await operators.PostAsync("/hooks/try", Json("""{"tool":"t"}"""));
        await operators.PutAsync("/hooks/todo", Json("""{"on":false}"""));
        await operators.PutAsync("/hooks/own-1/text", Json("""{"title":"t"}"""));
        await operators.DeleteAsync("/hooks/own-1");

        fx.Harness.Calls.Where(c => c.PathOnly.StartsWith("/hooks")).Select(c => (c.Method, c.Path, c.Agent, c.Operator)).Should().Equal(
            ("GET", "/hooks", "galley", "rae"), ("POST", "/hooks", "galley", "rae"), ("POST", "/hooks/try", "galley", "rae"), ("PUT", "/hooks/todo", "galley", "rae"),
            ("PUT", "/hooks/own-1/text", "galley", "rae"), ("DELETE", "/hooks/own-1", "galley", "rae"));
        fx.Logs.Lines.Where(l => l.Contains(" changed ")).Should().HaveCount(5, "a read changes nothing, and trying a script runs it");
    }

    [Fact]
    public async Task Tool_switches_take_the_models_action_and_a_switch_is_sent_marked_and_logged_with_who_made_it()
    {
        await using var fx = new FrontFixture();
        fx.Auth.AssistantActions = subject => subject == "rae" ? ["assistant:models"] : [];
        var plain = fx.Client(fx.Auth.Site("una", FrontFixture.GalleyAudience));
        var operators = fx.Client(fx.Auth.Site("rae", FrontFixture.GalleyAudience));

        (await plain.GetAsync("/tools/switches")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await plain.PutAsync("/tools/switches/monitor", Json("""{"on":true}"""))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        fx.Harness.Calls.Should().NotContain(c => c.PathOnly.StartsWith("/tools/switches"));

        (await operators.GetAsync("/tools/switches")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await operators.PutAsync("/tools/switches/monitor", Json("""{"on":true}"""))).StatusCode.Should().Be(HttpStatusCode.OK);

        fx.Harness.Calls.Where(c => c.PathOnly.StartsWith("/tools/switches")).Select(c => (c.Method, c.Path, c.Agent, c.Operator)).Should().Equal(
            ("GET", "/tools/switches", "galley", "rae"), ("PUT", "/tools/switches/monitor", "galley", "rae"));
        fx.Logs.Lines.Where(l => l.Contains(" changed ")).Should().Equal(["rae changed galley: PUT /tools/switches/monitor"], "a read changes nothing");
    }

    [Fact]
    public async Task The_whole_knowledge_takes_the_assistant_token_s_models_action_reading_included()
    {
        await using var fx = new FrontFixture();
        fx.Harness.Answer("POST", "/turns", _ => Turn("hello"));
        fx.Auth.AssistantActions = subject => subject == "rae" ? ["assistant:models"] : [];
        var plain = fx.Client(fx.Auth.Site("una", FrontFixture.GalleyAudience));
        var legacyAction = fx.Client(fx.Auth.Site("kai", FrontFixture.GalleyAudience, ["galley:assistant.knowledge"]));
        var operators = fx.Client(fx.Auth.Site("rae", FrontFixture.GalleyAudience));

        (string Method, string Path)[] routes =
        [
            ("GET", "/knowledge"), ("GET", "/knowledge/agents"), ("GET", "/knowledge/browse?path=/srv"),
            ("POST", "/knowledge/directories"), ("DELETE", "/knowledge/sources/dir"), ("POST", "/knowledge/sources/dir/read"),
            ("GET", "/knowledge/sources/dir/entries?path=a"), ("GET", "/knowledge/sources/dir/document?path=a.md"),
            ("PUT", "/knowledge/sources/dir/labels"), ("POST", "/knowledge/sources/dir/remove"), ("POST", "/knowledge/sources/dir/put-back"),
            ("PUT", "/knowledge/sources/dir/description"), ("DELETE", "/knowledge/sources/dir/description?path=a.png"),
            ("POST", "/knowledge/folder/folders"), ("POST", "/knowledge/folder/documents"), ("PUT", "/knowledge/folder/documents"),
            ("POST", "/knowledge/folder/upload?folder=&name=a.pdf"), ("GET", "/knowledge/drafts"), ("PUT", "/knowledge/drafts/kn-a"),
            ("POST", "/knowledge/write-ups/wu-1/confirm"), ("DELETE", "/knowledge/write-ups/wu-1"),
            ("GET", "/knowledge/agents/kgsm"), ("GET", "/knowledge/agents/kgsm/sources/folder/entries"),
        ];
        foreach (var client in new[] { plain, legacyAction })
        {
            foreach (var (method, path) in routes)
            {
                var refused = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path) { Content = method == "GET" || method == "DELETE" ? null : Json("{}") });
                refused.StatusCode.Should().Be(HttpStatusCode.Forbidden, $"{method} {path}");
            }
        }

        fx.Harness.Calls.Should().NotContain(c => c.PathOnly.StartsWith("/knowledge"));

        foreach (var (method, path) in routes)
        {
            var answered = await operators.SendAsync(new HttpRequestMessage(new HttpMethod(method), path) { Content = method == "GET" || method == "DELETE" ? null : Json("{}") });
            answered.StatusCode.Should().Be(HttpStatusCode.OK, $"{method} {path}");
        }

        fx.Harness.Calls.Where(c => c.PathOnly.StartsWith("/knowledge")).Select(c => (c.Method, c.Path, c.Agent)).Should().Equal(
            routes.Select(r => (r.Method,
                r.Path.StartsWith("/knowledge/agents/kgsm", StringComparison.Ordinal) ? "/knowledge" + r.Path["/knowledge/agents/kgsm".Length..] : r.Path,
                (string?)(r.Path.StartsWith("/knowledge/agents/kgsm", StringComparison.Ordinal) ? "kgsm" : "galley"))),
            "the agent-named form is sent as the route itself, with the named agent in the agent header");
        fx.Harness.Calls.Where(c => c.PathOnly.StartsWith("/knowledge")).Should().OnlyContain(
            c => c.Operator == "rae", "every knowledge route is sent marked with the operator who made it");
        fx.Harness.Calls.Where(c => !c.PathOnly.StartsWith("/knowledge")).Should().OnlyContain(c => c.Operator == null);

        await plain.PostAsync("/turn", Json("""{"prompt":"hi"}"""));
        await operators.PostAsync("/turn", Json("""{"prompt":"hi"}"""));
        var turns = fx.Harness.Calls.Where(c => c.Method == "POST" && c.Path == "/turns")
            .Select(c => JsonSerializer.Deserialize(c.Body, AgentContractsJsonContext.Default.TurnRequest)!).ToList();
        turns.Select(t => (t.Person.Subject, t.MayManageKnowledge)).Should().Equal(("una", false), ("rae", true));
    }

    [Fact]
    public async Task An_upload_into_the_agents_folder_is_read_up_to_its_own_limit_and_refused_beyond_it()
    {
        await using var fx = new FrontFixture();
        fx.Auth.AssistantActions = subject => subject == "rae" ? ["assistant:models"] : [];
        var operators = fx.Client(fx.Auth.Site("rae", FrontFixture.GalleyAudience));

        // Larger than an attachment may be, within a knowledge upload's room.
        var large = new ByteArrayContent(new byte[AttachmentUploads.MaxBytes + 1024]);
        (await operators.PostAsync("/knowledge/folder/upload?folder=games&name=manual.pdf", large)).StatusCode.Should().Be(HttpStatusCode.OK);
        var sent = fx.Harness.Calls.Single(c => c.PathOnly == "/knowledge/folder/upload");
        sent.Path.Should().Be("/knowledge/folder/upload?folder=games&name=manual.pdf");
        sent.Body.Length.Should().Be(AttachmentUploads.MaxBytes + 1024);

        var tooLarge = new ByteArrayContent(new byte[KnowledgeUploads.MaxBytes + 1]);
        (await operators.PostAsync("/knowledge/folder/upload?folder=&name=big.bin", tooLarge)).StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        fx.Harness.Calls.Count(c => c.PathOnly == "/knowledge/folder/upload").Should().Be(1);
    }

    [Fact]
    public async Task The_models_take_the_assistant_token_s_models_action()
    {
        await using var fx = new FrontFixture();
        fx.Auth.AssistantActions = subject => subject == "ops" ? ["assistant:models"] : [];
        fx.Harness.Answer("GET", "/models", 200, """{"jobs":[]}""");
        var una = fx.Client(fx.Auth.Site("una", FrontFixture.GalleyAudience));
        var ops = fx.Client(fx.Auth.Site("ops", FrontFixture.GalleyAudience));

        (await una.GetAsync("/models")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        fx.Harness.Calls.Should().NotContain(c => c.PathOnly == "/models");

        (await ops.GetAsync("/models")).StatusCode.Should().Be(HttpStatusCode.OK);
        fx.Harness.Calls.Should().Contain(c => c.Method == "GET" && c.PathOnly == "/models");
    }

    [Fact]
    public async Task An_entry_s_files_reading_proposal_and_end_are_relayed_as_the_signed_in_person()
    {
        await using var fx = new FrontFixture();
        fx.Harness.Answer("POST", "/people/una/memories/ticket/read", 200);
        fx.Harness.Answer("POST", "/people/una/memories/ticket/proposal", 200);
        fx.Harness.Answer("POST", "/people/una/memories/ticket/end", 200);
        var una = fx.Client(fx.Auth.Site("una", FrontFixture.GalleyAudience));

        await una.GetAsync("/memories/ticket/files/f1");
        await una.PostAsync("/memories/ticket/read", null);
        await una.PostAsync("/memories/ticket/proposal", Json("""{"accept":true,"day":"2026-12-20"}"""));
        await una.PostAsync("/memories/ticket/end", null);

        fx.Harness.Calls.Select(c => (c.Method, c.PathOnly)).Should().Contain([
            ("GET", "/people/una/memories/ticket/files/f1"),
            ("POST", "/people/una/memories/ticket/read"),
            ("POST", "/people/una/memories/ticket/proposal"),
            ("POST", "/people/una/memories/ticket/end"),
        ]);
        fx.Harness.Calls.Single(c => c.PathOnly.EndsWith("/proposal")).Body.Should().Contain("2026-12-20");
    }

    [Fact]
    public async Task A_turn_is_opened_for_the_signed_in_person_and_answered_buffered_or_as_a_stream()
    {
        await using var fx = new FrontFixture();
        fx.Harness.Answer("POST", "/turns", _ => Turn("Hi Una"));
        var client = fx.Client(fx.Auth.Site("una", FrontFixture.GalleyAudience));
        client.DefaultRequestHeaders.Add("X-Time-Zone", "Europe/Madrid");

        var buffered = await client.PostAsync("/turn", Json("""{"prompt":"hello","conversationId":"c1","messageId":"m1","style":"voice"}"""));
        buffered.StatusCode.Should().Be(HttpStatusCode.OK);
        var answer = await buffered.Content.ReadFromJsonAsync(FrontJsonContext.Default.TurnAnswerBody);
        (answer!.Text, answer.TurnId).Should().Be(("Hi Una", 7));

        var request = JsonSerializer.Deserialize(
            fx.Harness.Calls.Single(c => c.Path == "/turns").Body, AgentContractsJsonContext.Default.TurnRequest)!;
        (request.Person.Subject, request.Person.DisplayName, request.ConversationId, request.MessageId, request.Prompt, request.TimeZone)
            .Should().Be(("una", "Person una", "c1", "m1", "hello", "Europe/Madrid"));
        request.Switches.VoiceStyle.Should().BeTrue();
        request.ProfileHash.Should().BeEmpty("the turn runs under the agent's current profile");

        using var streamed = new HttpRequestMessage(HttpMethod.Post, "/turn") { Content = Json("""{"prompt":"hello"}""") };
        streamed.Headers.Accept.ParseAdd("text/event-stream");
        var response = await client.SendAsync(streamed);
        response.Content.Headers.ContentType!.MediaType.Should().Be("text/event-stream");
        var text = await response.Content.ReadAsStringAsync();
        text.Should().Contain("event: turn.admitted").And.Contain("event: text.delta").And.Contain("event: turn.final");
    }

    [Fact]
    public async Task A_turn_needs_a_prompt_unless_answers_or_attachments_carry_the_message()
    {
        await using var fx = new FrontFixture();
        var client = fx.Client(fx.Auth.Site("una", FrontFixture.GalleyAudience));

        (await client.PostAsync("/turn", Json("{}"))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PostAsync("/turn", Json("""{"prompt":"x","resume":true}"""))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PostAsync("/turn", Json("""{"prompt":"x","delivery":"later"}"""))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        fx.Harness.Calls.Should().NotContain(c => c.Path == "/turns");
    }

    [Fact]
    public async Task A_rewind_reaches_the_harness_with_the_turn_and_is_refused_on_a_resume_or_below_zero()
    {
        await using var fx = new FrontFixture();
        fx.Harness.Answer("POST", "/turns", _ => Turn("Done"));
        var client = fx.Client(fx.Auth.Site("una", FrontFixture.GalleyAudience));

        (await client.PostAsync("/turn", Json("""{"prompt":"again","rewindThrough":0}"""))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsync("/turn", Json("""{"prompt":"again","rewindThrough":-1}"""))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PostAsync("/turn", Json("""{"resume":true,"rewindThrough":4}"""))).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var sent = fx.Harness.Calls.Where(c => c.Path == "/turns").ToList();
        sent.Should().ContainSingle();
        JsonSerializer.Deserialize(sent[0].Body, AgentContractsJsonContext.Default.TurnRequest)!.RewindThrough.Should().Be(0);
    }

    [Fact]
    public async Task A_message_the_inbox_holds_is_answered_accepted_to_a_buffered_caller()
    {
        await using var fx = new FrontFixture();
        fx.Harness.Answer("POST", "/turns", _ => new HttpResponseMessage
        {
            Content = new StringContent(
                SurfaceStream.Encode(new InputHeldFrame { Seq = 1, InputId = "i1", Delivery = "queue", ConversationId = "c1", TurnId = "t1" }),
                Encoding.UTF8, "text/event-stream"),
        });

        var response = await fx.Client(fx.Auth.Site("una", FrontFixture.GalleyAudience)).PostAsync("/turn", Json("""{"prompt":"more"}"""));

        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        (await response.Content.ReadAsStringAsync()).Should().Contain("\"inputId\":\"i1\"");
    }

    [Fact]
    public async Task The_profile_routes_relay_to_the_harness_s_with_the_same_bodies()
    {
        await using var fx = new FrontFixture();
        var client = fx.Client(fx.Auth.Site("una", FrontFixture.GalleyAudience));

        await client.GetAsync("/profile");
        await client.PutAsync("/profile/home", Json("""{"entries":[{"name":"Home","address":"1 Main St"}]}"""));
        await client.PutAsync("/profile/name", Json("""{"value":"Una"}"""));
        await client.DeleteAsync("/profile/name");

        fx.Harness.Calls.Where(c => c.PathOnly.StartsWith("/people/una/profile")).Select(c => (c.Method, c.Path, c.Body, c.Agent)).Should().Equal(
            ("GET", "/people/una/profile", "", "galley"),
            ("PUT", "/people/una/profile/home", """{"entries":[{"name":"Home","address":"1 Main St"}]}""", "galley"),
            ("PUT", "/people/una/profile/name", """{"value":"Una"}""", "galley"),
            ("DELETE", "/people/una/profile/name", "", "galley"));
    }

    [Fact]
    public async Task Whether_a_push_asks_is_the_signed_in_person_s_to_set()
    {
        await using var fx = new FrontFixture();
        var client = fx.Client(fx.Auth.Site("una", FrontFixture.GalleyAudience));

        await client.PutAsync("/permissions/always/push", Json("""{"asks":false}"""));

        fx.Harness.Calls.Where(c => c.PathOnly.Contains("/always/")).Select(c => (c.Method, c.Path, c.Body, c.Agent)).Should().Equal(
            ("PUT", "/people/una/permissions/always/push", """{"asks":false}""", "galley"));
    }

    [Fact]
    public async Task A_refusal_of_the_harness_is_answered_in_the_wire_contract_s_words()
    {
        await using var fx = new FrontFixture();
        var client = fx.Client(fx.Auth.Site("una", FrontFixture.GalleyAudience));
        fx.Harness.Answer("GET", "/people/una/conversations", 403, """{"error":"confirmation-foreign"}""");
        fx.Harness.Answer("GET", "/people/una/memories", 503, """{"error":"agent-unavailable"}""");

        var forbidden = await client.GetAsync("/conversations");
        forbidden.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await forbidden.Content.ReadAsStringAsync()).Should().Contain("\"code\":\"confirmation-foreign\"");

        var unavailable = await client.GetAsync("/memories");
        unavailable.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await unavailable.Content.ReadAsStringAsync()).Should().Contain("\"code\":\"assistant-unavailable\"");
    }

    [Fact]
    public async Task A_person_whose_site_token_lacks_the_agents_use_action_is_refused_on_every_signed_in_route()
    {
        await using var fx = new FrontFixture();
        var client = fx.Client(fx.Auth.Site("una", FrontFixture.GalleyAudience, ["galley:recipes.read"], mayUse: false));

        var refused = new[]
        {
            await client.GetAsync("/conversations"),
            await client.GetAsync("/memories/limits"),
            await client.GetAsync("/attachments/limits"),
            await client.GetAsync("/commands"),
            await client.GetAsync("/tools"),
            await client.GetAsync("/skills"),
            await client.GetAsync("/speech"),
            await client.PostAsync("/speech/say", Json("{}")),
            await client.GetAsync("/review/people"),
            await client.PostAsync("/turn", Json("""{"prompt":"hi"}""")),
            await client.GetAsync("/turns/t1/events"),
            await client.DeleteAsync("/turns/t1"),
            await client.PostAsync("/turns/t1/permissions/r1", Json("""{"reply":"once"}""")),
            await client.PostAsync("/confirm", Json("""{"handle":"h","decision":"keep","conversationId":"c1"}""")),
            await client.GetAsync("/events"),
            await client.GetAsync("/notifications"),
            await client.GetAsync("/push/key"),
            await client.GetAsync("/push/devices"),
        };

        refused.Should().OnlyContain(r => r.StatusCode == HttpStatusCode.Forbidden);
        foreach (var response in refused)
            (await response.Content.ReadAsStringAsync()).Should().Contain("\"code\":\"not-entitled\"");
        fx.Harness.Calls.Should().BeEmpty("nothing of theirs reaches the harness, and no grant is started for them");
    }

    [Fact]
    public async Task A_change_is_kept_or_undone_through_the_harness_as_the_person()
    {
        await using var fx = new FrontFixture();
        var client = fx.Client(fx.Auth.Site("una", FrontFixture.GalleyAudience));
        fx.Harness.Answer("POST", "/people/una/conversations/c1/confirmations/h1", 200,
            """{"status":"undone","result":"Restored it","at":"2026-12-01T12:00:00+00:00"}""");
        fx.Harness.Answer("POST", "/people/una/conversations/c1/confirmations/gone", 404, """{"error":"confirmation-unknown"}""");
        fx.Harness.Answer("POST", "/people/una/conversations/c1/confirmations/done", 409, """{"error":"confirmation-handled"}""");
        fx.Harness.Answer("POST", "/people/una/conversations/c1/confirmations/theirs", 403, """{"error":"confirmation-foreign"}""");

        var undone = await client.PostAsync("/confirm", Json("""{"handle":"h1","decision":"undo","conversationId":"c1"}"""));
        var result = await undone.Content.ReadFromJsonAsync(FrontJsonContext.Default.ConfirmResultFrame);
        (result!.Status, result.Success, result.Text, result.Decision).Should().Be(("undone", true, "Restored it", "undo"));
        fx.Harness.Calls.Single(c => c.PathOnly.EndsWith("/confirmations/h1")).Body.Should().Contain("\"decision\":\"undo\"");

        async Task<(HttpStatusCode, string)> DecideAsync(string handle)
        {
            var response = await client.PostAsync("/confirm", Json($$"""{"handle":"{{handle}}","decision":"keep","conversationId":"c1"}"""));
            return (response.StatusCode, (await response.Content.ReadAsStringAsync()).Split("\"code\":\"")[1].Split('"')[0]);
        }

        (await DecideAsync("gone")).Should().Be((HttpStatusCode.NotFound, "confirmation-unknown"));
        (await DecideAsync("done")).Should().Be((HttpStatusCode.Conflict, "confirmation-handled"));
        (await DecideAsync("theirs")).Should().Be((HttpStatusCode.Forbidden, "confirmation-foreign"));
        (await client.PostAsync("/confirm", Json("""{"handle":"h1","decision":"maybe","conversationId":"c1"}"""))).StatusCode
            .Should().Be(HttpStatusCode.BadRequest);
        (await client.PostAsync("/confirm", Json("""{"handle":"h1","decision":"keep"}"""))).StatusCode
            .Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task The_catalog_of_tools_and_skills_is_the_harnesss_answer_for_the_callers_agent()
    {
        await using var fx = new FrontFixture();
        var client = fx.Client(fx.Auth.Site("una", FrontFixture.GalleyAudience));
        fx.Harness.Answer("GET", "/tools", 200, """{"tools":[{"name":"list_recipes","description":"Searches.","class":"search","deferred":false,"parameters":{}}]}""");
        fx.Harness.Answer("GET", "/skills", 200, """{"skills":[{"name":"weeknight-dinners","description":"Plan dinners."}]}""");

        var tools = await client.GetStringAsync("/tools");
        var skills = await client.GetStringAsync("/skills");

        tools.Should().Contain("list_recipes").And.Contain("\"class\":\"search\"");
        skills.Should().Contain("weeknight-dinners");
        fx.Harness.Calls.Where(c => c.PathOnly is "/tools" or "/skills").Should().OnlyContain(c => c.Agent == "galley");
    }

    [Fact]
    public async Task An_answer_to_an_ask_goes_to_the_harness_as_the_person()
    {
        await using var fx = new FrontFixture();
        var client = fx.Client(fx.Auth.Site("una", FrontFixture.GalleyAudience));
        fx.Harness.Answer("POST", "/people/una/turns/t1/permissions/r1", 204, "");

        (await client.PostAsync("/turns/t1/permissions/r1", Json("""{"reply":"once"}"""))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.PostAsync("/turns/t1/permissions/r1", Json("""{"reply":"sometimes"}"""))).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        fx.Harness.Calls.Single(c => c.PathOnly == "/people/una/turns/t1/permissions/r1").Body.Should().Contain("\"reply\":\"once\"");
    }

    [Fact]
    public async Task Health_says_registered_while_the_harness_holds_each_agents_definition()
    {
        await using var fx = new FrontFixture();
        var client = fx.Client();

        var held = await (await client.GetAsync("/health")).Content.ReadFromJsonAsync(FrontJsonContext.Default.HealthBody);
        (held!.Status, held.Registered).Should().Be(("ok", true));

        fx.Harness.ProfileHash = null;
        var unheld = await (await client.GetAsync("/health?agent=galley")).Content.ReadFromJsonAsync(FrontJsonContext.Default.HealthBody);
        unheld!.Registered.Should().BeFalse();
    }

    [Fact]
    public async Task Health_asked_from_a_site_answers_for_that_sites_agent_alone()
    {
        await using var fx = new FrontFixture();
        fx.Harness.KgsmProfileHash = null;

        async Task<bool> Registered(string? origin) =>
            (await (await fx.Client(origin: origin).GetAsync("/health")).Content.ReadFromJsonAsync(FrontJsonContext.Default.HealthBody))!.Registered;

        (await Registered(FrontFixture.GalleyOrigin)).Should().BeTrue();
        (await Registered(FrontFixture.KgsmOrigin)).Should().BeFalse();
        (await Registered(null)).Should().BeFalse();
    }

    [Fact]
    public async Task An_upload_is_relayed_as_the_file_it_is_and_one_past_the_bound_is_refused_unread()
    {
        await using var fx = new FrontFixture();
        var client = fx.Client(fx.Auth.Site("una", FrontFixture.GalleyAudience));
        fx.Harness.Answer("POST", "/people/una/attachments", 200, """{"id":"a1","kind":"text","name":"n.txt","mimeType":"text/plain","size":5}""");

        var uploaded = await client.PostAsync("/attachments?name=n.txt", new StringContent("hello", Encoding.UTF8, "text/plain"));
        uploaded.StatusCode.Should().Be(HttpStatusCode.OK);
        var call = fx.Harness.Calls.Single(c => c.PathOnly == "/people/una/attachments");
        (call.Path, call.Body, call.Agent).Should().Be(("/people/una/attachments?name=n.txt", "hello", "galley"));

        var tooLarge = await client.PostAsync("/attachments?name=big", new ByteArrayContent(new byte[AttachmentUploads.MaxBytes + 1]));
        tooLarge.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        (await tooLarge.Content.ReadAsStringAsync()).Should().Contain("attachment-refused");
        fx.Harness.Calls.Count(c => c.PathOnly == "/people/una/attachments").Should().Be(1);
    }
}
