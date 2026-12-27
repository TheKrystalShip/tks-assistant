using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;

using FluentAssertions;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Backends.LlamaCpp;
using TheKrystalShip.Llm.Backends.Ollama;
using TheKrystalShip.Llm.Models;
using TheKrystalShip.Llm.Profiles;

using Xunit;

namespace TheKrystalShip.Llm.Tests;

/// <summary>
/// The clients against a fake server: what the per-call options put on the wire, and the timeouts. A
/// connection that opens and then goes silent fails after the idle timeout; a stream that keeps
/// producing never does, however long it runs.
/// </summary>
public class BackendClientTests
{
    private static readonly TimeSpan Idle = TimeSpan.FromMilliseconds(300);

    private sealed class Server(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer)
        : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct));
            return await answer(request, ct);
        }
    }

    /// <summary>A response body that delivers its pieces after their delays, then ends or goes silent.</summary>
    private sealed class PacedStream(IEnumerable<(TimeSpan Delay, string Text)> pieces, bool silentAtEnd) : Stream
    {
        private readonly Queue<(TimeSpan Delay, string Text)> _pieces = new(pieces);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_pieces.TryDequeue(out var piece))
            {
                if (silentAtEnd)
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                return 0;
            }

            await Task.Delay(piece.Delay, cancellationToken);
            var bytes = Encoding.UTF8.GetBytes(piece.Text);
            bytes.CopyTo(buffer);
            return bytes.Length;
        }
    }

    /// <summary>A response body that gives its text at once and then nothing, and says when its reader waits for more.</summary>
    private sealed class HeldStream(string text) : Stream
    {
        private readonly TaskCompletionSource _waitedFor = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _given;

        public Task WaitedFor => _waitedFor.Task;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_given)
            {
                _given = true;
                return Encoding.UTF8.GetBytes(text, buffer.Span);
            }

            _waitedFor.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }

    /// <summary>A <see cref="PacedStream"/> that records being disposed, which is what closes the connection.</summary>
    private sealed class ClosingStream(IEnumerable<(TimeSpan Delay, string Text)> pieces) : Stream
    {
        private readonly PacedStream _inner = new(pieces, silentAtEnd: true);

        public bool Closed { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            _inner.ReadAsync(buffer, cancellationToken);

        protected override void Dispose(bool disposing)
        {
            Closed = true;
            base.Dispose(disposing);
        }
    }

    private static HttpResponseMessage Streaming(Stream body) => new(HttpStatusCode.OK) { Content = new StreamContent(body) };

    private static string LlamaFrame(string text) =>
        $$$"""data: {"choices":[{"index":0,"delta":{"content":"{{{text}}}"}}]}""" + "\n\n";

    private static string OllamaFrame(string text) =>
        $$$"""{"message":{"role":"assistant","content":"{{{text}}}"},"done":false}""" + "\n";

    // Gemma 4 on llama.cpp bars <|channel> without reasoning; the generic profile bars nothing.
    private static readonly ModelProfileSource Gemma = ModelProfileSource.Declared("gemma4", "12b");

    private static LlamaCppLlmClient LlamaClient(
        Server server, LlmBackendOptions? options = null, LlamaCppOptions? llamaCpp = null, ModelProfileSource? model = null,
        TimeProvider? clock = null, ILogger<LlamaCppLlmClient>? logger = null)
    {
        options ??= new LlmBackendOptions { Model = "m", IdleTimeout = Idle };
        return new LlamaCppLlmClient(
            Options.Create(options), Options.Create(llamaCpp ?? new LlamaCppOptions()), logger ?? NullLogger<LlamaCppLlmClient>.Instance,
            new ConfiguredContextWindow(Options.Create(options)), model, server, clock);
    }

    private static OllamaLlmClient OllamaClient(Server server) =>
        new(Options.Create(new LlmBackendOptions { Model = "m", Endpoint = "http://ollama.test:11434", IdleTimeout = Idle }),
            NullLogger<OllamaLlmClient>.Instance, model: null, server);

    private static async Task<List<LlmStreamChunk>> Drain(IAsyncEnumerable<LlmStreamChunk> stream, CancellationToken ct = default)
    {
        var chunks = new List<LlmStreamChunk>();
        await foreach (var chunk in stream.WithCancellation(ct))
            chunks.Add(chunk);
        return chunks;
    }

    private static IReadOnlyList<LlmMessage> Hi => [LlmMessage.User("hi")];

    // ---- per-call options on the wire -------------------------------------------------------

    [Fact]
    public async Task ABufferedLlamaCppRequest_CarriesItsSlotAndCaps_OnTheWire()
    {
        var server = new Server((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"choices":[{"message":{"role":"assistant","content":"x"}}]}"""),
        }));

        var result = await LlamaClient(server).ChatAsync(
            Hi, null, new LlmRequestOptions { Slot = 1, MaxTokens = 1, Think = false });

        result.IsSuccess.Should().BeTrue();
        var body = JsonDocument.Parse(server.Bodies.Single()).RootElement;
        body.GetProperty("id_slot").GetInt32().Should().Be(1);
        body.GetProperty("cache_prompt").GetBoolean().Should().BeTrue();
        body.GetProperty("max_tokens").GetInt32().Should().Be(1);
        body.GetProperty("stream").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task ARequestWhoseConnectionClosedWhileItWasWritten_IsSentOnceMore_AndAStreamOpens()
    {
        var attempts = 0;
        var server = new Server((_, _) => ++attempts == 1
            ? throw new HttpRequestException("Error while copying content to a stream.", new IOException("Broken pipe"))
            : Task.FromResult(Streaming(new PacedStream([(TimeSpan.Zero, LlamaFrame("hi")), (TimeSpan.Zero, "data: [DONE]\n\n")], silentAtEnd: false))));

        var chunks = await Drain(LlamaClient(server).ChatStreamAsync(Hi));

        attempts.Should().Be(2);
        server.Bodies.Should().HaveCount(2).And.OnlyContain(body => body == server.Bodies[0]);
        string.Concat(chunks.Select(c => c.ContentDelta)).Should().Be("hi");
    }

    [Fact]
    public async Task ARequestThatFailsTwice_FailsTheCall()
    {
        var server = new Server((_, _) => throw new HttpRequestException("closed", new IOException("Broken pipe")));

        var result = await LlamaClient(server).ChatAsync(Hi, null, new LlmRequestOptions { Think = false });

        result.IsSuccess.Should().BeFalse();
        server.Bodies.Should().HaveCount(2);
    }

    private static Server TokenizingServer(string tokens) => new((request, _) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(request.RequestUri!.AbsolutePath == "/tokenize"
                ? $$"""{"tokens":{{tokens}}}"""
                : """{"choices":[{"message":{"role":"assistant","content":"x"}}]}"""),
        }));

    private static JsonElement ChatBody(Server server) =>
        JsonDocument.Parse(server.Bodies.Single(b => b.Contains("\"messages\""))).RootElement;

    [Fact]
    public async Task WithoutThinking_TheBarredTokenIsResolvedOnceAndBiasedAgainstOnEveryRequest()
    {
        var server = TokenizingServer("[100]");
        var client = LlamaClient(server, model: Gemma);

        await client.ChatAsync(Hi, null, new LlmRequestOptions { Think = false });
        await client.ChatAsync(Hi, null, new LlmRequestOptions { Think = false });

        server.Bodies.Where(b => b.Contains("parse_special")).Should().ContainSingle()
            .Which.Should().Contain("\"model\"");
        server.Bodies.Where(b => b.Contains("\"messages\""))
            .Select(b => JsonDocument.Parse(b).RootElement.GetProperty("logit_bias").GetProperty("100").GetDouble())
            .Should().AllBeEquivalentTo(-100.0);
    }

    [Fact]
    public async Task WithThinking_NothingIsBarredAndTheServerIsNotAsked()
    {
        var server = TokenizingServer("[100]");

        await LlamaClient(server, model: Gemma).ChatAsync(Hi, null, new LlmRequestOptions { Think = true });

        server.Bodies.Should().NotContain(b => b.Contains("parse_special"));
        ChatBody(server).TryGetProperty("logit_bias", out _).Should().BeFalse();
    }

    [Fact]
    public async Task ATokenThatIsNotOneTokenOnTheServer_IsNotBarred()
    {
        var server = TokenizingServer("[60,124,9]");

        await LlamaClient(server, model: Gemma).ChatAsync(Hi, null, new LlmRequestOptions { Think = false });

        ChatBody(server).TryGetProperty("logit_bias", out _).Should().BeFalse();
    }

    [Fact]
    public async Task AServerThatCannotTokenize_StillAnswers_AndIsAskedAgainOnTheNextRequest()
    {
        var server = new Server((request, _) => Task.FromResult(request.RequestUri!.AbsolutePath == "/tokenize"
            ? new HttpResponseMessage(HttpStatusCode.NotFound)
            : new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"choices":[{"message":{"role":"assistant","content":"x"}}]}"""),
            }));
        var client = LlamaClient(server, model: Gemma);

        (await client.ChatAsync(Hi, null, new LlmRequestOptions { Think = false })).IsSuccess.Should().BeTrue();
        (await client.ChatAsync(Hi, null, new LlmRequestOptions { Think = false })).IsSuccess.Should().BeTrue();

        server.Bodies.Count(b => b.Contains("parse_special")).Should().Be(2);
        server.Bodies.Where(b => b.Contains("\"messages\"")).Should().OnlyContain(b => !b.Contains("logit_bias"));
    }

    [Fact]
    public async Task AStreamedLlamaCppRequest_CarriesItsSlot_OnTheWire()
    {
        var server = new Server((_, _) => Task.FromResult(Streaming(
            new PacedStream([(TimeSpan.Zero, LlamaFrame("a") + "data: [DONE]\n\n")], silentAtEnd: false))));

        var chunks = await Drain(LlamaClient(server).ChatStreamAsync(Hi, null, new LlmRequestOptions { Slot = 0 }));

        chunks.Should().Contain(c => c.ContentDelta == "a");
        var body = JsonDocument.Parse(server.Bodies.Single()).RootElement;
        body.GetProperty("id_slot").GetInt32().Should().Be(0);
        body.GetProperty("stream").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task AnOllamaRequest_NeverCarriesASlot()
    {
        var server = new Server((_, _) => Task.FromResult(Streaming(
            new PacedStream([(TimeSpan.Zero, OllamaFrame("a") + """{"message":{"content":""},"done":true}""" + "\n")], false))));

        await Drain(OllamaClient(server).ChatStreamAsync(Hi, null, new LlmRequestOptions { Slot = 1, MaxTokens = 5 }));

        var body = JsonDocument.Parse(server.Bodies.Single()).RootElement;
        body.TryGetProperty("id_slot", out _).Should().BeFalse();
        body.GetProperty("options").GetProperty("num_predict").GetInt32().Should().Be(5);
    }

    // ---- idle timeout -----------------------------------------------------------------------

    [Fact]
    public async Task ALlamaCppStreamThatGoesSilent_FailsAfterTheIdleTimeout_NotBefore()
    {
        var server = new Server((_, _) => Task.FromResult(Streaming(
            new PacedStream([(TimeSpan.Zero, LlamaFrame("a"))], silentAtEnd: true))));
        var seen = new List<LlmStreamChunk>();

        var clock = Stopwatch.StartNew();
        var run = async () =>
        {
            await foreach (var chunk in LlamaClient(server, llamaCpp: new LlamaCppOptions { HeldOutputSeconds = 0 }).ChatStreamAsync(Hi))
                seen.Add(chunk);
        };

        var failure = await run.Should().ThrowAsync<LlamaCppBackendException>();
        clock.Elapsed.Should().BeGreaterThanOrEqualTo(Idle - TimeSpan.FromMilliseconds(50)).And.BeLessThan(TimeSpan.FromSeconds(10));
        failure.Which.Message.Should().Contain("stopped responding");
        seen.Should().ContainSingle(c => c.ContentDelta == "a", "what arrived before the silence was delivered");
    }

    [Fact]
    public async Task ALlamaCppStreamThatBeginsAndThenHoldsItsOutput_EndsAsAnEmptyGeneration_AfterTheHeldOutputTime()
    {
        // The server streams its opening frame once the prompt is read, then holds back what it generates.
        var opening = """data: {"choices":[{"index":0,"delta":{"role":"assistant","content":null}}]}""" + "\n\n";
        var server = new Server((_, _) => Task.FromResult(Streaming(
            new PacedStream([(TimeSpan.Zero, opening)], silentAtEnd: true))));
        var llamaCpp = new LlamaCppOptions { HeldOutputSeconds = 1 };

        var clock = Stopwatch.StartNew();
        var chunks = await Drain(LlamaClient(server, new LlmBackendOptions { Model = "m", IdleTimeout = TimeSpan.FromMinutes(5) }, llamaCpp).ChatStreamAsync(Hi));

        clock.Elapsed.Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(950)).And.BeLessThan(TimeSpan.FromSeconds(10));
        chunks.Should().NotContain(c => c.ContentDelta != null || c.ThinkingDelta != null || c.ToolCalls != null);
        chunks[^1].Done.Should().BeTrue("the generation is closed out as finished, with nothing written");
    }

    [Theory]
    [InlineData(12, null, 12, LogLevel.Warning)]
    [InlineData(12, 3, 3, LogLevel.Information)]
    [InlineData(2, 3, 2, LogLevel.Information)]
    [InlineData(0, 3, 3, LogLevel.Information)]
    public async Task ALlamaCppStreamThatFallsSilent_EndsAsAnEmptyGeneration_AtTheShorterOfTheSettingAndTheRequestsTime(
        int setting, int? asked, int ends, LogLevel level)
    {
        var body = new HeldStream("""data: {"choices":[{"index":0,"delta":{"role":"assistant","content":null}}]}""" + "\n\n");
        var clock = new FakeTimeProvider();
        var log = new CapturingLogger<LlamaCppLlmClient>();
        var client = LlamaClient(
            new Server((_, _) => Task.FromResult(Streaming(body))), new LlmBackendOptions { Model = "m", IdleTimeout = TimeSpan.FromMinutes(5) },
            new LlamaCppOptions { HeldOutputSeconds = setting }, clock: clock, logger: log);

        var run = Drain(client.ChatStreamAsync(Hi, null, new LlmRequestOptions { EmptyAfterSilence = asked is { } s ? TimeSpan.FromSeconds(s) : null }));
        await body.WaitedFor;
        clock.Advance(TimeSpan.FromSeconds(ends) - TimeSpan.FromMilliseconds(1));
        run.IsCompleted.Should().BeFalse("the time is not over");
        clock.Advance(TimeSpan.FromMilliseconds(1));

        var chunks = await run;
        chunks.Should().ContainSingle(c => c.Done).And.NotContain(c => c.ContentDelta != null || c.ToolCalls != null);
        log.Entries.Should().ContainSingle(e => e.Message.Contains($"sent nothing for {ends}s")).Which.Level.Should().Be(level);
    }

    [Fact]
    public async Task ALlamaCppServerStillReadingThePrompt_IsGivenTheIdleTimeout_NotTheHeldOutputTime()
    {
        // Nothing at all for 1.5 s (the prompt being read), then the reply: within the idle timeout, so it stands.
        var server = new Server((_, _) => Task.FromResult(Streaming(new PacedStream(
            [(TimeSpan.FromMilliseconds(1500), LlamaFrame("late")), (TimeSpan.Zero, "data: [DONE]\n\n")], silentAtEnd: false))));
        var llamaCpp = new LlamaCppOptions { HeldOutputSeconds = 1 };

        var chunks = await Drain(LlamaClient(server, new LlmBackendOptions { Model = "m", IdleTimeout = TimeSpan.FromMinutes(5) }, llamaCpp).ChatStreamAsync(Hi));

        chunks.Should().Contain(c => c.ContentDelta == "late");
    }

    [Fact]
    public async Task ALlamaCppStreamThatKeepsProducing_NeverTimesOut_HoweverLongItRuns()
    {
        var frames = Enumerable.Range(0, 10)
            .Select(i => (TimeSpan.FromMilliseconds(120), LlamaFrame($"t{i}")))
            .Append((TimeSpan.FromMilliseconds(120), "data: [DONE]\n\n"));
        var server = new Server((_, _) => Task.FromResult(Streaming(new PacedStream(frames, silentAtEnd: false))));

        var clock = Stopwatch.StartNew();
        var chunks = await Drain(LlamaClient(server).ChatStreamAsync(Hi));

        clock.Elapsed.Should().BeGreaterThan(Idle * 3, "the whole stream outlasted the idle timeout several times over");
        chunks.Count(c => c.ContentDelta is not null).Should().Be(10);
        chunks[^1].Done.Should().BeTrue();
    }

    [Fact]
    public async Task ALlamaCppServerThatNeverAnswers_FailsAfterTheIdleTimeout()
    {
        var server = new Server(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var run = async () => await Drain(LlamaClient(server).ChatStreamAsync(Hi));

        (await run.Should().ThrowAsync<LlamaCppBackendException>()).Which.Message.Should().Contain("too long");
    }

    /// <summary>
    /// A stream the client gives up on is closed, whichever way it gives up: llama-server stops generating
    /// for a connection that closes, and a slot left generating for nobody holds up the next person's turn.
    /// </summary>
    [Fact]
    public async Task A_stream_the_caller_cancels_is_closed()
    {
        var body = new ClosingStream([(TimeSpan.Zero, LlamaFrame("a"))]);
        using var cts = new CancellationTokenSource();

        var run = async () =>
        {
            await foreach (var _ in LlamaClient(new Server((_, _) => Task.FromResult(Streaming(body)))).ChatStreamAsync(Hi, cancellationToken: cts.Token))
                cts.Cancel();
        };

        await run.Should().ThrowAsync<OperationCanceledException>();
        body.Closed.Should().BeTrue();
    }

    [Fact]
    public async Task A_stream_that_goes_silent_is_closed()
    {
        var body = new ClosingStream([(TimeSpan.Zero, LlamaFrame("a"))]);
        var heldOff = new LlamaCppOptions { HeldOutputSeconds = 0 };

        var run = async () => await Drain(LlamaClient(new Server((_, _) => Task.FromResult(Streaming(body))), llamaCpp: heldOff).ChatStreamAsync(Hi));

        await run.Should().ThrowAsync<Exception>();
        body.Closed.Should().BeTrue();
    }

    [Fact]
    public async Task A_stream_whose_output_is_held_back_is_closed_as_it_ends()
    {
        var body = new ClosingStream([(TimeSpan.Zero, LlamaFrame("a"))]);
        var held = new LlamaCppOptions { HeldOutputSeconds = 1 };

        await Drain(LlamaClient(new Server((_, _) => Task.FromResult(Streaming(body))), llamaCpp: held).ChatStreamAsync(Hi));

        body.Closed.Should().BeTrue("closing the connection is what stops the server generating");
    }

    [Fact]
    public async Task A_stream_its_reader_stops_reading_is_closed()
    {
        var body = new ClosingStream([(TimeSpan.Zero, LlamaFrame("a")), (TimeSpan.Zero, LlamaFrame("b"))]);

        await foreach (var _ in LlamaClient(new Server((_, _) => Task.FromResult(Streaming(body)))).ChatStreamAsync(Hi))
            break;

        body.Closed.Should().BeTrue();
    }

    [Fact]
    public async Task TheCallersOwnCancellation_IsNotMistakenForAStall()
    {
        var server = new Server((_, _) => Task.FromResult(Streaming(
            new PacedStream([(TimeSpan.Zero, LlamaFrame("a"))], silentAtEnd: true))));
        using var cts = new CancellationTokenSource();

        var run = async () =>
        {
            await foreach (var _ in LlamaClient(server).ChatStreamAsync(Hi, cancellationToken: cts.Token))
                cts.Cancel();
        };

        await run.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task AnOllamaStreamThatGoesSilent_FailsAfterTheIdleTimeout()
    {
        var server = new Server((_, _) => Task.FromResult(Streaming(
            new PacedStream([(TimeSpan.Zero, OllamaFrame("a"))], silentAtEnd: true))));

        var run = async () => await Drain(OllamaClient(server).ChatStreamAsync(Hi));

        (await run.Should().ThrowAsync<OllamaBackendException>()).Which.Message.Should().Contain("stopped responding");
    }

    [Fact]
    public async Task AnOllamaStreamThatKeepsProducing_NeverTimesOut()
    {
        var frames = Enumerable.Range(0, 10)
            .Select(i => (TimeSpan.FromMilliseconds(120), OllamaFrame($"t{i}")))
            .Append((TimeSpan.FromMilliseconds(120), """{"message":{"content":""},"done":true}""" + "\n"));
        var server = new Server((_, _) => Task.FromResult(Streaming(new PacedStream(frames, silentAtEnd: false))));

        var clock = Stopwatch.StartNew();
        var chunks = await Drain(OllamaClient(server).ChatStreamAsync(Hi));

        clock.Elapsed.Should().BeGreaterThan(Idle * 3);
        chunks.Count(c => c.ContentDelta is not null).Should().Be(10);
    }

    [Fact]
    public async Task ABufferedCall_IsCappedAsAWhole_BecauseItHasNoIdleSignal()
    {
        var options = new LlmBackendOptions { Model = "m", TimeoutSeconds = 1, IdleTimeout = TimeSpan.FromMinutes(5) };
        var server = new Server(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var clock = Stopwatch.StartNew();
        var result = await LlamaClient(server, options).ChatAsync(Hi);

        result.IsFailure.Should().BeTrue();
        result.Error.Should().Contain("too long");
        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
    }
}
