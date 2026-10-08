using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

using FluentAssertions;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Service.Speech;
using TheKrystalShip.Agent.Service.Turns;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

using Xunit;

namespace TheKrystalShip.Agent.Service.Tests;

/// <summary>
/// The turn engine through its routes: a turn streamed to whoever asked, watched from a second surface,
/// queued behind another, stopped, read aloud, and answered whole; the conversation routes; <c>/confirm</c>.
/// </summary>
public sealed class TurnEngineTests : IAsyncDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly TestHost _host = new();

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    private SyncConversations Conversations =>
        new(_host.Services.GetRequiredService<IConversationStore>());

    [Fact]
    public async Task A_streamed_turn_opens_with_its_attach_then_the_runners_frames_each_named_in_band()
    {
        await using var stream = await SseStream.TurnAsync(_host.As("ana"), "wave", "chat-1");

        var frames = await stream.UntilAsync(TurnStream.Done);

        frames.Select(f => f.Name).Should().Equal(
            ConversationStream.TurnAttach, TurnStream.TextDelta, TurnStream.ToolStart, TurnStream.ToolResult,
            TurnStream.CommandProposed, "launch", TurnStream.TextDelta, TurnStream.Done);
        frames.Should().OnlyContain(f => f.Data.GetProperty("type").GetString() == f.Name);

        var attach = frames[0].Data;
        attach.GetProperty("conversationId").GetString().Should().Be("chat-1");
        attach.GetProperty("prompt").GetString().Should().Be("wave");
        attach.GetProperty("thinking").ValueKind.Should().Be(JsonValueKind.Null, "an absent reasoning is written as null");

        var start = frames[2].Data;
        start.GetProperty("label").GetString().Should().Be("Looking around");
        frames[3].Data.TryGetProperty("result", out _).Should().BeFalse("a tool with no card omits the field");

        var done = frames[^1].Data;
        done.GetProperty("text").GetString().Should().Be("Hello. You said wave.");
        done.GetProperty("turnId").GetInt64().Should().Be(7);
        done.GetProperty("usage").GetProperty("contextWindow").GetInt32().Should().Be(100);
    }

    [Fact]
    public async Task A_surface_attaching_mid_turn_is_handed_the_turn_so_far_and_then_the_rest()
    {
        _host.Runner.Gate("hold");
        var client = _host.As("bea");
        await using var events = await SseStream.EventsAsync(client);
        var hello = await events.NextAsync();
        hello.Name.Should().Be(ConversationStream.Hello);
        var streamId = hello.Data.GetProperty("streamId").GetString()!;

        await using var turn = await SseStream.TurnAsync(_host.As("bea"), "hold on", "chat-2");
        (await turn.NextAsync()).Name.Should().Be(ConversationStream.TurnAttach);
        (await turn.NextAsync()).Name.Should().Be(TurnStream.TextDelta);

        var attach = await PostAsync(client, "/events/attach", new { conversationId = "chat-2" }, streamId);
        attach.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var snapshot = await events.NextOfAsync(ConversationStream.TurnAttach);
        snapshot.Data.GetProperty("text").GetString().Should().Be("Hello. ");
        snapshot.Data.GetProperty("state").GetString().Should().Be("running");

        _host.Runner.Open("hold");
        var rest = await events.UntilAsync(TurnStream.Done);
        rest.Select(f => f.Name).Should().Contain([TurnStream.ToolStart, TurnStream.CommandProposed, "launch"]);

        // Its own frames went to the surface that asked; the event stream hears that the chat moved.
        var activity = await events.NextOfAsync(ConversationStream.Activity);
        activity.Data.GetProperty("conversationId").GetString().Should().Be("chat-2");
    }

    [Fact]
    public async Task A_late_watcher_is_told_the_proposals_but_not_a_frame_of_the_products_own()
    {
        _host.Runner.Gate("late");
        await using var first = await SseStream.TurnAsync(_host.As("cai"), "late proposal", "chat-3");
        await first.NextAsync();
        await first.NextAsync();

        var registry = _host.Services.GetRequiredService<ITurnRegistry>();
        var session = registry.Running("web:cai:chat-3")!;
        _host.Runner.Open("late");
        await first.UntilAsync(TurnStream.Done);

        var snapshot = session.Snapshot([]);
        snapshot.Proposals.Should().HaveCount(1);
        snapshot.Tools.Should().ContainSingle(t => t.State == "done" && t.Summary == "Nothing here.");
        JsonSerializer.Serialize(snapshot, AssistantWire.Json).Should().NotContain("product's own");
    }

    [Fact]
    public async Task A_second_turn_waits_behind_the_first_and_a_fifth_is_refused()
    {
        _host.Runner.Gate("block");
        await using var running = await SseStream.TurnAsync(_host.As("dan"), "block one", "chat-4");
        await running.NextAsync();

        var waiting = new List<SseStream>();
        for (var i = 0; i < 3; i++)
        {
            var queued = await SseStream.TurnAsync(_host.As("dan"), $"next {i}", "chat-4");
            (await queued.NextAsync()).Data.GetProperty("state").GetString().Should().Be("queued");
            waiting.Add(queued);
        }

        var refused = await _host.As("dan").SendAsync(TurnRequest("one too many", "chat-4", stream: true));
        refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetProperty("code")
            .GetString().Should().Be("queue_full");

        _host.Runner.Open("block");
        foreach (var queued in waiting)
        {
            var frames = await queued.UntilAsync(TurnStream.Done);
            frames.Should().Contain(f => f.Name == ConversationStream.TurnAttach
                && f.Data.GetProperty("state").GetString() == "running", "it is told when its place comes up");
            await queued.DisposeAsync();
        }

        _host.Runner.Ran.Should().Equal("block one", "next 0", "next 1", "next 2");
    }

    [Fact]
    public async Task A_stop_is_only_its_owners_and_ends_the_turn_with_what_it_had_said()
    {
        _host.Runner.Gate("stop");
        await using var turn = await SseStream.TurnAsync(_host.As("eve"), "stop me", "chat-5");
        var attach = await turn.NextAsync();
        var turnId = attach.Data.GetProperty("turnId").GetString()!;
        await turn.NextAsync();

        (await _host.As("mallory").DeleteAsync($"/turns/{turnId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _host.As("eve").DeleteAsync($"/turns/{turnId}")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var done = (await turn.UntilAsync(TurnStream.Done))[^1];
        done.Data.GetProperty("text").GetString().Should().Be("Hello. ");
        done.Data.GetProperty("turnId").GetInt64().Should().Be(0, "a stopped turn names nothing to rate");
    }

    [Fact]
    public async Task The_asking_surface_misses_no_frame_even_one_produced_the_instant_the_turn_starts()
    {
        // A frame of the product's own is not restated in a snapshot, so a watcher attached after the turn
        // produced one would never see it. The asking surface is attached before the turn runs.
        await using var host = new TestHost(services => services.AddSingleton<IAssistantTurnRunner>(new InstantRunner()));

        for (var i = 0; i < 25; i++)
        {
            await using var turn = await SseStream.TurnAsync(host.As("lia"), $"instant {i}", $"chat-instant-{i}");
            var frames = await turn.UntilAsync(TurnStream.Done);
            frames.Select(f => f.Name).Should().Equal(ConversationStream.TurnAttach, "launch", TurnStream.Done);
            frames[0].Data.GetProperty("state").GetString().Should().Be("running");
        }
    }

    [Fact]
    public async Task A_turn_asked_to_be_spoken_says_every_sentence_before_it_is_done()
    {
        var voice = new EchoVoice();
        await using var host = new TestHost(services => services.AddSingleton<ISpokenReplies>(voice));

        var request = TurnRequest("speak", "chat-6", stream: true);
        request.Content = JsonContent.Create(new { prompt = "speak", conversationId = "chat-6", speak = true });
        await using var turn = await SseStream.OpenAsync(host.As("fay"), request);

        var frames = await turn.UntilAsync(TurnStream.Done);
        var audio = frames.Where(f => f.Name == TurnStream.AudioDelta).ToList();
        audio.Should().HaveCount(2);
        audio.Select(f => f.Data.GetProperty("seq").GetInt32()).Should().Equal(0, 1);
        audio[0].Data.GetProperty("mime").GetString().Should().Be("audio/test");
        frames[^1].Name.Should().Be(TurnStream.Done);
    }

    [Fact]
    public async Task A_turn_asked_for_whole_is_answered_whole()
    {
        var reply = await _host.As("gus").SendAsync(TurnRequest("whole", "chat-7", stream: false));

        reply.StatusCode.Should().Be(HttpStatusCode.OK);
        var answer = await reply.Content.ReadFromJsonAsync<JsonElement>();
        answer.GetProperty("text").GetString().Should().Be("Hello. You said whole.");
        answer.GetProperty("proposals").GetArrayLength().Should().Be(1);
        answer.GetProperty("turnId").GetInt64().Should().Be(7);
        answer.GetProperty("failed").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task A_turn_without_a_prompt_or_a_caller_is_refused()
    {
        (await _host.As("hal").PostAsJsonAsync("/turn", new { prompt = " " }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await _host.Anonymous().PostAsJsonAsync("/turn", new { prompt = "hi" }))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task The_conversations_are_the_callers_own_and_read_back_whole()
    {
        Seed("web:ivy:chat-8", "first");
        var turnId = Seed("web:ivy:chat-8", "second");
        Seed("web:someone-else:chat-8", "not hers");
        var client = _host.As("ivy");

        var list = await client.GetFromJsonAsync<JsonElement>("/conversations");
        list.EnumerateArray().Select(r => r.GetProperty("id").GetString()).Should().Equal("chat-8");
        list[0].GetProperty("turnCount").GetInt32().Should().Be(2);

        var read = await client.GetFromJsonAsync<JsonElement>("/conversations/chat-8");
        read.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("turn").GetProperty("prompt").GetString())
            .Should().Equal("first", "second");
        read.GetProperty("pending").GetArrayLength().Should().Be(0);

        (await client.PostAsJsonAsync($"/conversations/chat-8/turns/{turnId}/feedback", new { rating = "sideways" }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync($"/conversations/chat-8/turns/{turnId}/feedback", new { rating = "down", note = "wrong" }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.PostAsJsonAsync("/conversations/chat-8/turns/999999/feedback", new { rating = "up" }))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);

        var rated = await client.GetFromJsonAsync<JsonElement>("/conversations/chat-8");
        rated.GetProperty("entries")[1].GetProperty("feedback").GetProperty("note").GetString().Should().Be("wrong");

        (await client.DeleteAsync("/conversations/chat-8")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.GetFromJsonAsync<JsonElement>("/conversations")).GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task A_confirmation_is_refused_cleanly_answered_whole_or_streamed_with_its_steps()
    {
        var client = _host.As("jon");

        var refused = await client.PostAsJsonAsync("/confirm", new { token = "refuse" });
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var whole = await client.PostAsJsonAsync("/confirm", new { token = "go" });
        (await whole.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("text").GetString()
            .Should().Be("Waved for User jon.");

        var request = new HttpRequestMessage(HttpMethod.Post, "/confirm") { Content = JsonContent.Create(new { token = "go" }) };
        request.Headers.Accept.ParseAdd("text/event-stream");
        await using var streamed = await SseStream.OpenAsync(client, request);
        var frames = await streamed.UntilAsync(TurnStream.Result);
        frames.Select(f => f.Name).Should().Equal(TurnStream.Progress, TurnStream.Progress, TurnStream.Result);
        frames[^1].Data.GetProperty("success").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task An_assistant_without_a_voice_says_so()
    {
        var speech = await _host.As("kim").GetFromJsonAsync<JsonElement>("/speech");
        speech.GetProperty("hear").GetBoolean().Should().BeFalse();
        speech.GetProperty("speak").GetBoolean().Should().BeFalse();

        var heard = await _host.As("kim").PostAsync("/transcribe", new ByteArrayContent(new byte[32]));
        heard.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }

    private long Seed(string conversationId, string prompt) => Conversations.AppendTurn(new ConversationTurnRecord
    {
        ConversationId = conversationId,
        StartedAt = DateTimeOffset.UtcNow,
        CompletedAt = DateTimeOffset.UtcNow,
        UserPrompt = prompt,
        SystemPromptHash = "h",
        Tools = [],
        Iterations = 1,
        Outcome = TurnOutcome.Ok,
        Think = false,
        Final = "ok",
    });

    private static HttpRequestMessage TurnRequest(string prompt, string chat, bool stream)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/turn")
        {
            Content = JsonContent.Create(new { prompt, conversationId = chat }),
        };
        if (stream)
            request.Headers.Accept.ParseAdd("text/event-stream");
        return request;
    }

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, string path, object body, string origin)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        request.Headers.Add(AssistantHeaders.Origin, origin);
        return client.SendAsync(request);
    }

    /// <summary>A turn that puts a product's frame out before anything else, with no wait at all.</summary>
    private sealed class InstantRunner : IAssistantTurnRunner
    {
        public async IAsyncEnumerable<TurnFrame> RunAsync(
            AssistantTurnContext turn, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            yield return new TurnFrame("launch", new { name = "at once" });
            yield return new TurnFrame(TurnStream.Done, new DoneEvent("", DateTimeOffset.UtcNow));
            await Task.CompletedTask;
        }
    }

    /// <summary>A voice that "says" each sentence as its own text.</summary>
    private sealed class EchoVoice : ISpokenReplies
    {
        public bool Available => true;

        public ISpokenReply Begin(Action<int, string, byte[]> emit, CancellationToken ct) => new Reply(emit);

        private sealed class Reply(Action<int, string, byte[]> emit) : ISpokenReply
        {
            private readonly StringBuilder _pending = new();
            private int _seq;

            public void Take(string delta) => _pending.Append(delta);

            public Task FinishAsync()
            {
                foreach (var sentence in _pending.ToString().Split(". ", StringSplitOptions.RemoveEmptyEntries))
                    emit(_seq++, "audio/test", Encoding.UTF8.GetBytes(sentence));
                return Task.CompletedTask;
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    /// <summary>One frame read off a Server-Sent Events response.</summary>
    private sealed record SseFrame(string Name, JsonElement Data);

    /// <summary>Reads frames off a streaming response, one at a time, ignoring comments.</summary>
    private sealed class SseStream : IAsyncDisposable
    {
        private readonly HttpResponseMessage _response;
        private readonly StreamReader _reader;

        private SseStream(HttpResponseMessage response, Stream body)
        {
            _response = response;
            _reader = new StreamReader(body);
        }

        public static Task<SseStream> TurnAsync(HttpClient client, string prompt, string chat) =>
            OpenAsync(client, TurnRequest(prompt, chat, stream: true));

        public static Task<SseStream> EventsAsync(HttpClient client) =>
            OpenAsync(client, new HttpRequestMessage(HttpMethod.Get, "/events"));

        public static async Task<SseStream> OpenAsync(HttpClient client, HttpRequestMessage request)
        {
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            return new SseStream(response, await response.Content.ReadAsStreamAsync());
        }

        public async Task<SseFrame> NextAsync()
        {
            using var timeout = new CancellationTokenSource(Patience);
            string? name = null;
            while (true)
            {
                var line = await _reader.ReadLineAsync(timeout.Token)
                    ?? throw new InvalidOperationException("The stream ended.");
                if (line.StartsWith("event: ", StringComparison.Ordinal))
                    name = line["event: ".Length..];
                else if (line.StartsWith("data: ", StringComparison.Ordinal))
                    return new SseFrame(name!, JsonDocument.Parse(line["data: ".Length..]).RootElement.Clone());
            }
        }

        public async Task<SseFrame> NextOfAsync(string name)
        {
            while (true)
            {
                var frame = await NextAsync();
                if (frame.Name == name)
                    return frame;
            }
        }

        public async Task<List<SseFrame>> UntilAsync(string last)
        {
            var frames = new List<SseFrame>();
            while (true)
            {
                var frame = await NextAsync();
                frames.Add(frame);
                if (frame.Name == last)
                    return frames;
            }
        }

        public ValueTask DisposeAsync()
        {
            _reader.Dispose();
            _response.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
