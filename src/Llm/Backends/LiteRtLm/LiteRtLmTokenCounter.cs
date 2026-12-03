using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;

using Microsoft.Extensions.Logging;

using TheKrystalShip.Llm.Context;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;
using TheKrystalShip.Llm.Tokenizers;

namespace TheKrystalShip.Llm.Backends.LiteRtLm;

/// <summary>
/// Counts a request's tokens for an on-device engine: the engine renders the prompt its chat template writes for the
/// request (<see cref="ILiteRtLmEngine.RenderAsync"/>), and the model file's own tokenizer
/// (<see cref="LiteRtLmTokenizer"/>) counts that text.
/// </summary>
/// <remarks>
/// <para>
/// The request is counted as the engine reads it when it opens a conversation from it: the leading system messages are
/// the instruction, the tools are declared, the history is the conversation's opening and the last message is what is
/// sent (<see cref="LiteRtLmWire"/> is the one place that shape is made). A prompt begins with the tokens
/// <see cref="SentencePieceEncoder.StartTokens"/> says the engine writes before it. No template is written here: the
/// engine renders every text, and a tokenizer that cannot be counted exactly (<see cref="TokenizerRefusal"/>) makes the
/// count unavailable.
/// </para>
/// <para>
/// Each message's tokens are the difference of two neighbouring prefixes of the request, each prefix rendered as the
/// prompt it would be, so a message is never tokenized apart from its neighbours and a template that folds neighbouring
/// messages into one turn moves their wrapping between two lines, never out of the total. The prefixes are counted
/// without the tools. A tool's tokens are the difference between the instruction rendered with it and without it, one
/// tool at a time. A part of the system message is a prefix of it, rendered alone, against the same message empty.
/// Parts that do not add up to the prompt as rendered whole make the count unavailable.
/// </para>
/// <para>
/// A prefix is rendered and counted once, under a hash of what the engine was asked and of what it reads with, so a
/// conversation that grows by one message costs that message and a replayed history costs nothing.
/// </para>
/// <para>
/// A request counted as <see cref="TokenCountBasis.Replayed"/> is the one a conversation opened from it would hold. The
/// engine's own conversation differs from it in what it kept (the reminder an earlier message was sent with, a reply as
/// decoded), and is counted from what the client recorded of it (<see cref="LiteRtLmHeld"/>) for the other bases.
/// </para>
/// </remarks>
public sealed partial class LiteRtLmTokenCounter : ILlmTokenCounter, IDisposable
{
    private const int Parallelism = 2;
    private const int MaxCached = 20_000;
    private static readonly TimeSpan RenderTimeout = TimeSpan.FromSeconds(60);

    private readonly ILiteRtLmEngine _engine;
    private readonly ILogger<LiteRtLmTokenCounter> _logger;
    private readonly Func<string, SentencePieceLoadResult> _load;
    private readonly LiteRtLmHeld _held;
    private readonly SemaphoreSlim _calls = new(Parallelism, Parallelism);
    private readonly ConcurrentDictionary<string, Task<int>> _counted = new(StringComparer.Ordinal);
    private readonly Lock _tokenizerLock = new();
    private string? _tokenizerFile;
    private SentencePieceLoadResult? _tokenizer;
    // 1 while counts are failing; the call that flips it logs, so concurrent failures log once.
    private int _failing;

    public LiteRtLmTokenCounter(ILiteRtLmEngine engine, ILogger<LiteRtLmTokenCounter> logger, LiteRtLmHeld? held = null)
        : this(engine, logger, ReadTokenizer, held)
    {
    }

    internal LiteRtLmTokenCounter(
        ILiteRtLmEngine engine, ILogger<LiteRtLmTokenCounter> logger, Func<string, SentencePieceLoadResult> load, LiteRtLmHeld? held = null)
    {
        _engine = engine;
        _logger = logger;
        _load = load;
        _held = held ?? new LiteRtLmHeld();
    }

    /// <summary>How many counts are held.</summary>
    internal int Cached => _counted.Count;

    public async Task<TokenCount?> CountAsync(TokenCountRequest request, CancellationToken cancellationToken = default)
    {
        if (request.Messages.Count == 0)
            return null;

        try
        {
            var count = await CountCoreAsync(request, cancellationToken).ConfigureAwait(false);
            if (count is not null && Volatile.Read(ref _failing) == 1 && Interlocked.Exchange(ref _failing, 0) == 1)
                _logger.LogInformation("The engine's tokens are counted again");

            return count;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (Interlocked.Exchange(ref _failing, 1) == 0)
                _logger.LogWarning(ex, "Could not count tokens through the engine's rendering and the model's tokenizer");
            return null;
        }
    }

    private async Task<TokenCount?> CountCoreAsync(TokenCountRequest request, CancellationToken cancellationToken)
    {
        var reading = await _engine.ReadAsync(cancellationToken).ConfigureAwait(false);
        if (reading.ModelFile is null)
            return null;
        if (Tokenizer(reading.ModelFile) is not { } encoder)
            return null;

        if (request.Basis != TokenCountBasis.Replayed
            && await CountHeldAsync(request, reading, encoder, cancellationToken).ConfigureAwait(false) is var (handled, held) && handled)
            return held;

        return await CountReplayedAsync(request, reading, encoder, cancellationToken).ConfigureAwait(false);
    }

    private async Task<TokenCount?> CountReplayedAsync(
        TokenCountRequest request, LiteRtLmReading reading, SentencePieceEncoder encoder, CancellationToken cancellationToken)
    {
        var messages = request.Messages;
        var lead = messages.TakeWhile(m => m.Role == LlmRole.System).ToList();
        var history = new List<(int Index, LlmMessage Message)>();
        for (var i = lead.Count; i < messages.Count; i++)
        {
            if (LiteRtLmWire.Meaningful(messages[i]))
                history.Add((i, messages[i] with { Images = null }));
        }

        if (lead.Count == 0 && history.Count == 0)
            return null;

        var tools = (request.Tools ?? []).Select(LiteRtLmWire.Declaration).ToList();
        var counting = new Counting(this, encoder, reading);
        var system = SystemOf(lead, lead.Count);
        var plain = history.Select(h => h.Message).ToList();

        var whole = counting.Prompt(system, tools, plain);
        if (!request.Itemized)
            return new TokenCount(await whole.WaitAsync(cancellationToken).ConfigureAwait(false), [], [], []);

        // The prefixes of the request without its tools: the leading system messages, then each message of the history.
        var cumulative = new Task<int>[lead.Count + history.Count];
        for (var k = 1; k <= lead.Count; k++)
            cumulative[k - 1] = counting.Prompt(SystemOf(lead, k), [], []);
        for (var u = 0; u < history.Count; u++)
            cumulative[lead.Count + u] = counting.Prompt(system, [], plain.GetRange(0, u + 1));

        // The instruction rendered with no tools and then with one more of them each time.
        var toolSteps = new Task<int>[tools.Count + 1];
        for (var j = 0; j <= tools.Count; j++)
            toolSteps[j] = counting.Prompt(system, tools.Take(j).ToList(), []);

        // The system message's content cut at each offset, rendered alone, against the same message with no content.
        var offsets = request.SystemPrefixes ?? [];
        var cuts = new List<Task<int>>();
        if (lead.Count > 0 && offsets.Count > 0)
        {
            cuts.Add(counting.Prompt("", [], []));
            var content = lead[0].Content;
            foreach (var offset in offsets)
                cuts.Add(counting.Prompt(content[..Math.Clamp(offset, 0, content.Length)], [], []));
        }

        var total = await whole.WaitAsync(cancellationToken).ConfigureAwait(false);
        await Task.WhenAll([.. cumulative, .. toolSteps, .. cuts]).WaitAsync(cancellationToken).ConfigureAwait(false);

        // A message that is not sent (an empty reply) adds nothing, so it takes the figure of the one before it.
        var lines = new int[messages.Count];
        var previous = 0;
        var at = 0;
        for (var i = 0; i < lead.Count; i++)
        {
            lines[i] = cumulative[at].Result - previous;
            previous = cumulative[at++].Result;
        }

        foreach (var (index, _) in history)
        {
            lines[index] = cumulative[at].Result - previous;
            previous = cumulative[at++].Result;
        }

        var toolTokens = new int[tools.Count];
        for (var j = 0; j < toolTokens.Length; j++)
            toolTokens[j] = toolSteps[j + 1].Result - toolSteps[j].Result;

        // The tools' tokens sit in the instruction's render. A template that writes them elsewhere makes the parts
        // disagree with the whole, and then no part is trusted.
        if (lines.Sum() + toolTokens.Sum() != total)
        {
            _logger.LogWarning(
                "The counted parts of a request ({Parts} tokens) do not add up to the rendered prompt ({Total}); the count is unavailable",
                lines.Sum() + toolTokens.Sum(), total);
            return null;
        }

        var prefixes = new int[cuts.Count == 0 ? 0 : offsets.Count];
        for (var k = 0; k < prefixes.Length; k++)
            prefixes[k] = cuts[k + 1].Result - cuts[0].Result;

        return new TokenCount(total, lines, toolTokens, prefixes);
    }

    // The leading system messages the engine takes as its instruction, the first `count` of them.
    private static string SystemOf(List<LlmMessage> lead, int count) =>
        string.Join("\n\n", lead.Take(count).Select(m => m.Content));

    private SentencePieceEncoder? Tokenizer(string file)
    {
        lock (_tokenizerLock)
        {
            if (_tokenizerFile != file)
            {
                _tokenizer = _load(file);
                _tokenizerFile = file;
                if (!_tokenizer.Succeeded)
                    _logger.LogWarning("The model's tokens cannot be counted: {Reason}", _tokenizer.Reason);
            }

            return _tokenizer!.Encoder;
        }
    }

    private static SentencePieceLoadResult ReadTokenizer(string file)
    {
        using var stream = File.OpenRead(file);
        return LiteRtLmTokenizer.Load(stream);
    }

    // The tokens of a prompt, rendered by the engine and counted once; the work is shared by whoever asks for the same
    // prompt and outlives the caller that started it.
    private Task<int> CountPrompt(string key, LiteRtLmRenderRequest request, SentencePieceEncoder encoder)
    {
        if (_counted.Count > MaxCached)
            _counted.Clear();

        var counting = _counted.GetOrAdd(key, _ => RenderAndCountAsync(request, encoder));
        return TokenCountCache.AwaitAsync(_counted, key, counting, CancellationToken.None);
    }

    private async Task<int> RenderAndCountAsync(LiteRtLmRenderRequest request, SentencePieceEncoder encoder)
    {
        await Task.Yield();
        await _calls.WaitAsync().ConfigureAwait(false);
        try
        {
            using var limit = new CancellationTokenSource(RenderTimeout);
            var rendered = await _engine.RenderAsync(request, limit.Token).ConfigureAwait(false);
            if (rendered.Text is not { } text)
                throw new InvalidOperationException(rendered.Error ?? "The engine rendered nothing.");
            return encoder.StartTokens + encoder.Count(text);
        }
        finally
        {
            _calls.Release();
        }
    }

    /// <summary>The prompts of one request: what the engine reads with, and the tokenizer that counts what it renders.</summary>
    private sealed class Counting(LiteRtLmTokenCounter counter, SentencePieceEncoder encoder, LiteRtLmReading reading)
    {
        /// <summary>
        /// The tokens of the prompt a conversation opened with <paramref name="system"/> and <paramref name="tools"/>
        /// renders for <paramref name="history"/>: the last message sent to it, the ones before it its opening history.
        /// No history is the conversation's opening alone.
        /// </summary>
        public Task<int> Prompt(string system, IReadOnlyList<LiteRtLmTool> tools, List<LlmMessage> history)
        {
            var messages = new List<LiteRtLmMessage>();
            for (var i = 0; i < history.Count; i += LiteRtLmWire.Run(history, i))
                messages.Add(LiteRtLmWire.Group(history.GetRange(i, LiteRtLmWire.Run(history, i))));

            var last = messages.Count > 0 ? messages[^1] : null;
            var opening = messages.Count > 0 ? messages.GetRange(0, messages.Count - 1) : messages;
            var request = new LiteRtLmRenderRequest(new LiteRtLmConversation(system, tools, opening), last);
            return counter.CountPrompt(KeyOf(request), request, encoder);
        }

        private string KeyOf(LiteRtLmRenderRequest request)
        {
            var body = JsonSerializer.SerializeToUtf8Bytes(request, LiteRtLmJsonContext.Default.LiteRtLmRenderRequest);
            var head = System.Text.Encoding.UTF8.GetBytes(reading.ModelFile + "\n" + reading.Fingerprint + "\n");
            return Convert.ToHexString(SHA256.HashData([.. head, .. body]));
        }
    }

    public void Dispose() => _calls.Dispose();
}
