using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Backends.Scheduling;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;
using TheKrystalShip.Testing;

namespace TheKrystalShip.Harness.Tests;

/// <summary>One request the model was sent.</summary>
internal sealed record ModelRequest(
    string? Family,
    IReadOnlyList<LlmMessage> Messages,
    IReadOnlyList<LlmToolDefinition>? Tools,
    LlmRequestOptions? Options);

/// <summary>A scripted answer to one model request.</summary>
internal delegate IAsyncEnumerable<LlmStreamChunk> ModelStep(ModelRequest request, CancellationToken ct);

/// <summary>What the model says, step by step.</summary>
internal static class Steps
{
    private static readonly LlmUsage Usage = new(100, 20, 4096);

    /// <summary>A reply written in <paramref name="pieces"/> deltas; <paramref name="usage"/> is what the backend reports for it.</summary>
    public static ModelStep Say(string text, int pieces = 1, LlmUsage? usage = null) =>
        (_, _) => SayAsync(text, pieces, usage ?? Usage);

    /// <summary>One round of tool calls, each given as a tool name and its JSON arguments.</summary>
    public static ModelStep Call(params (string Tool, string Json)[] calls) => CallWith(null, calls);

    /// <summary>A round that loads the skill <paramref name="name"/>, which brings in the deferred tools it lists.</summary>
    public static ModelStep LoadSkill(string name) => Call(("skill", $$"""{"name":"{{name}}"}"""));

    /// <summary>One round of tool calls whose request the backend reports <paramref name="usage"/> for.</summary>
    public static ModelStep CallWith(LlmUsage? usage, params (string Tool, string Json)[] calls) => (_, _) =>
        One(new LlmStreamChunk(
            null, [.. calls.Select(c => new LlmToolCall(new Tool(c.Tool), ToolArguments.Parse(c.Json)))], false),
            new LlmStreamChunk(null, null, true, usage ?? Usage));

    /// <summary>A reply written once <paramref name="gate"/> completes, so a test acts while the model is still writing.</summary>
    public static ModelStep SayAfter(Task gate, string text) => (_, ct) => SayAfterAsync(gate, text, ct);

    /// <summary>A model that never answers; <paramref name="cancelled"/> is set when the request is cancelled.</summary>
    public static ModelStep Hang(TaskCompletionSource? cancelled = null) => (_, ct) => HangAsync(cancelled, ct);

    /// <summary>A reply the window cut off: its text, and that the generation ended there.</summary>
    public static ModelStep SayUntilFull(string text) => (_, _) => SayUntilFullAsync(text);

    /// <summary>The backend fails the request: its stream throws before a token.</summary>
    public static ModelStep Fail(string message) => (_, _) => FailAsync(message);

    private static async IAsyncEnumerable<LlmStreamChunk> SayAsync(string text, int pieces, LlmUsage usage)
    {
        var size = Math.Max(1, text.Length / Math.Max(1, pieces));
        for (var at = 0; at < text.Length; at += size)
            yield return new LlmStreamChunk(text.Substring(at, Math.Min(size, text.Length - at)), null, false);
        yield return new LlmStreamChunk(null, null, true, usage);
        await Task.CompletedTask;
    }

    private static async IAsyncEnumerable<LlmStreamChunk> SayUntilFullAsync(string text)
    {
        yield return new LlmStreamChunk(text, null, false);
        yield return new LlmStreamChunk(null, null, true, FinishReason: FinishReasons.Window);
        await Task.CompletedTask;
    }

    private static async IAsyncEnumerable<LlmStreamChunk> SayAfterAsync(
        Task gate, string text, [EnumeratorCancellation] CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        await foreach (var chunk in SayAsync(text, 1, Usage))
            yield return chunk;
    }

    private static async IAsyncEnumerable<LlmStreamChunk> One(params LlmStreamChunk[] chunks)
    {
        foreach (var chunk in chunks)
            yield return chunk;
        await Task.CompletedTask;
    }

    private static async IAsyncEnumerable<LlmStreamChunk> FailAsync(string message)
    {
        await Task.CompletedTask;
        throw new HttpRequestException(message);
#pragma warning disable CS0162 // An iterator needs a yield to be one.
        yield break;
#pragma warning restore CS0162
    }

    private static async IAsyncEnumerable<LlmStreamChunk> HangAsync(
        TaskCompletionSource? cancelled, [EnumeratorCancellation] CancellationToken ct)
    {
        try
        {
            await Task.Delay(Timeout.Infinite, ct);
        }
        catch (OperationCanceledException)
        {
            cancelled?.TrySetResult();
            throw;
        }

        yield break;
    }
}

/// <summary>The scheduler the harness is built over in tests: it answers from a script and keeps what it was asked.</summary>
internal sealed class FakeScheduler : IBackendScheduler
{
    private readonly ConcurrentQueue<ModelStep> _steps = new();
    private readonly SemaphoreSlim _warmed = new(0);

    public ConcurrentQueue<ModelRequest> Requests { get; } = new();

    public ConcurrentQueue<(string Family, string SystemPrompt, IReadOnlyList<LlmToolDefinition>? Tools)> Warmups { get; } = new();

    public ConcurrentQueue<ModelRequest> Completions { get; } = new();

    public string CompletionText { get; set; } = "a completion";

    public string? CompletionFailure { get; set; }

    /// <summary>
    /// The window the backend measures each request against: one that reaches it is refused, as an engine refuses it, and never
    /// answered. Null refuses nothing.
    /// </summary>
    public int? Window { get; set; }

    /// <summary>How many tokens the backend counts for each one the harness's counter does, where a test has the two differ.</summary>
    public double Weight { get; set; } = 1;

    /// <summary>How many requests were refused as too large.</summary>
    public int Refused { get; private set; }

    private ContextExceededException? Refusal(IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition>? tools)
    {
        var size = (int)((messages.Select(FakeTokenCounter.OfMessage).Sum() + (tools ?? []).Sum(FakeTokenCounter.OfTool)) * Weight);
        if (Window is not { } window || size < window)
            return null;

        Refused++;
        return new ContextExceededException(size, window);
    }

    private static async IAsyncEnumerable<LlmStreamChunk> RefuseAsync(ContextExceededException refusal)
    {
        await Task.CompletedTask;
        throw refusal;
#pragma warning disable CS0162 // An iterator needs a yield.
        yield break;
#pragma warning restore CS0162
    }

    public void Enqueue(params ModelStep[] steps)
    {
        foreach (var step in steps)
            _steps.Enqueue(step);
    }

    public Task WaitForWarmupAsync() => _warmed.WaitAsync(TimeSpan.FromSeconds(10));

    /// <summary>Waits until the model has been sent <paramref name="count"/> requests.</summary>
    public Task WaitForRequestsAsync(int count) =>
        Eventually.Holds(() => Requests.Count >= count, $"the model is sent {count} request(s)");

    public Task<Result<LlmResponse>> ChatAsync(
        string? family,
        IReadOnlyList<LlmMessage> messages,
        IReadOnlyList<LlmToolDefinition>? tools = null,
        LlmRequestOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        Completions.Enqueue(new ModelRequest(family, [.. messages], tools, options));
        return Task.FromResult((Refusal(messages, tools)?.Message ?? CompletionFailure) is { } failure
            ? Result.Failure<LlmResponse>(failure)
            : Result.Success(new LlmResponse(CompletionText, [], new LlmUsage(12, 3, 4096))));
    }

    public IAsyncEnumerable<LlmStreamChunk> ChatStreamAsync(
        string? family,
        IReadOnlyList<LlmMessage> messages,
        IReadOnlyList<LlmToolDefinition>? tools = null,
        LlmRequestOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var request = new ModelRequest(family, [.. messages], tools, options);
        Requests.Enqueue(request);
        if (Refusal(messages, tools) is { } refusal)
            return RefuseAsync(refusal);

        var step = _steps.TryDequeue(out var next) ? next : Steps.Say("ok");
        return step(request, cancellationToken);
    }

    /// <summary>The short requests of no conversation, each with the family of the turn that asked.</summary>
    public ConcurrentQueue<ModelRequest> Asides { get; } = new();

    /// <summary>What answers a short request of no conversation; null: no slot is free for one.</summary>
    public string? AsideText { get; set; }

    public Task<LlmResponse?> ChatAsideAsync(
        string? family, IReadOnlyList<LlmMessage> messages, LlmRequestOptions? options, TimeSpan quiet, TimeSpan within,
        CancellationToken cancellationToken = default)
    {
        Asides.Enqueue(new ModelRequest(family, [.. messages], null, options));
        return Task.FromResult(AsideText is { } text ? LlmResponse.Text(text) : null);
    }

    /// <summary>Each conversation warm-up, with the request it read and its options.</summary>
    public ConcurrentQueue<(string Family, IReadOnlyList<LlmMessage> Messages, LlmRequestOptions? Options)> ConversationWarmups { get; } = new();

    public Task<Result<bool>> WarmConversationAsync(
        string family,
        IReadOnlyList<LlmMessage> messages,
        IReadOnlyList<LlmToolDefinition>? tools = null,
        LlmRequestOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ConversationWarmups.Enqueue((family, messages, options));
        _conversationWarmed.Release();
        return Task.FromResult(Result.Success(true));
    }

    private readonly SemaphoreSlim _conversationWarmed = new(0);

    /// <summary>Waits for the next conversation warm-up.</summary>
    public Task<bool> ConversationWarmedAsync(TimeSpan within) => _conversationWarmed.WaitAsync(within);

    public Task<Result<bool>> WarmAsync(
        string family,
        string systemPrompt,
        IReadOnlyList<LlmToolDefinition>? tools = null,
        LlmRequestOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        Warmups.Enqueue((family, systemPrompt, tools));
        _warmedAt[family] = DateTimeOffset.UtcNow;
        _warmed.Release();
        return Task.FromResult(Result.Success(true));
    }

    /// <summary>How many times the backend has been looked at.</summary>
    public int BackendChecks => Volatile.Read(ref _backendChecks);

    private int _backendChecks;

    public Task CheckBackendAsync(CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _backendChecks);
        return Task.CompletedTask;
    }

    private readonly ConcurrentDictionary<string, DateTimeOffset> _warmedAt = new();

    /// <summary>What <see cref="State"/> reports as the backend's last restart.</summary>
    public DateTimeOffset? LastRestartSeen { get; set; }

    /// <summary>The slots <see cref="State"/> reports: one per family, in the order given, each holding that family.</summary>
    public IReadOnlyList<string> SlotFamilies { get; set; } = [];

    /// <summary>Whether <see cref="State"/> reports a request running: on every slot, or on the one lane when there are none.</summary>
    public bool Busy { get; set; }

    public SchedulerState State => new(
        SlotFamilies.Count > 0
            ? [.. SlotFamilies.Select((family, slot) => new SlotStatus(slot, family, Busy ? 1 : 0, 0))]
            : Busy ? [new SlotStatus(null, null, 1, 0)] : [],
        SlotFamilies.Select((family, slot) => (family, slot)).ToDictionary(x => x.family, x => x.slot),
        _warmedAt.Count,
        Evictions: 3,
        Rejected: 1,
        LastRestartSeen,
        new Dictionary<string, DateTimeOffset>(_warmedAt));
}
