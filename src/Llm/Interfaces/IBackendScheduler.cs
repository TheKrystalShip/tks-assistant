using TheKrystalShip.Llm.Backends.Scheduling;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Interfaces;

/// <summary>
/// Stands between the agent loop (and the compactor) and <see cref="ILlmClient"/>. It decides which
/// slot a request runs on, so a prompt family returns to the slot that holds its cached prefix, and
/// when it runs, so a slot serves one request at a time and the rest wait in order.
/// </summary>
/// <remarks>
/// A <em>family</em> is an opaque key naming one prompt: every request with the same system prompt and
/// tool catalog passes the same key. A backend without slots (Ollama) admits requests up to its
/// configured concurrency and ignores the key.
/// </remarks>
public interface IBackendScheduler
{
    /// <summary>The key a request that names no family runs under.</summary>
    const string DefaultFamily = "default";

    /// <summary>
    /// Runs a buffered request on the family's slot. A full queue answers a failure whose message says
    /// the backend is busy; it does not wait.
    /// </summary>
    Task<Result<LlmResponse>> ChatAsync(
        string? family,
        IReadOnlyList<LlmMessage> messages,
        IReadOnlyList<LlmToolDefinition>? tools = null,
        LlmRequestOptions? options = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs a streaming request on the family's slot, holding the slot until the stream ends or the
    /// enumerator is disposed. A full queue throws <see cref="BackendBusyException"/> when the consumer
    /// first advances the enumerator.
    /// </summary>
    IAsyncEnumerable<LlmStreamChunk> ChatStreamAsync(
        string? family,
        IReadOnlyList<LlmMessage> messages,
        IReadOnlyList<LlmToolDefinition>? tools = null,
        LlmRequestOptions? options = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Has the family's slot compute the prefix <paramref name="systemPrompt"/> and
    /// <paramref name="tools"/> make, so the family's first real request finds it cached. The payload is
    /// remembered and sent again for every known family after the backend restarts. While the backend is away it is only
    /// remembered, and the answer is false.
    /// </summary>
    Task<Result<bool>> WarmAsync(
        string family,
        string systemPrompt,
        IReadOnlyList<LlmToolDefinition>? tools = null,
        LlmRequestOptions? options = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Has the family's slot read <paramref name="messages"/>, a conversation's next request without its new message,
    /// so the message finds everything before it cached. It never stands ahead of a request: it waits for a busy slot only
    /// while no request waits there, a request's arrival drops it from the queue (answering false), and it answers false
    /// at once when a request already waits. A request for the family that arrives while it runs waits for it and goes on
    /// from what it read. It is not remembered for a restart. It does not bring back a backend that is away
    /// (<see cref="IBackendPresence"/>), and answers false.
    /// </summary>
    Task<Result<bool>> WarmConversationAsync(
        string family,
        IReadOnlyList<LlmMessage> messages,
        IReadOnlyList<LlmToolDefinition>? tools = null,
        LlmRequestOptions? options = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs a short request that belongs to no conversation in a slot nobody talks in, so that neither the slot of
    /// <paramref name="family"/>, whose turn asks for it, nor a conversation that goes on loses what is cached for it: an
    /// unassigned slot first, otherwise one whose family has not used it for <paramref name="quiet"/>, which gives it up. It
    /// answers null, and the caller goes on without, when there is no such slot, when a request comes for the slot, when the
    /// answer takes longer than <paramref name="within"/>, when the request fails, and while the backend is away.
    /// </summary>
    Task<LlmResponse?> ChatAsideAsync(
        string? family,
        IReadOnlyList<LlmMessage> messages,
        LlmRequestOptions? options,
        TimeSpan quiet,
        TimeSpan within,
        CancellationToken cancellationToken = default) => Task.FromResult<LlmResponse?>(null);

    /// <summary>
    /// Asks the backend whether it restarted since the last look and, when it did, warms every known
    /// family again before returning. A harness calls this on a timer so a restart is noticed while no
    /// one is talking.
    /// </summary>
    Task CheckBackendAsync(CancellationToken cancellationToken = default);

    /// <summary>The slots, which family holds each, the queues, and what the scheduler has had to give up.</summary>
    SchedulerState State { get; }
}
