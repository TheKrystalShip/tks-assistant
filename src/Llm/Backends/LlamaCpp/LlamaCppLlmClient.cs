using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;
using TheKrystalShip.Llm.Profiles;

namespace TheKrystalShip.Llm.Backends.LlamaCpp;

/// <summary>
/// Raised when llama-server can't be reached or returns an error while streaming. The streaming
/// agent loop maps this to a single terminal <see cref="Models.AgentEvent"/> error, mirroring the
/// buffered <see cref="ILlmClient.ChatAsync"/> path's <c>Result.Failure</c> messages.
/// </summary>
public sealed class LlamaCppBackendException : Exception
{
    public LlamaCppBackendException(string message) : base(message) { }
}

/// <summary>
/// <see cref="ILlmClient"/> implementation backed by llama.cpp's <c>llama-server</c> over its
/// OpenAI-compatible <c>POST /v1/chat/completions</c> endpoint, buffered and streaming.
/// <para>
/// The server must be started with <c>--jinja</c> and a tools-capable chat template, or it accepts
/// the <c>tools</c> array and never emits a tool call — the assistant would answer normally and
/// simply never act. <c>GET /props</c> reports the template it loaded.
/// </para>
/// </summary>
public class LlamaCppLlmClient : ILlmClient
{
    private const string ChatPath = "/v1/chat/completions";
    private const string TokenizePath = "/tokenize";
    private static readonly TimeSpan TokenizeTimeout = TimeSpan.FromSeconds(3);

    // By the model they are of.
    private readonly ConcurrentDictionary<ServedModel, IReadOnlyList<int>> _barredTokens = new();
    private readonly ConcurrentDictionary<ServedModel, IReadOnlyList<int>> _barredWithoutTools = new();

    private readonly HttpClient _httpClient;
    private readonly LlmBackendOptions _options;
    private readonly LlamaCppOptions _llamaCpp;
    private readonly ILogger<LlamaCppLlmClient> _logger;
    private readonly ILlmContextWindow _contextWindow;
    private readonly ModelProfileSource _model;
    private readonly TimeProvider? _clock;

    /// <summary>A client that asks the server for its context window itself.</summary>
    public LlamaCppLlmClient(
        IOptions<LlmBackendOptions> options,
        IOptions<LlamaCppOptions> llamaCppOptions,
        ILogger<LlamaCppLlmClient> logger)
        : this(options, llamaCppOptions, logger,
               new LlamaCppContextWindow(options, llamaCppOptions, NullLogger<LlamaCppContextWindow>.Instance))
    {
    }

    /// <summary>A client whose usage is reported against <paramref name="contextWindow"/>.</summary>
    public LlamaCppLlmClient(
        IOptions<LlmBackendOptions> options,
        IOptions<LlamaCppOptions> llamaCppOptions,
        ILogger<LlamaCppLlmClient> logger,
        ILlmContextWindow contextWindow,
        ModelProfileSource? model = null)
        : this(options, llamaCppOptions, logger, contextWindow, model, handler: null)
    {
    }

    internal LlamaCppLlmClient(
        IOptions<LlmBackendOptions> options,
        IOptions<LlamaCppOptions> llamaCppOptions,
        ILogger<LlamaCppLlmClient> logger,
        ILlmContextWindow contextWindow,
        ModelProfileSource? model,
        HttpMessageHandler? handler,
        TimeProvider? clock = null)
    {
        _clock = clock;
        _options = options.Value;
        _llamaCpp = llamaCppOptions.Value;
        _logger = logger;
        _contextWindow = contextWindow;
        _model = model ?? ModelProfileSource.Generic(LlmProvider.LlamaCpp);

        // No whole-call timeout: the connect timeout bounds opening a connection, the idle timeout
        // bounds a silent stream, and a buffered call carries its own cap. A stream that keeps producing
        // runs as long as it needs. llama-server closes a connection idle for five seconds; one is reused
        // only within that, since a request body written as it is serialized cannot be sent again on a
        // fresh connection after the server has dropped the old one under it.
        _httpClient = new HttpClient(handler ?? new SocketsHttpHandler
        {
            ConnectTimeout = _options.ConnectTimeout,
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(3),
        })
        {
            BaseAddress = new Uri(_options.Endpoint),
            Timeout = Timeout.InfiniteTimeSpan
        };

        if (!string.IsNullOrWhiteSpace(_llamaCpp.ApiKey))
            _httpClient.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", _llamaCpp.ApiKey);
    }

    /// <summary>
    /// The token ids of the dialect's <see cref="Dialect.BarredTokensWithoutThinking"/> on this server, asked for once
    /// through <c>POST /tokenize</c> and kept. Empty when reasoning is on for the request, when nothing is configured,
    /// and, without being kept, when the server could not be asked.
    /// </summary>
    private async Task<IReadOnlyList<int>> BarredTokensAsync(LlmRequestOptions? options, CancellationToken cancellationToken)
    {
        if (options?.Think ?? _options.Think)
            return [];

        var model = _model.Current;
        if (_barredTokens.TryGetValue(model, out var known))
            return known;

        var ids = await TokenIdsAsync(model.Dialect.BarredTokensWithoutThinking, cancellationToken);
        if (ids is not null)
            _barredTokens[model] = ids;
        return ids ?? [];
    }

    /// <summary>
    /// The token ids of the dialect's <see cref="Dialect.BarredTokensWithoutTools"/> on this server, asked for once and
    /// kept. Empty when the request may call tools, when nothing is configured, and, without being kept, when the
    /// server could not be asked.
    /// </summary>
    private async Task<IReadOnlyList<int>> BarredWithoutToolsAsync(LlmRequestOptions? options, CancellationToken cancellationToken)
    {
        if (!string.Equals(options?.ToolChoice, "none", StringComparison.OrdinalIgnoreCase))
            return [];

        var model = _model.Current;
        if (_barredWithoutTools.TryGetValue(model, out var known))
            return known;

        var ids = await TokenIdsAsync(model.Dialect.BarredTokensWithoutTools, cancellationToken);
        if (ids is not null)
            _barredWithoutTools[model] = ids;
        return ids ?? [];
    }

    // Each text's single token id on this server; null when the server could not be asked.
    private async Task<List<int>?> TokenIdsAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken)
    {
        var ids = new List<int>();
        using var ask = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        ask.CancelAfter(TokenizeTimeout);
        var token = ask.Token;
        foreach (var text in texts.Where(t => !string.IsNullOrEmpty(t)))
        {
            try
            {
                var body = $$"""{"model":"{{JsonEncodedText.Encode(_model.Current.Id ?? _options.Model)}}","content":"{{JsonEncodedText.Encode(text)}}","parse_special":true,"add_special":false}""";
                using var content = new StringContent(body, Encoding.UTF8, "application/json");
                using var response = await _httpClient.PostAsync(TokenizePath, content, token);
                if (!response.IsSuccessStatusCode)
                    return null;

                await using var stream = await response.Content.ReadAsStreamAsync(token);
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token);
                if (document.RootElement.TryGetProperty("tokens", out var tokens)
                    && tokens.ValueKind == JsonValueKind.Array
                    && tokens.GetArrayLength() == 1
                    && tokens[0].TryGetInt32(out var id))
                    ids.Add(id);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Could not resolve the tokens to bar; sending the request without them");
                return null;
            }
        }

        return ids;
    }

    // The server has the request: one that carried pictures hands back the memory they took (LargeBuffers).
    private static void Sent(IReadOnlyList<LlmMessage> messages)
    {
        if (messages.Any(m => m.Images is { Count: > 0 }))
            LargeBuffers.Release();
    }

    public async Task<Result<LlmResponse>> ChatAsync(
        IReadOnlyList<LlmMessage> messages,
        IReadOnlyList<LlmToolDefinition>? tools = null,
        LlmRequestOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var content = JsonBody.Of(
                LlamaCppRequestBuilder.Build(_options, _llamaCpp, messages, tools, stream: false, options, _model,
                    await BarredTokensAsync(options, cancellationToken), await BarredWithoutToolsAsync(options, cancellationToken)), LlmWireJsonContext.Default.LlamaCppChatRequest);

            // A buffered response is silent until it is complete, so the whole call is what gets capped.
            using var cap = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cap.CancelAfter(TimeSpan.FromSeconds(_options.TimeoutSeconds));
            var token = cap.Token;

            using var response = await SendAsync(content, HttpCompletionOption.ResponseContentRead, token);
            Sent(messages);

            if (!response.IsSuccessStatusCode)
            {
                var errorBody = await response.Content.ReadAsStringAsync(token);
                _logger.LogError(
                    "llama-server returned {StatusCode}: {Body}", (int)response.StatusCode, errorBody);
                if (ContextExceededException.From((int)response.StatusCode, errorBody) is not null)
                    return Result.Failure<LlmResponse>(ContextExceededException.UserMessage);
                return Result.Failure<LlmResponse>(
                    $"LLM backend returned status {(int)response.StatusCode}.");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(token);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token);

            var window = await _contextWindow.GetAsync(cancellationToken);
            if (LlamaCppStreamParser.ParseBuffered(document.RootElement, window) is not { } parsed)
            {
                _logger.LogError("llama-server response missing 'choices[0].message'");
                return Result.Failure<LlmResponse>("LLM backend returned an unexpected response shape.");
            }

            return Result.Success(parsed);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError("llama-server request timed out after {Timeout}s", _options.TimeoutSeconds);
            return Result.Failure<LlmResponse>("The LLM took too long to respond.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error calling llama-server chat endpoint");
            return Result.Failure<LlmResponse>("Could not reach the LLM backend.");
        }
    }

    public async IAsyncEnumerable<LlmStreamChunk> ChatStreamAsync(
        IReadOnlyList<LlmMessage> messages,
        IReadOnlyList<LlmToolDefinition>? tools = null,
        LlmRequestOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var body = JsonBody.Of(
            LlamaCppRequestBuilder.Build(_options, _llamaCpp, messages, tools, stream: true, options, _model,
                await BarredTokensAsync(options, cancellationToken), await BarredWithoutToolsAsync(options, cancellationToken)), LlmWireJsonContext.Default.LlamaCppChatRequest);

        // The idle watch times the wait for the first byte (the server reads the whole prompt first)
        // and every wait after it; time spent handling a line is not counted.
        using var idle = new IdleWatch(_options.IdleTimeout, cancellationToken, _clock);

        // ResponseHeadersRead so we get the stream as soon as headers land, not after the whole
        // body — that's the whole point of streaming. Failures throw LlamaCppBackendException; the
        // agent loop maps that to a terminal error event.
        using var response = await OpenStreamAsync(body, idle, cancellationToken);
        Sent(messages);
        await using var stream = await response.Content.ReadAsStreamAsync(idle.Token);
        using var reader = new StreamReader(stream);

        var parser = new LlamaCppStreamParser(await _contextWindow.GetAsync(cancellationToken));

        // Server-Sent Events: one `data:` line per frame, blank lines between them. No try/catch
        // around the yield: a mid-stream read failure throws out of MoveNextAsync, which the agent
        // loop catches; disposing this iterator early aborts the HTTP read.
        // Once the stream has begun, tokens come a few hundredths of a second apart; a long silence then is
        // output the server is holding back, not a prompt still being read.
        var held = _llamaCpp.HeldOutputSeconds > 0 ? TimeSpan.FromSeconds(_llamaCpp.HeldOutputSeconds) : (TimeSpan?)null;
        if (options?.EmptyAfterSilence is { } asked && (held is null || asked < held))
            held = asked;
        var begun = false;
        while (true)
        {
            string? line;
            if (begun && held is { } quiet)
                idle.Arm(quiet);
            else
                idle.Arm();
            try
            {
                line = await reader.ReadLineAsync(idle.Token);
            }
            catch (OperationCanceledException) when (idle.Stalled && begun && held is not null)
            {
                // Expected where the request says that nothing is a right answer.
                _logger.Log(
                    options?.EmptyAfterSilence is null ? LogLevel.Warning : LogLevel.Information,
                    "llama-server sent nothing for {Held}s after its stream began; ended the generation as empty",
                    held.Value.TotalSeconds);
                break;
            }
            catch (OperationCanceledException) when (idle.Stalled)
            {
                _logger.LogError("llama-server stream went silent for {Idle}", _options.IdleTimeout);
                throw new LlamaCppBackendException("The LLM stopped responding.");
            }
            idle.Disarm();

            if (line is null)
                break;
            if (line.StartsWith("data:", StringComparison.Ordinal))
                begun = true;

            var chunk = parser.ParseFrame(line);
            if (chunk is null)
                continue;
            yield return chunk;
            if (chunk.Done)
                yield break;
        }

        // The stream ended without a [DONE] sentinel. Close it out so the consumer still sees a
        // terminal frame rather than an enumeration that simply stops.
        if (parser.Finish() is { } terminal)
            yield return terminal;
    }

    // llama-server closes a connection it is done with on its own schedule, and a body written as it
    // is serialized is not sent again by the client on a fresh connection. A request that failed while
    // it was being written, before any answer came, is sent once more, on a new connection.
    private async Task<HttpResponseMessage> SendAsync(
        HttpContent content, HttpCompletionOption completion, CancellationToken cancellationToken)
    {
        try
        {
            return await _httpClient.SendAsync(new HttpRequestMessage(HttpMethod.Post, ChatPath) { Content = content }, completion, cancellationToken);
        }
        catch (HttpRequestException ex) when (ex.InnerException is IOException && !cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "The connection to llama-server closed while a request was written; sending it again");
        }

        return await _httpClient.SendAsync(new HttpRequestMessage(HttpMethod.Post, ChatPath) { Content = content }, completion, cancellationToken);
    }

    private async Task<HttpResponseMessage> OpenStreamAsync(
        HttpContent body, IdleWatch idle, CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            idle.Arm();
            response = await SendAsync(body, HttpCompletionOption.ResponseHeadersRead, idle.Token);
            idle.Disarm();
        }
        catch (OperationCanceledException) when (idle.Stalled)
        {
            _logger.LogError("llama-server sent nothing for {Idle}", _options.IdleTimeout);
            throw new LlamaCppBackendException("The LLM took too long to respond.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error opening llama-server stream");
            throw new LlamaCppBackendException("Could not reach the LLM backend.");
        }

        if (response.IsSuccessStatusCode)
            return response;

        var errorBody = await response.Content.ReadAsStringAsync(cancellationToken);
        _logger.LogError("llama-server returned {StatusCode}: {Body}", (int)response.StatusCode, errorBody);
        var statusCode = (int)response.StatusCode;
        response.Dispose();
        if (ContextExceededException.From(statusCode, errorBody) is { } exceeded)
            throw exceeded;
        throw new LlamaCppBackendException($"LLM backend returned status {(int)response.StatusCode}.");
    }
}
