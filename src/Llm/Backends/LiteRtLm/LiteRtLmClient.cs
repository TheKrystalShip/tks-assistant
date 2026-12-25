using System.Runtime.CompilerServices;
using System.Text;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Backends.Scheduling;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;
using TheKrystalShip.Llm.Profiles;

namespace TheKrystalShip.Llm.Backends.LiteRtLm;

/// <summary>
/// The LiteRT-LM provider: the loop's requests answered by an engine in the host's process
/// (<see cref="ILiteRtLmEngine"/>).
/// <para>
/// The loop sends the whole conversation with every request; the engine keeps the conversation it holds.
/// So one stays open, and while a request only adds to what it holds (the person's next message, or the
/// results of the calls it just made), only the new message is sent: the engine's counterpart of a
/// llama.cpp slot's cached prefix. Another system instruction, other tools or a history that differs open it again
/// from the request. A model message with neither text nor calls is not part of the history the
/// loop keeps, so it is passed over on both sides when they are compared.
/// </para>
/// <para>
/// The messages the engine holds are kept as they were sent, with the engine's own count of what it held at each send
/// (<see cref="LiteRtLmHeld"/>), so the held conversation can be counted exactly.
/// </para>
/// <para>
/// A call the engine cannot parse ends the model's answer; the same input would give the same call, so the
/// conversation is opened again from the request and the model is told the call was unreadable.
/// </para>
/// <para>
/// A warm-up (the scheduler's <see cref="SchedulerOptions.WarmupMessage"/> with a one-token cap) opens the
/// conversation with the instruction and the tools and sends nothing, so the first turn continues it. A conversation's
/// warm-up (<see cref="LlmRequestOptions.WarmsConversation"/>) opens it with its history too, and has the engine read
/// it as it opens, unless the open conversation already goes on to it; the placeholder after the history is not sent. An app
/// may let its model go between two messages, and the engine then holds nothing of what it was sent
/// (<see cref="LiteRtLmReading.Open"/>), so a warm-up reads the conversation again.
/// </para>
/// <para>
/// The engine has no way to forbid calls, so a request whose tool choice is <c>none</c> keeps the model's
/// text and leaves its calls out.
/// </para>
/// <para>
/// The engine takes its sampling when a conversation opens, so it is the model profile's for every request; a request's
/// own is not sent.
/// </para>
/// <para>
/// New conversations open on the same instruction and tools until what is known of the person changes, so the host is asked
/// to keep such an opening read (<see cref="LiteRtLmConversation.Keep"/>): the first one, and another in its place only once
/// it comes a second time, so an opening used once does not push out the one every conversation shares.
/// </para>
/// </summary>
public sealed class LiteRtLmClient(
    ILiteRtLmEngine engine,
    ILlmContextWindow window,
    IOptions<SchedulerOptions> scheduler,
    ILogger<LiteRtLmClient> logger,
    LiteRtLmHeld? held = null,
    ModelProfileSource? model = null) : ILlmClient
{
    private readonly LiteRtLmHeld _ledger = held ?? new LiteRtLmHeld();

    /// <summary>What the model reads when a call it wrote could not be parsed.</summary>
    internal const string UnreadableCallNote =
        "That tool call could not be read. Make the call again, writing each argument once as name: value.";

    private readonly SemaphoreSlim _gate = new(1, 1);

    // What the open conversation was opened with and holds after its system instruction, as the loop
    // writes it, model messages with nothing in them passed over. Null when it holds something the loop's
    // history does not (the note after an unreadable call), so the next request opens it again.
    private string? _system;
    private IReadOnlyList<LiteRtLmTool>? _tools;
    private List<LlmMessage>? _held;
    private bool _withoutThinking;

    // The opening the host is asked to keep read, and the last other one, which takes its place if it comes again.
    private Opening? _kept;
    private Opening? _seen;

    // The turn the engine holds last, as the next turn's history will replay what came before it: the history before
    // the turn, as the request replayed it, and the turn's first message as it was sent.
    private List<LlmMessage>? _baseline;
    private LlmMessage? _turnOpen;

    /// <summary>How many requests opened the conversation again, and how many continued it.</summary>
    public int Opened { get; private set; }

    public int Continued { get; private set; }

    public async Task<Result<LlmResponse>> ChatAsync(
        IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition>? tools = null,
        LlmRequestOptions? options = null, CancellationToken cancellationToken = default)
    {
        var text = new StringBuilder();
        var calls = new List<LlmToolCall>();
        LlmUsage? usage = null;
        try
        {
            await foreach (var chunk in ChatStreamAsync(messages, tools, options, cancellationToken))
            {
                text.Append(chunk.ContentDelta);
                if (chunk.ToolCalls is { } made)
                    calls.AddRange(made);
                usage = chunk.Usage ?? usage;
            }
        }
        catch (Exception failed) when (failed is LiteRtLmException or ContextExceededException)
        {
            return Result.Failure<LlmResponse>(failed.Message);
        }

        var reply = text.ToString().Trim();
        return Result.Success(new LlmResponse(reply.Length == 0 ? null : reply, calls, usage));
    }

    public async IAsyncEnumerable<LlmStreamChunk> ChatStreamAsync(
        IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition>? tools = null,
        LlmRequestOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var (system, history) = LiteRtLmWire.Split(messages);
            var declared = (tools ?? []).Select(LiteRtLmWire.Declaration).ToList();
            var withoutThinking = options?.WithoutThinking == true;
            if (withoutThinking != _withoutThinking)
            {
                // The engine takes the choice when a conversation opens, so the open one cannot go on.
                _held = null;
                _withoutThinking = withoutThinking;
            }

            if (options?.WarmsConversation == true && history is [.., { Role: LlmRole.User } placeholder]
                && placeholder.Content == scheduler.Value.WarmupMessage)
            {
                // The next request will send one message after this prefix. When the conversation open goes on to it,
                // as that request would find, nothing is read now; otherwise it opens and reads the prefix at once. What was
                // sent says nothing of an engine that was closed since, and only the engine can say that.
                var prefix = history.GetRange(0, history.Count - 1);
                var goesOn = Holds(system, declared, prefix) || GoesOnFromHeldTurn(system, declared, history, prefix.Count);
                if (!goesOn || (await engine.ReadAsync(cancellationToken)).Open == false)
                    await OpenAsync(system, declared, prefix, cancellationToken, prefill: true);
                yield return new LlmStreamChunk(null, null, true, new LlmUsage(0, 0, window.Current));
                yield break;
            }

            if (options?.MaxTokens == 1 && history is [{ Role: LlmRole.User } only] && only.Content == scheduler.Value.WarmupMessage)
            {
                if (!(_held is [] && _system == system && SameTools(_tools, declared)))
                    await OpenAsync(system, declared, [], cancellationToken);
                yield return new LlmStreamChunk(null, null, true, new LlmUsage(0, 0, window.Current));
                yield break;
            }

            var send = await ContinueOrOpenAsync(system, declared, history, TurnStartIn(messages, options?.TurnStart), cancellationToken);
            var forbidCalls = string.Equals(options?.ToolChoice, "none", StringComparison.OrdinalIgnoreCase);

            // Set aside while the engine answers: an answer that fails, or that the loop records other than
            // the engine holds it, leaves the conversation to be opened again by the next request.
            var held = _held;
            _held = null;
            _ledger.Answering();

            var answer = new Answer();
            await foreach (var chunk in engine.SendAsync(send, options?.MaxTokens, cancellationToken))
            {
                if (chunk.Failure == LiteRtLmChunk.UnreadableToolCall && !answer.Repaired)
                {
                    logger.LogWarning("The engine could not parse a tool call; asking for it again");
                    answer = new Answer { Repaired = true };
                    break;
                }

                if (Read(chunk, answer, forbidCalls, cancellationToken) is { } piece)
                    yield return piece;
            }

            if (answer.Repaired)
            {
                await OpenAsync(system, declared, history, cancellationToken);
                _ledger.Answering();
                held = null;
                _held = null;
                await foreach (var chunk in engine.SendAsync(new LiteRtLmMessage(LiteRtLmMessage.User, UnreadableCallNote), options?.MaxTokens, cancellationToken))
                {
                    if (Read(chunk, answer, forbidCalls, cancellationToken) is { } piece)
                        yield return piece;
                }
            }

            // What the model wrote until the window was full stands. The conversation that is full goes on in nothing, so the
            // next request opens one.
            if (answer.Filled)
            {
                yield return new LlmStreamChunk(null, null, true, FinishReason: FinishReasons.Window);
                yield break;
            }

            if (!answer.Done)
                throw new LiteRtLmException("The engine ended its answer without finishing it.");

            // The engine stops at its limits without a word, and its counts say which it was.
            var full = window.Current > 0 && answer.PromptTokens + answer.ResponseTokens >= window.Current;
            if (full && answer.Calls.Count == 0 && string.IsNullOrWhiteSpace(answer.Text.ToString()))
                throw new ContextExceededException(answer.PromptTokens, window.Current);
            var ended = answer.Calls.Count > 0 ? null
                : full ? FinishReasons.Window
                : options?.MaxTokens is { } most && answer.ResponseTokens >= most ? FinishReasons.Length
                : null;

            if (held is not null && !answer.CallsLeftOut && !full)
            {
                held.AddRange(history.Skip(held.Count));
                var made = new LlmMessage(LlmRole.Assistant, answer.Text.ToString()) { ToolCalls = answer.Calls.Count > 0 ? answer.Calls : null };
                var reply = LiteRtLmWire.Meaningful(made) ? made : null;
                if (reply is not null)
                    held.Add(reply);
                _held = held;
                var group = LastGroup(history);
                _ledger.Answered(
                    history.GetRange(history.Count - group, group), reply,
                    new LiteRtLmAnswer(answer.PromptTokens, answer.ResponseTokens, answer.Prefill, answer.Reopened));
            }

            yield return new LlmStreamChunk(null, null, true, new LlmUsage(answer.PromptTokens, answer.ResponseTokens, window.Current), FinishReason: ended);
        }
        finally
        {
            _gate.Release();
        }
    }

    // A chunk of the engine's answer as the loop reads it, or null when there is nothing to pass on. A failure the
    // engine reports once the request is cancelled is the cancellation: stopping an answer ends the engine's work
    // with an error of its own, and the turn was stopped, not failed.
    private static LlmStreamChunk? Read(LiteRtLmChunk chunk, Answer answer, bool forbidCalls, CancellationToken cancellationToken)
    {
        if (chunk.Failure is { } failure)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var full = LiteRtLmRefusal.Read(chunk.Message);
            if (full is not null && !string.IsNullOrWhiteSpace(answer.Text.ToString()))
            {
                answer.Filled = true;
                return null;
            }

            throw full as Exception ?? new LiteRtLmException(chunk.Message ?? $"The engine failed ({failure}).");
        }

        if (chunk.Done)
        {
            answer.Done = true;
            answer.PromptTokens = chunk.PromptTokens;
            answer.ResponseTokens = chunk.ResponseTokens;
            answer.Prefill = chunk.Prefill;
            answer.Reopened = chunk.Reopened;
        }

        List<LlmToolCall>? calls = null;
        if (forbidCalls && chunk.ToolCalls is { Count: > 0 })
            answer.CallsLeftOut = true;
        else if (chunk.ToolCalls is { Count: > 0 } made)
        {
            calls = [.. made.Select(c => new LlmToolCall(new Tool(c.Name), ToolArguments.Parse(c.ArgumentsJson), $"call_{Guid.NewGuid():N}"))];
            answer.Calls.AddRange(calls);
        }

        if (!string.IsNullOrEmpty(chunk.Text))
            answer.Text.Append(chunk.Text);

        var thought = string.IsNullOrEmpty(chunk.Thinking) ? null : chunk.Thinking;
        return string.IsNullOrEmpty(chunk.Text) && calls is null && thought is null
            ? null
            : new LlmStreamChunk(string.IsNullOrEmpty(chunk.Text) ? null : chunk.Text, calls, false, ThinkingDelta: thought);
    }

    // The message to send: the request's new message when the open conversation holds everything before it, otherwise
    // the request's last message after the conversation is opened with the rest. A turn's first request goes on from
    // the turn before when that turn is the one the engine holds: the engine keeps the turn as the model read it (its
    // drafts sent back by a reply check, a skill's tools, a reply before it was corrected), which the history replays
    // as recorded, so what the engine holds of it is not compared, only what came before it and how it opened.
    private async Task<LiteRtLmMessage> ContinueOrOpenAsync(
        string system, IReadOnlyList<LiteRtLmTool> tools, List<LlmMessage> history, int? turnStart, CancellationToken cancellationToken)
    {
        if (history.Count == 0 || history[^1].Role == LlmRole.Assistant)
            throw new LiteRtLmException("A request ends with the person's message or the results of the calls before it.");

        var last = LastGroup(history);
        var opensTurn = turnStart == history.Count - last;
        LiteRtLmMessage send;
        if (Holds(system, tools, history.GetRange(0, history.Count - last)))
        {
            Continued++;
            send = LiteRtLmWire.Group(history.GetRange(history.Count - last, last));
        }
        else if (opensTurn && GoesOnFromHeldTurn(system, tools, history, turnStart!.Value))
        {
            Continued++;
            // From here the history as replayed is what later requests are compared with.
            _held = history.GetRange(0, turnStart.Value);
            send = LiteRtLmWire.Group(history.GetRange(turnStart.Value, last));
        }
        else
        {
            await OpenAsync(system, tools, history.GetRange(0, history.Count - last), cancellationToken);
            send = LiteRtLmWire.Group(history.GetRange(history.Count - last, last));
        }

        if (opensTurn)
        {
            _baseline = history.GetRange(0, turnStart!.Value);
            _turnOpen = history[turnStart.Value];
        }

        return send;
    }

    // Whether the open conversation holds exactly this instruction, these tools and this history.
    private bool Holds(string system, IReadOnlyList<LiteRtLmTool> tools, List<LlmMessage> history) =>
        _held is { } held && _system == system && SameTools(_tools, tools)
        && held.Count == history.Count && Enumerable.Range(0, held.Count).All(i => LiteRtLmWire.Same(held[i], history[i]));

    // Whether the engine holds the turn this request's history replays last: the engine answered it in full, its
    // history before it is what was compared then, it opened on the same message, and no other turn came between.
    private bool GoesOnFromHeldTurn(string system, IReadOnlyList<LiteRtLmTool> tools, List<LlmMessage> history, int turnStart) =>
        _held is not null && _baseline is { } baseline && _turnOpen is { } opened
        && _system == system && SameTools(_tools, tools)
        && baseline.Count < turnStart
        && Enumerable.Range(0, baseline.Count).All(i => LiteRtLmWire.Same(baseline[i], history[i]))
        && LiteRtLmWire.Same(opened, history[baseline.Count])
        && !ClearedSinceSent(history.GetRange(baseline.Count, turnStart - baseline.Count))
        // A recorded turn replays one person's message, the one it opens with; another means another turn came between.
        && !history.Skip(baseline.Count + 1).Take(turnStart - baseline.Count - 1).Any(m => m.Role == LlmRole.User);

    // Whether a result of the held turn was cleared after the engine read it: going on would keep what was cleared to make room.
    private bool ClearedSinceSent(List<LlmMessage> replayed) =>
        replayed.Any(m => m is { Cleared: true, ToolCallId: { } id } && _held!.Any(h => h.ToolCallId == id && h.Content != m.Content));

    // Where the turn's own messages begin among the history the engine is sent: the index in the request, less the
    // leading system messages and the empty model messages the history passes over.
    private static int? TurnStartIn(IReadOnlyList<LlmMessage> messages, int? turnStart)
    {
        if (turnStart is not { } at || at < 0 || at > messages.Count)
            return null;
        var lead = messages.TakeWhile(m => m.Role == LlmRole.System).Count();
        return at < lead ? null : messages.Take(at).Skip(lead).Count(LiteRtLmWire.Meaningful);
    }

    // Opens the engine's conversation. With prefill the engine reads it whole as it opens, which a warm-up asks for;
    // otherwise it reads it with the message sent next.
    private async Task OpenAsync(
        string system, IReadOnlyList<LiteRtLmTool> tools, List<LlmMessage> initial, CancellationToken cancellationToken, bool prefill = false)
    {
        Opened++;
        var messages = new List<LiteRtLmMessage>();
        for (var i = 0; i < initial.Count; i += LiteRtLmWire.Run(initial, i))
            messages.Add(LiteRtLmWire.Group(initial.GetRange(i, LiteRtLmWire.Run(initial, i))));
        logger.LogInformation(
            "Opening the engine's conversation with {Messages} messages and {Tools} tools{Prefill}",
            messages.Count, tools.Count, prefill ? ", read now" : "");
        // The engine closes the conversation it holds before it opens another, so an opening that fails leaves none.
        _held = null;
        try
        {
            await engine.OpenAsync(
                new LiteRtLmConversation(system, tools, messages, prefill, Sampling(), _withoutThinking, Keeps(system, tools, messages.Count)), cancellationToken);
        }
        catch (LiteRtLmException failed) when (LiteRtLmRefusal.Read(failed.Message) is { } tooLarge)
        {
            throw tooLarge;
        }

        _system = system;
        _tools = tools;
        _held = [.. initial];
        _ledger.Open(system, tools, initial);
    }

    // Whether the opening is one to keep read. The harness's own work and a conversation with history are not.
    private bool Keeps(string system, IReadOnlyList<LiteRtLmTool> tools, int messages)
    {
        if (messages > 0 || _withoutThinking)
            return false;
        var opening = new Opening(system, tools);
        if (_kept is null || opening.Same(_seen))
            (_kept, _seen) = (opening, null);
        else if (!opening.Same(_kept))
            _seen = opening;
        return opening.Same(_kept);
    }

    private sealed record Opening(string System, IReadOnlyList<LiteRtLmTool> Tools)
    {
        public bool Same(Opening? other) => other is not null && System == other.System && SameTools(other.Tools, Tools);
    }

    // The profile's sampling, when it names all of it; otherwise the engine keeps its own.
    private LiteRtLmSampling? Sampling() =>
        model?.Profile is { TopK: { } topK, TopP: { } topP } profile ? new LiteRtLmSampling(topK, topP, profile.Temperature) : null;

    // How many messages from the end make the last message the engine is sent: the results that follow one
    // model message's calls go as one message.
    private static int LastGroup(List<LlmMessage> history)
    {
        var count = 1;
        if (history[^1].Role == LlmRole.Tool)
            while (count < history.Count && history[^(count + 1)].Role == LlmRole.Tool)
                count++;
        return count;
    }

    private static bool SameTools(IReadOnlyList<LiteRtLmTool>? held, IReadOnlyList<LiteRtLmTool> asked) =>
        held is not null && held.SequenceEqual(asked);

    private sealed class Answer
    {
        public StringBuilder Text { get; } = new();

        public List<LlmToolCall> Calls { get; } = [];

        public bool Done { get; set; }

        public bool Filled { get; set; }

        public bool Repaired { get; set; }

        public bool CallsLeftOut { get; set; }

        public int PromptTokens { get; set; }

        public int ResponseTokens { get; set; }

        public string? Prefill { get; set; }

        public bool Reopened { get; set; }
    }
}

/// <summary>The engine failed a request; the message says how.</summary>
public sealed class LiteRtLmException(string message) : Exception(message);
