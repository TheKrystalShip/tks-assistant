using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Context;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;
using TheKrystalShip.Llm.Profiles;

namespace TheKrystalShip.Llm.Backends.LlamaCpp;

/// <summary>
/// Counts a request's tokens through llama-server: <c>POST /apply-template</c> renders the prompt its chat template
/// writes for the request, and <c>POST /tokenize</c> counts that text with the model's own tokenizer.
/// </summary>
/// <remarks>
/// <para>
/// The request counted is the one <see cref="LlamaCppLlmClient"/> sends: <see cref="LlamaCppRequestBuilder"/> builds
/// it, so the template sees the messages, the tool definitions and the reasoning variable the model will see. Only
/// the fields the template reads go to <c>/apply-template</c>.
/// </para>
/// <para>
/// Each message's tokens are the difference of two neighbouring prefixes of the conversation: the prompt the first
/// <c>i + 1</c> messages render, tokenized, less that of the first <c>i</c>. A message is never tokenized apart from
/// its neighbours, because a tokenizer joins text across a boundary. The prefixes of a request are counted without the
/// tools. The tools' tokens are the difference between the first message rendered with them and without them, one
/// tool at a time. The first message also carries what the template writes around the whole prompt. A template that
/// folds neighbouring messages into one turn moves their wrapping between two lines, never out of the total.
/// </para>
/// <para>
/// A prefix is counted once. Every count is cached under a hash of the prefix's rendered request and the server's
/// restart epoch, so a conversation that grows by one message costs the counting of that message, and a replayed
/// history costs nothing. A restart of the server, which may load another model, starts the cache over.
/// </para>
/// <para>
/// Messages are counted without their images; an image costs what <see cref="ILlmImageInput"/> says. A count that
/// cannot be made, or whose parts do not add up to the whole prompt as the template renders it, is unavailable (null).
/// </para>
/// </remarks>
public sealed class LlamaCppTokenCounter : ILlmTokenCounter, IDisposable
{
    private const string TemplatePath = "/apply-template";
    private const string TokenizePath = "/tokenize";
    private const int Parallelism = 4;
    private const int MaxCached = 50_000;
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(20);

    private readonly HttpClient _httpClient;
    private readonly LlmBackendOptions _options;
    private readonly LlamaCppOptions _llamaCpp;
    private readonly LlamaCppContextWindow _window;
    private readonly ModelProfileSource _model;
    private readonly ILogger<LlamaCppTokenCounter> _logger;
    private readonly SemaphoreSlim _calls = new(Parallelism, Parallelism);
    private readonly ConcurrentDictionary<string, Task<int>> _counted = new(StringComparer.Ordinal);
    // 1 while counts are failing; the call that flips it logs, so concurrent failures log once.
    private int _failing;

    public LlamaCppTokenCounter(
        LlamaCppContextWindow window,
        IOptions<LlmBackendOptions> options,
        IOptions<LlamaCppOptions> llamaCppOptions,
        ILogger<LlamaCppTokenCounter> logger,
        ModelProfileSource? model = null)
        : this(window, options, llamaCppOptions, logger, model, handler: null)
    {
    }

    internal LlamaCppTokenCounter(
        LlamaCppContextWindow window,
        IOptions<LlmBackendOptions> options,
        IOptions<LlamaCppOptions> llamaCppOptions,
        ILogger<LlamaCppTokenCounter> logger,
        ModelProfileSource? model,
        HttpMessageHandler? handler)
    {
        _window = window;
        _options = options.Value;
        _llamaCpp = llamaCppOptions.Value;
        _model = model ?? ModelProfileSource.Generic(LlmProvider.LlamaCpp);
        _logger = logger;
        _httpClient = new HttpClient(handler ?? new SocketsHttpHandler
        {
            ConnectTimeout = _options.ConnectTimeout,
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(3),
        })
        {
            BaseAddress = new Uri(_options.Endpoint),
            Timeout = Timeout.InfiniteTimeSpan,
        };

        if (!string.IsNullOrWhiteSpace(_llamaCpp.ApiKey))
            _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _llamaCpp.ApiKey);
    }

    /// <summary>How many counts are held.</summary>
    internal int Cached => _counted.Count;

    public async Task<TokenCount?> CountAsync(TokenCountRequest request, CancellationToken cancellationToken = default)
    {
        if (request.Messages.Count == 0)
            return null;
        using var here = _window.TryEnter();
        if (here is null)
            return null;

        try
        {
            var count = await CountCoreAsync(request, cancellationToken).ConfigureAwait(false);
            if (count is not null && Volatile.Read(ref _failing) == 1 && Interlocked.Exchange(ref _failing, 0) == 1)
                _logger.LogInformation("The model server counts tokens again");

            return count;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (Interlocked.Exchange(ref _failing, 1) == 0)
                _logger.LogWarning(ex, "Could not count tokens through the model server's {Template} and {Tokenize}", TemplatePath, TokenizePath);

            return null;
        }
    }

    private async Task<TokenCount?> CountCoreAsync(TokenCountRequest request, CancellationToken cancellationToken)
    {
        var messages = request.Messages.Any(m => m.Images is { Count: > 0 })
            ? request.Messages.Select(m => m.Images is { Count: > 0 } ? m with { Images = null } : m).ToList()
            : request.Messages;
        var built = LlamaCppRequestBuilder.Build(
            _options, _llamaCpp, messages, request.Tools, stream: false, request.Options, _model);
        var toolList = built.Tools ?? [];
        var epoch = _window.Epoch;

        var whole = new Chain(Config(built, toolList, epoch), built.Messages);
        var total = await CountPrefixAsync(whole, built.Messages.Count, cancellationToken).ConfigureAwait(false);
        if (!request.Itemized)
            return new TokenCount(total, [], [], []);

        var bare = new Chain(Config(built, [], epoch), built.Messages);
        // A line for each message, one that was joined into the first included: its prefix is that payload without what came after.
        var joined = LlamaCppRequestBuilder.Joined(messages, built.Messages);
        var cumulative = new Task<int>[messages.Count];
        for (var i = 0; i < cumulative.Length; i++)
        {
            // The server renders no prompt that ends on a call: it takes the message for one to go on writing. What a call adds is
            // counted with its first result.
            if (i > 0 && messages[i].ToolCalls is { Count: > 0 })
            {
                cumulative[i] = cumulative[i - 1];
                continue;
            }

            cumulative[i] = i >= joined
                ? CountPrefixAsync(bare, i - joined + 1, cancellationToken)
                : CountPrefixAsync(
                    new Chain(bare.Config, LlamaCppRequestBuilder.Build(
                        _options, _llamaCpp, [.. messages.Take(i + 1)], null, stream: false, request.Options, _model).Messages),
                    1, cancellationToken);
        }

        // The first message alone, rendered with no tools and then with one more of them each time.
        var first = built.Messages.Take(1).ToList();
        var toolSteps = new Task<int>[toolList.Count + 1];
        for (var j = 0; j <= toolList.Count; j++)
            toolSteps[j] = CountPrefixAsync(new Chain(Config(built, toolList.Take(j).ToList(), epoch), first), 1, cancellationToken);

        // The system message's content cut at each offset, rendered alone, against the same message with no content.
        var offsets = request.SystemPrefixes ?? [];
        var cuts = new List<Task<int>>();
        if (messages[0].Role == LlmRole.System && offsets.Count > 0)
        {
            var content = messages[0].Content;
            cuts.Add(CountPrefixAsync(new Chain(bare.Config, [built.Messages[0] with { Content = "" }]), 1, cancellationToken));
            foreach (var offset in offsets)
            {
                var cut = built.Messages[0] with { Content = content[..Math.Clamp(offset, 0, content.Length)] };
                cuts.Add(CountPrefixAsync(new Chain(bare.Config, [cut]), 1, cancellationToken));
            }
        }

        await Task.WhenAll([.. cumulative, .. toolSteps, .. cuts]).WaitAsync(cancellationToken).ConfigureAwait(false);

        var lines = new int[cumulative.Length];
        for (var i = 0; i < lines.Length; i++)
            lines[i] = cumulative[i].Result - (i == 0 ? 0 : cumulative[i - 1].Result);

        var tools = new int[toolList.Count];
        for (var j = 0; j < tools.Length; j++)
            tools[j] = toolSteps[j + 1].Result - toolSteps[j].Result;

        // The tools' tokens sit in the first message's render. A template that writes them elsewhere makes the parts
        // disagree with the whole, and then no part is trusted.
        if (lines.Sum() + tools.Sum() != total)
        {
            _logger.LogWarning(
                "The counted parts of a request ({Parts} tokens) do not add up to the rendered prompt ({Total}); the count is unavailable",
                lines.Sum() + tools.Sum(), total);
            return null;
        }

        var prefixes = new int[cuts.Count == 0 ? 0 : offsets.Count];
        for (var k = 0; k < prefixes.Length; k++)
            prefixes[k] = cuts[k + 1].Result - cuts[0].Result;

        return new TokenCount(total, lines, tools, prefixes);
    }

    // The tokens of the prompt the first `count` messages of the chain render. The work is shared by whoever asks for the
    // same prefix and outlives the caller that started it, so a caller that gives up leaves its answer for the next.
    private async Task<int> CountPrefixAsync(Chain chain, int count, CancellationToken cancellationToken)
    {
        var key = chain.KeyAt(count);
        if (_counted.Count > MaxCached)
            _counted.Clear();

        var counting = _counted.GetOrAdd(key, _ => RenderAndTokenizeAsync(chain.Request(count)));
        return await TokenCountCache.AwaitAsync(_counted, key, counting, cancellationToken).ConfigureAwait(false);
    }

    private async Task<int> RenderAndTokenizeAsync(LlamaCppTemplateRequest template)
    {
        await Task.Yield();
        await _calls.WaitAsync().ConfigureAwait(false);
        try
        {
            using var limit = new CancellationTokenSource(CallTimeout);
            var prompt = await PostAsync(
                TemplatePath, template, LlmWireJsonContext.Default.LlamaCppTemplateRequest,
                LlmWireJsonContext.Default.LlamaCppTemplateAnswer, limit.Token).ConfigureAwait(false);
            var tokens = await PostAsync(
                TokenizePath, new LlamaCppTokenizeRequest { Model = _model.Current.Id ?? _options.Model, Content = prompt.Prompt }, LlmWireJsonContext.Default.LlamaCppTokenizeRequest,
                LlmWireJsonContext.Default.LlamaCppTokenizeAnswer, limit.Token).ConfigureAwait(false);
            return tokens.Tokens.Count;
        }
        finally
        {
            _calls.Release();
        }
    }

    private async Task<TAnswer> PostAsync<TBody, TAnswer>(
        string path, TBody body, System.Text.Json.Serialization.Metadata.JsonTypeInfo<TBody> bodyType,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TAnswer> answerType, CancellationToken cancellationToken)
    {
        using var content = JsonBody.Of(body, bodyType);
        using var response = await _httpClient.PostAsync(path, content, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync(stream, answerType, cancellationToken).ConfigureAwait(false)
               ?? throw new InvalidDataException($"{path} answered nothing.");
    }

    // The part of the request every prefix shares: what the template reads besides the messages.
    private static Configuration Config(LlamaCppChatRequest built, IReadOnlyList<ToolFunctionPayload> tools, long epoch)
    {
        var shape = new LlamaCppTemplateRequest
        {
            Model = built.Model,
            Tools = tools.Count > 0 ? [.. tools] : null,
            ToolChoice = tools.Count > 0 ? built.ToolChoice : null,
            ParallelToolCalls = tools.Count > 0 ? built.ParallelToolCalls : null,
            ChatTemplateKwargs = built.ChatTemplateKwargs,
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(shape, LlmWireJsonContext.Default.LlamaCppTemplateRequest);
        return new Configuration(shape, [.. BitConverter.GetBytes(epoch), .. bytes]);
    }

    private sealed record Configuration(LlamaCppTemplateRequest Shape, byte[] Identity);

    /// <summary>A request's messages under one configuration, whose prefixes are the units counted and cached.</summary>
    private sealed class Chain
    {
        private readonly IReadOnlyList<LlamaCppMessage> _messages;
        private readonly string[] _keys;

        public Chain(Configuration config, IReadOnlyList<LlamaCppMessage> messages)
        {
            Config = config;
            _messages = messages;
            _keys = new string[messages.Count + 1];
            var hash = SHA256.HashData(config.Identity);
            _keys[0] = Convert.ToHexString(hash);
            for (var i = 0; i < messages.Count; i++)
            {
                var bytes = JsonSerializer.SerializeToUtf8Bytes(messages[i], LlmWireJsonContext.Default.LlamaCppMessage);
                hash = SHA256.HashData([.. hash, .. bytes]);
                _keys[i + 1] = Convert.ToHexString(hash);
            }
        }

        public Configuration Config { get; }

        public string KeyAt(int count) => _keys[count];

        public LlamaCppTemplateRequest Request(int count) => Config.Shape with { Messages = [.. _messages.Take(count)] };
    }

    public void Dispose()
    {
        _httpClient.Dispose();
        _calls.Dispose();
    }
}
