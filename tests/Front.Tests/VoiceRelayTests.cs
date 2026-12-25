using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Assistant.Front.Tests;

public class VoiceRelayTests
{
    [Fact]
    public async Task The_voice_routes_act_on_the_harness_for_the_signed_in_person_and_no_other()
    {
        await using var fx = new FrontFixture();
        var client = fx.Client(fx.Auth.Site("una", FrontFixture.GalleyAudience));
        const string Open = """{"conversationId":"c1","opener":"button"}""";

        // The page names another person in every place it can; the harness is only ever asked about the signed-in one.
        await client.PutAsync("/voice?subject=other", RelayTests.Json(Open));
        await client.GetAsync("/voice");
        await client.PostAsync("/voice/alive", new StringContent(""));
        await client.DeleteAsync("/voice");

        var voice = fx.Harness.Calls.Where(c => c.PathOnly.Contains("/voice")).ToList();
        voice.Select(c => (c.Method, c.PathOnly)).Should().Equal(
            ("PUT", "/people/una/voice"), ("GET", "/people/una/voice"), ("POST", "/people/una/voice/alive"), ("DELETE", "/people/una/voice"));
        voice.Should().OnlyContain(c => c.Agent == "galley" && c.Authorization == null);
        JsonSerializer.Deserialize(voice[0].Body, AgentContractsJsonContext.Default.VoiceOpen)!.ConversationId.Should().Be("c1");
    }

    [Fact]
    public async Task A_page_cannot_grant_its_session_drawing_or_the_knowledge_or_another_name_through_the_body()
    {
        await using var fx = new FrontFixture();
        fx.Auth.AssistantActions = subject => subject == "rae" ? ["assistant:images"] : [];
        const string Greedy = """{"conversationId":"c1","opener":"button","mayDraw":true,"mayManageKnowledge":true,"displayName":"Root"}""";

        await fx.Client(fx.Auth.Site("una", FrontFixture.GalleyAudience)).PutAsync("/voice", RelayTests.Json(Greedy));
        await fx.Client(fx.Auth.Site("rae", FrontFixture.GalleyAudience)).PutAsync("/voice", RelayTests.Json(Greedy));

        var opened = fx.Harness.Calls.Where(c => c.Method == "PUT" && c.PathOnly.EndsWith("/voice"))
            .Select(c => (c.PathOnly, Open: JsonSerializer.Deserialize(c.Body, AgentContractsJsonContext.Default.VoiceOpen)!)).ToList();
        opened.Select(o => (o.PathOnly, o.Open.MayDraw, o.Open.MayManageKnowledge, o.Open.DisplayName)).Should().Equal(
            ("/people/una/voice", false, false, "Person una"), ("/people/rae/voice", true, false, "Person rae"));
        opened.Should().OnlyContain(o => o.Open.ConversationId == "c1" && o.Open.Opener == "button");
    }

    [Fact]
    public async Task An_utterance_reaches_the_signed_in_persons_session_with_its_type_and_vocabulary()
    {
        await using var fx = new FrontFixture();
        var client = fx.Client(fx.Auth.Site("una", FrontFixture.GalleyAudience));
        var audio = new ByteArrayContent([1, 2, 3, 4]);
        audio.Headers.ContentType = MediaTypeHeaderValue.Parse("audio/L16; rate=16000");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/voice/utterances") { Content = audio };
        request.Headers.Add("X-Speech-Vocabulary", "WyJhIl0");

        (await client.SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsync("/voice/utterances", RelayTests.Json("""{"text":"next"}"""))).StatusCode.Should().Be(HttpStatusCode.OK);

        var sent = fx.Harness.Calls.Where(c => c.PathOnly == "/people/una/voice/utterances").ToList();
        sent.Should().HaveCount(2);
        sent[0].ContentType.Should().StartWith("audio/L16");
        sent[0].Vocabulary.Should().Be("WyJhIl0");
        sent[1].ContentType.Should().StartWith("application/json");
        sent[1].Body.Should().Be("""{"text":"next"}""");
    }

    [Fact]
    public async Task A_segment_that_continues_an_utterance_and_a_settle_reach_the_harness_with_what_they_name()
    {
        await using var fx = new FrontFixture();
        var client = fx.Client(fx.Auth.Site("una", FrontFixture.GalleyAudience));
        await client.PutAsync("/voice", RelayTests.Json("""{"conversationId":"c1","opener":"button","endpointing":"harness"}"""));
        var audio = new ByteArrayContent([1, 2, 3, 4]);
        audio.Headers.ContentType = MediaTypeHeaderValue.Parse("audio/L16; rate=16000");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/voice/utterances") { Content = audio };
        request.Headers.Add("X-Voice-Continues", "ut_one");

        (await client.SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsync("/voice/utterances", RelayTests.Json("""{"continues":"ut_two"}"""))).StatusCode.Should().Be(HttpStatusCode.OK);

        JsonSerializer.Deserialize(
            fx.Harness.Calls.Single(c => c.Method == "PUT" && c.PathOnly == "/people/una/voice").Body, AgentContractsJsonContext.Default.VoiceOpen)!.Endpointing.Should().Be("harness");
        var sent = fx.Harness.Calls.Where(c => c.PathOnly == "/people/una/voice/utterances").ToList();
        sent[0].Continues.Should().Be("ut_one");
        sent[1].Continues.Should().BeNull();
        sent[1].Body.Should().Be("""{"continues":"ut_two"}""");
    }

    [Fact]
    public async Task What_a_muted_page_hears_reaches_the_harness_marked_and_a_site_may_send_the_mark()
    {
        await using var fx = new FrontFixture();
        var client = fx.Client(fx.Auth.Site("una", FrontFixture.GalleyAudience));
        var audio = new ByteArrayContent([1, 2, 3, 4]);
        audio.Headers.ContentType = MediaTypeHeaderValue.Parse("audio/L16; rate=16000");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/voice/utterances") { Content = audio };
        request.Headers.Add("X-Voice-Muted", "1");

        (await client.SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.OK);

        fx.Harness.Calls.Single(c => c.PathOnly == "/people/una/voice/utterances").Muted.Should().Be("1");
        TheKrystalShip.Assistant.Front.Relay.Cors.AllowedHeaders.Split(", ").Should().Contain("X-Voice-Muted");
    }

    [Fact]
    public async Task The_harness_s_refusal_of_a_closed_session_reaches_the_page_with_its_code()
    {
        await using var fx = new FrontFixture();
        fx.Harness.Answer("POST", "/people/una/voice/alive", 409, """{"error":"voice-closed"}""");

        var response = await fx.Client(fx.Auth.Site("una", FrontFixture.GalleyAudience)).PostAsync("/voice/alive", new StringContent(""));

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await response.Content.ReadAsStringAsync()).Should().Contain("voice-closed");
    }

    [Fact]
    public async Task A_read_of_no_session_is_not_found_and_an_utterance_to_none_a_conflict()
    {
        await using var fx = new FrontFixture();
        fx.Harness.Answer("GET", "/people/una/voice", 404, """{"error":"voice-closed"}""");
        fx.Harness.Answer("POST", "/people/una/voice/utterances", 409, """{"error":"voice-closed"}""");
        var client = fx.Client(fx.Auth.Site("una", FrontFixture.GalleyAudience));

        var read = await client.GetAsync("/voice");
        var spoken = await client.PostAsync("/voice/utterances", RelayTests.Json("""{"text":"hello"}"""));

        (read.StatusCode, spoken.StatusCode).Should().Be((HttpStatusCode.NotFound, HttpStatusCode.Conflict));
        (await read.Content.ReadAsStringAsync()).Should().Contain("\"code\":\"voice-closed\"");
    }

    [Fact]
    public async Task A_voice_route_without_a_token_is_refused_and_asks_the_harness_nothing()
    {
        await using var fx = new FrontFixture();

        (await fx.Client().PutAsync("/voice", RelayTests.Json("{}"))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        fx.Harness.Calls.Should().BeEmpty();
    }
}
