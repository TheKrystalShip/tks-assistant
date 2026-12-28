using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Backends.LlamaCpp;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Outside.Router;

/// <summary>The language model at OpenRouter: any of the many it has, asked by the harness's own loop as the one of this computer is.</summary>
/// <remarks>
/// A free model is often turned away by whoever runs it, for a moment. A request that is, and has brought nothing yet, is sent once more. Which of these it was
/// is kept for whoever asks how it stands (<see cref="RouterStanding"/>).
/// </remarks>
internal sealed class RouterClient(RouterHttp http, RouterCatalogue catalogue, RouterStanding standing, IOptions<LlmBackendOptions> backend, TimeProvider clock, ILogger<RouterClient> logger) : ILlmClient
{
    // What a picture is made smaller to: most of its models read one in tiles of about this size.
    private static readonly PictureBudget Picture = new(28, 2000);

    /// <summary>How long it is waited before a request that was turned away is sent again.</summary>
    internal TimeSpan Pause { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>How long it may bring nothing. A model that thinks says that it does.</summary>
    internal TimeSpan Idle { get; init; } = TimeSpan.FromSeconds(60);

    private readonly ConditionalWeakTable<LlmImage, LlmImage> _shrunk = [];

    // What it thought before it called a tool, by the call, the oldest first. A call is known by what it was, since the loop gives it another id.
    private readonly ConcurrentDictionary<string, List<IReadOnlyList<RouterThought>>> _thoughts = new(StringComparer.Ordinal);
    private const int MostThoughts = 40;

    public async Task<Result<LlmResponse>> ChatAsync(
        IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition>? tools = null, LlmRequestOptions? options = null, CancellationToken cancellationToken = default)
    {
        var text = new StringBuilder();
        var calls = new List<LlmToolCall>();
        LlmUsage? usage = null;
        try
        {
            await foreach (var chunk in ChatStreamAsync(messages, tools, options, cancellationToken))
            {
                text.Append(chunk.ContentDelta);
                calls.AddRange(chunk.ToolCalls ?? []);
                usage = chunk.Usage ?? usage;
            }
        }
        catch (RouterException refused)
        {
            return Result.Failure<LlmResponse>(refused.Message);
        }

        return Result.Success(new LlmResponse(text.ToString().Trim(), calls, usage));
    }

    public async IAsyncEnumerable<LlmStreamChunk> ChatStreamAsync(
        IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition>? tools = null, LlmRequestOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        for (var again = false; ; again = true)
        {
            var began = false;
            await using var chunks = OnceAsync(messages, tools, options, cancellationToken).GetAsyncEnumerator(cancellationToken);
            while (true)
            {
                try
                {
                    if (!await chunks.MoveNextAsync())
                    {
                        standing.Answered();
                        yield break;
                    }
                }
                catch (RouterException refused) when (refused.Trouble == RouterTrouble.Busy && !began && !again)
                {
                    logger.LogInformation("{Reason} It is asked once more", refused.Message);
                    break;
                }
                catch (RouterException refused)
                {
                    logger.LogWarning("OpenRouter did not answer: {Reason}", refused.Message);
                    standing.Failed(refused.Trouble);
                    throw;
                }

                began = true;
                yield return chunks.Current;
            }

            await Task.Delay(Pause, clock, cancellationToken);
        }
    }

    private async IAsyncEnumerable<LlmStreamChunk> OnceAsync(
        IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition>? tools, LlmRequestOptions? options, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var model = await catalogue.ChosenAsync(cancellationToken);
        var window = await ((ILlmContextWindow)catalogue).GetAsync(cancellationToken);
        var name = RouterCatalogue.NameOf(model);
        using var idle = new IdleWatch(Idle, cancellationToken, clock);
        using var response = await OpenAsync(Request(model, messages, tools, options), name, idle, cancellationToken);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream);
        var calls = new SortedDictionary<int, (string? Id, string? Name, StringBuilder Arguments)>();
        var thoughts = new List<RouterThought>();
        string? finish = null;
        LlmUsage? usage = null;
        idle.Arm();
        while (true)
        {
            string? line;
            try
            {
                line = await reader.ReadLineAsync(idle.Token);
            }
            catch (OperationCanceledException) when (idle.Stalled)
            {
                throw new RouterException(RouterTrouble.Busy, $"{name} did not answer. Ask again in a moment, or pick another model.");
            }
            catch (IOException)
            {
                throw new RouterException(RouterTrouble.Unreachable, "The connection to OpenRouter broke. Ask again.");
            }

            if (line is null)
                break;
            // What begins with a colon only keeps the connection open.
            if (!line.StartsWith("data:", StringComparison.Ordinal))
                continue;
            var data = line[5..].Trim();
            if (data == "[DONE]")
                break;
            idle.Arm();
            if (Read(data) is not { } chunk)
                continue;
            if (chunk.Usage is { } used)
                usage = new LlmUsage(used.PromptTokens, used.CompletionTokens, window, used.PromptTokensDetails?.CachedTokens);
            if ((chunk.Error ?? chunk.Choices?.FirstOrDefault()?.Error) is { } error)
                throw RouterException.Of(error.Code ?? 502, error, name);
            if (chunk.Choices?.FirstOrDefault() is not { } choice)
                continue;
            finish = choice.FinishReason ?? finish;
            thoughts.AddRange(choice.Delta?.ReasoningDetails ?? []);
            foreach (var call in choice.Delta?.ToolCalls ?? [])
            {
                var index = call.Index ?? calls.Count;
                var there = calls.TryGetValue(index, out var known) ? known : (null, null, new StringBuilder());
                there.Arguments.Append(call.Function?.Arguments);
                calls[index] = (there.Id ?? call.Id, there.Name ?? call.Function?.Name, there.Arguments);
            }

            var (text, thought) = (choice.Delta?.Content, choice.Delta?.Reasoning);
            if (!string.IsNullOrEmpty(text) || !string.IsNullOrEmpty(thought))
                yield return new LlmStreamChunk(string.IsNullOrEmpty(text) ? null : text, null, Done: false, ThinkingDelta: string.IsNullOrEmpty(thought) ? null : thought);
        }

        List<LlmToolCall> made = [.. calls.Values.Where(c => !string.IsNullOrWhiteSpace(c.Name)).Select(c => new LlmToolCall(new Tool(c.Name!), ToolArguments.Parse(c.Arguments.ToString()), c.Id))];
        if (made.Count > 0 && thoughts.Count > 0)
            Keep(made[0], RouterThought.Join(thoughts));
        yield return new LlmStreamChunk(null, made.Count > 0 ? made : null, Done: true, usage, FinishReason: finish);
    }

    private static RouterChunk? Read(string data)
    {
        try
        {
            return JsonSerializer.Deserialize(data, RouterJson.Default.RouterChunk);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task<HttpResponseMessage> OpenAsync(RouterRequest request, string name, IdleWatch idle, CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        idle.Arm();
        try
        {
            response = await http.Client.SendAsync(
                new HttpRequestMessage(HttpMethod.Post, "chat/completions") { Content = JsonBody.Of(request, RouterJson.Default.RouterRequest) }, HttpCompletionOption.ResponseHeadersRead, idle.Token);
        }
        catch (OperationCanceledException) when (idle.Stalled)
        {
            throw new RouterException(RouterTrouble.Busy, $"{name} did not answer. Ask again in a moment, or pick another model.");
        }
        catch (HttpRequestException)
        {
            throw new RouterException(RouterTrouble.Unreachable, "OpenRouter cannot be reached. Look at the connection of this computer and ask again.");
        }

        if (response.IsSuccessStatusCode)
            return response;
        using (response)
        {
            RouterError? error = null;
            try
            {
                error = (await response.Content.ReadFromJsonAsync(RouterJson.Default.RouterRefusal, cancellationToken))?.Error;
            }
            catch (JsonException)
            {
                // The status says enough.
            }

            logger.LogInformation("OpenRouter refused {Model} with {Status}: {Reason}", request.Model, (int)response.StatusCode, error?.Message);
            throw RouterException.Of((int)response.StatusCode, error, name);
        }
    }

    // ---- what is asked --------------------------------------------------------------------------

    private RouterRequest Request(RouterModel model, IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition>? tools, LlmRequestOptions? options)
    {
        List<LlmMessage> smaller = [.. messages.Select(m => m.Images is { Count: > 0 } images ? m with { Images = [.. images.Select(i => _shrunk.GetValue(i, big => PictureScale.Shrink(big, Picture)))] } : m)];
        var written = LlamaCppRequestBuilder.Build(backend.Value, new LlamaCppOptions(), smaller, tools, stream: true, options);
        var effort = options?.WithoutThinking == true && model.Reasoning is { } reasons
            ? reasons.Mandatory == true ? reasons.SupportedEfforts?.Contains("low") == true ? new RouterEffort("low") : null : new RouterEffort(Enabled: false)
            : catalogue.SetEffortOf(model) is { } set ? new RouterEffort(set) : null;
        return new RouterRequest(model.Id, true, WithThoughts(written.Messages), written.Tools, written.ToolChoice, options?.MaxTokens, options?.Temperature, effort);
    }

    private static string KeyOf(string tool, string arguments) => tool + "\n" + arguments;

    private void Keep(LlmToolCall first, IReadOnlyList<RouterThought> thoughts)
    {
        var kept = _thoughts.GetOrAdd(KeyOf(first.Name.Name, ToolArguments.Raw(first.Arguments)), _ => []);
        lock (kept)
        {
            kept.Add(thoughts);
            if (kept.Count > MostThoughts)
                kept.RemoveAt(0);
        }

        if (_thoughts.Count > MostThoughts * 10)
            _thoughts.Clear();
    }

    // The same call may stand in a conversation many times, and the newest of what was kept belongs to the newest of them.
    private List<RouterMessage> WithThoughts(IReadOnlyList<LlamaCppMessage> messages)
    {
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        var written = new List<RouterMessage>(messages.Count);
        foreach (var message in messages.Reverse())
        {
            IReadOnlyList<RouterThought>? thoughts = null;
            if (message.ToolCalls is [var first, ..] && KeyOf(first.Function.Name, first.Function.Arguments) is var key && _thoughts.TryGetValue(key, out var kept))
            {
                var back = seen[key] = seen.GetValueOrDefault(key) + 1;
                lock (kept)
                    thoughts = kept.Count >= back ? kept[^back] : null;
            }

            written.Add(new RouterMessage(message.Role, message.Content, message.ToolCalls, message.ToolCallId, thoughts));
        }

        written.Reverse();
        return written;
    }
}
