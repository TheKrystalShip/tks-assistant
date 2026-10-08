using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Backends.Ollama;

/// <summary>
/// Raised when the Ollama backend can't be reached or returns an error while streaming. The
/// streaming agent loop maps this to a single terminal <see cref="AgentEvent"/> error, mirroring
/// the buffered <see cref="ILlmClient.ChatAsync"/> path's <c>Result.Failure</c> messages.
/// </summary>
public sealed class OllamaBackendException : Exception
{
    public OllamaBackendException(string message) : base(message) { }
}

/// <summary>
/// <see cref="ILlmClient"/> implementation backed by a local Ollama server
/// (POST /api/chat, non-streaming, with tool-calling support).
/// </summary>
public class OllamaLlmClient : ILlmClient
{
    private readonly HttpClient _httpClient;
    private readonly LlmBackendOptions _options;
    private readonly ILogger<OllamaLlmClient> _logger;
    private readonly IToolSchemaSanitizer? _sanitizer;

    public OllamaLlmClient(
        IOptions<LlmBackendOptions> options,
        ILogger<OllamaLlmClient> logger,
        IToolSchemaSanitizer? sanitizer = null)
        : this(options, logger, sanitizer, handler: null)
    {
    }

    internal OllamaLlmClient(
        IOptions<LlmBackendOptions> options,
        ILogger<OllamaLlmClient> logger,
        IToolSchemaSanitizer? sanitizer,
        HttpMessageHandler? handler)
    {
        _options = options.Value;
        _logger = logger;
        _sanitizer = sanitizer;

        // No whole-call timeout: see LlamaCppLlmClient.
        _httpClient = new HttpClient(handler ?? new SocketsHttpHandler { ConnectTimeout = _options.ConnectTimeout })
        {
            BaseAddress = new Uri(_options.Endpoint),
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    public async Task<Result<LlmResponse>> ChatAsync(
        IReadOnlyList<LlmMessage> messages,
        IReadOnlyList<LlmToolDefinition>? tools = null,
        LlmRequestOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var json = JsonSerializer.Serialize(
                OllamaRequestBuilder.Build(_options, messages, tools, stream: false, options, _sanitizer),
                LlmWireJsonContext.Default.OllamaChatRequest);
            using var content = new StringContent(json, Encoding.UTF8, "application/json");

            // A buffered response is silent until it is complete, so the whole call is what gets capped.
            using var cap = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cap.CancelAfter(TimeSpan.FromSeconds(_options.TimeoutSeconds));
            var token = cap.Token;

            using var response = await _httpClient.PostAsync("/api/chat", content, token);

            if (!response.IsSuccessStatusCode)
            {
                var errorBody = await response.Content.ReadAsStringAsync(token);
                _logger.LogError(
                    "Ollama returned {StatusCode}: {Body}", (int)response.StatusCode, errorBody);
                return Result.Failure<LlmResponse>(
                    $"LLM backend returned status {(int)response.StatusCode}.");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(token);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token);

            if (!document.RootElement.TryGetProperty("message", out var messageElement))
            {
                _logger.LogError("Ollama response missing 'message'");
                return Result.Failure<LlmResponse>("LLM backend returned an unexpected response shape.");
            }

            var replyContent = messageElement.TryGetProperty("content", out var contentElement)
                ? contentElement.GetString()?.Trim()
                : null;

            var toolCalls = OllamaStreamParser.ParseToolCalls(messageElement);
            var usage = OllamaStreamParser.ParseUsage(document.RootElement, _options.ContextWindow);

            return Result.Success(new LlmResponse(replyContent, toolCalls, usage));
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError("Ollama request timed out after {Timeout}s", _options.TimeoutSeconds);
            return Result.Failure<LlmResponse>("The LLM took too long to respond.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error calling Ollama chat endpoint");
            return Result.Failure<LlmResponse>("Could not reach the LLM backend.");
        }
    }

    public async IAsyncEnumerable<LlmStreamChunk> ChatStreamAsync(
        IReadOnlyList<LlmMessage> messages,
        IReadOnlyList<LlmToolDefinition>? tools = null,
        LlmRequestOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var json = JsonSerializer.Serialize(
            OllamaRequestBuilder.Build(_options, messages, tools, stream: true, options, _sanitizer),
            LlmWireJsonContext.Default.OllamaChatRequest);

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/chat")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

        // The idle watch times the wait for the first byte (the model may have to load first) and every
        // wait after it; time spent handling a line is not counted.
        using var idle = new IdleWatch(_options.IdleTimeout, cancellationToken);

        // ResponseHeadersRead so we get the stream as soon as headers land, not after the whole
        // body — that's the whole point of streaming. Failures throw OllamaBackendException; the
        // agent loop maps that to a terminal error event.
        using var response = await OpenStreamAsync(request, idle, cancellationToken);
        await using var stream = await response.Content.ReadAsStreamAsync(idle.Token);
        using var reader = new StreamReader(stream);

        // Ollama streams newline-delimited JSON — one frame per line. Parse, yield, stop on done.
        // No try/catch around the yield: a mid-stream read failure throws out of MoveNextAsync,
        // which the agent loop catches; disposing this iterator early aborts the HTTP read.
        while (true)
        {
            string? line;
            idle.Arm();
            try
            {
                line = await reader.ReadLineAsync(idle.Token);
            }
            catch (OperationCanceledException) when (idle.Stalled)
            {
                _logger.LogError("Ollama stream went silent for {Idle}", _options.IdleTimeout);
                throw new OllamaBackendException("The LLM stopped responding.");
            }
            idle.Disarm();

            if (line is null)
                break;

            var chunk = OllamaStreamParser.ParseFrame(line, _options.ContextWindow);
            if (chunk is null)
                continue;
            yield return chunk;
            if (chunk.Done)
                yield break;
        }
    }

    private async Task<HttpResponseMessage> OpenStreamAsync(
        HttpRequestMessage request, IdleWatch idle, CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            idle.Arm();
            response = await _httpClient.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, idle.Token);
            idle.Disarm();
        }
        catch (OperationCanceledException) when (idle.Stalled)
        {
            _logger.LogError("Ollama sent nothing for {Idle}", _options.IdleTimeout);
            throw new OllamaBackendException("The LLM took too long to respond.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error opening Ollama stream");
            throw new OllamaBackendException("Could not reach the LLM backend.");
        }

        if (response.IsSuccessStatusCode)
            return response;

        var errorBody = await response.Content.ReadAsStringAsync(cancellationToken);
        _logger.LogError("Ollama returned {StatusCode}: {Body}", (int)response.StatusCode, errorBody);
        response.Dispose();
        throw new OllamaBackendException($"LLM backend returned status {(int)response.StatusCode}.");
    }
}
