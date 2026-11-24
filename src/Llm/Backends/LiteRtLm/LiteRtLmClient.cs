using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Backends.Scheduling;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Backends.LiteRtLm;

/// <summary>
/// The LiteRT-LM provider: the loop's requests answered by an engine in the host's process
/// (<see cref="ILiteRtLmEngine"/>).
/// <para>
/// The loop sends the whole conversation with every request; the engine keeps the conversation it holds.
/// So one stays open, and while a request only adds to what it holds (the person's next message, or the
/// results of the calls it just made), only the new message is sent: the engine's counterpart of a
/// llama.cpp slot's cached prefix. The person's earlier message is held as it was sent, with the reminder that
/// followed it, and matches the history that replays it without one. Another system instruction, other tools or a
/// history that differs otherwise open it again from the request. A model message with neither text nor calls is not part of the history the
/// loop keeps, so it is passed over on both sides when they are compared.
/// </para>
/// <para>
/// A call the engine cannot parse ends the model's answer; the same input would give the same call, so the
/// conversation is opened again from the request and the model is told the call was unreadable.
/// </para>
/// <para>
/// A warm-up (the scheduler's <see cref="SchedulerOptions.WarmupMessage"/> with a one-token cap) opens the
/// conversation with the instruction and the tools and sends nothing, so the first turn continues it.
/// </para>
/// <para>
/// The engine has no way to forbid calls, so a request whose tool choice is <c>none</c> keeps the model's
/// text and leaves its calls out.
/// </para>
/// </summary>
public sealed class LiteRtLmClient(
    ILiteRtLmEngine engine, ILlmContextWindow window, IOptions<SchedulerOptions> scheduler, ILogger<LiteRtLmClient> logger) : ILlmClient
{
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
        catch (LiteRtLmException failed)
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
            var (system, history) = Split(messages);
            var declared = (tools ?? []).Select(Declaration).ToList();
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
                held = null;
                _held = null;
                await foreach (var chunk in engine.SendAsync(new LiteRtLmMessage(LiteRtLmMessage.User, UnreadableCallNote), options?.MaxTokens, cancellationToken))
                {
                    if (Read(chunk, answer, forbidCalls, cancellationToken) is { } piece)
                        yield return piece;
                }
            }

            if (!answer.Done)
                throw new LiteRtLmException("The engine ended its answer without finishing it.");

            if (held is not null && !answer.CallsLeftOut)
            {
                held.AddRange(history.Skip(held.Count));
                var made = new LlmMessage(LlmRole.Assistant, answer.Text.ToString()) { ToolCalls = answer.Calls.Count > 0 ? answer.Calls : null };
                if (Meaningful(made))
                    held.Add(made);
                _held = held;
            }

            yield return new LlmStreamChunk(null, null, true, new LlmUsage(answer.PromptTokens, answer.ResponseTokens, window.Current));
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
            throw new LiteRtLmException(chunk.Message ?? $"The engine failed ({failure}).");
        }

        if (chunk.Done)
        {
            answer.Done = true;
            answer.PromptTokens = chunk.PromptTokens;
            answer.ResponseTokens = chunk.ResponseTokens;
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
        if (_held is { } held && _system == system && SameTools(_tools, tools)
            && held.Count == history.Count - last && Enumerable.Range(0, held.Count).All(i => Holds(held[i], history[i])))
        {
            Continued++;
            send = Group(history.GetRange(held.Count, last));
        }
        else if (opensTurn && GoesOnFromHeldTurn(system, tools, history, turnStart!.Value))
        {
            Continued++;
            // From here the history as replayed is what later requests are compared with.
            _held = history.GetRange(0, turnStart.Value);
            send = Group(history.GetRange(turnStart.Value, last));
        }
        else
        {
            await OpenAsync(system, tools, history.GetRange(0, history.Count - last), cancellationToken);
            send = Group(history.GetRange(history.Count - last, last));
        }

        if (opensTurn)
        {
            _baseline = history.GetRange(0, turnStart!.Value);
            _turnOpen = history[turnStart.Value];
        }

        return send;
    }

    // Whether the engine holds the turn this request's history replays last: the engine answered it in full, its
    // history before it is what was compared then, it opened on the same message, and no other turn came between.
    private bool GoesOnFromHeldTurn(string system, IReadOnlyList<LiteRtLmTool> tools, List<LlmMessage> history, int turnStart) =>
        _held is not null && _baseline is { } baseline && _turnOpen is { } opened
        && _system == system && SameTools(_tools, tools)
        && baseline.Count < turnStart
        && Enumerable.Range(0, baseline.Count).All(i => Holds(baseline[i], history[i]))
        && Holds(opened, history[baseline.Count])
        // A recorded turn replays one person's message, the one it opens with; another means another turn came between.
        && !history.Skip(baseline.Count + 1).Take(turnStart - baseline.Count - 1).Any(m => m.Role == LlmRole.User);

    // Where the turn's own messages begin among the history the engine is sent: the index in the request, less the
    // leading system messages and the empty model messages the history passes over.
    private static int? TurnStartIn(IReadOnlyList<LlmMessage> messages, int? turnStart)
    {
        if (turnStart is not { } at || at < 0 || at > messages.Count)
            return null;
        var lead = messages.TakeWhile(m => m.Role == LlmRole.System).Count();
        return at < lead ? null : messages.Take(at).Skip(lead).Count(Meaningful);
    }

    private async Task OpenAsync(string system, IReadOnlyList<LiteRtLmTool> tools, List<LlmMessage> initial, CancellationToken cancellationToken)
    {
        Opened++;
        var messages = new List<LiteRtLmMessage>();
        for (var i = 0; i < initial.Count; i += Run(initial, i))
            messages.Add(Group(initial.GetRange(i, Run(initial, i))));
        logger.LogInformation("Opening the engine's conversation with {Messages} messages and {Tools} tools", messages.Count, tools.Count);
        await engine.OpenAsync(new LiteRtLmConversation(system, tools, messages), cancellationToken);
        _system = system;
        _tools = tools;
        _held = [.. initial];
    }

    // The leading system messages are the instruction; the rest is the history, its empty model messages passed over.
    private static (string System, List<LlmMessage> History) Split(IReadOnlyList<LlmMessage> messages)
    {
        var lead = messages.TakeWhile(m => m.Role == LlmRole.System).ToList();
        return (string.Join("\n\n", lead.Select(m => m.Content)), [.. messages.Skip(lead.Count).Where(Meaningful)]);
    }

    private static bool Meaningful(LlmMessage message) =>
        message.Role != LlmRole.Assistant || !string.IsNullOrWhiteSpace(message.Content) || message.ToolCalls is { Count: > 0 };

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

    // How many messages from index make one engine message.
    private static int Run(List<LlmMessage> messages, int index)
    {
        if (messages[index].Role != LlmRole.Tool)
            return 1;
        var end = index;
        while (end < messages.Count && messages[end].Role == LlmRole.Tool)
            end++;
        return end - index;
    }

    private static LiteRtLmMessage Group(List<LlmMessage> group)
    {
        var first = group[0];
        return first.Role switch
        {
            LlmRole.Tool => new LiteRtLmMessage(
                LiteRtLmMessage.ToolRole,
                ToolResponses: [.. group.Select(m => new LiteRtLmToolResponse(m.ToolName?.Name ?? "", m.Content))]),
            LlmRole.Assistant => new LiteRtLmMessage(
                LiteRtLmMessage.Model,
                first.Content,
                ToolCalls: first.ToolCalls is { Count: > 0 } calls
                    ? [.. calls.Select(c => new LiteRtLmToolCall(c.Name.Name, c.Arguments.GetRawText()))]
                    : null),
            LlmRole.System => new LiteRtLmMessage(LiteRtLmMessage.System, first.Content),
            _ => new LiteRtLmMessage(
                LiteRtLmMessage.User,
                first.Content,
                first.Images is { Count: > 0 } images ? [.. images.Select(i => new LiteRtLmImage(i.MimeType, i.Bytes))] : null),
        };
    }

    private static LiteRtLmTool Declaration(LlmToolDefinition tool) =>
        new(tool.Name, tool.Description, tool.ParametersSchema.GetRawText());

    private static bool SameTools(IReadOnlyList<LiteRtLmTool>? held, IReadOnlyList<LiteRtLmTool> asked) =>
        held is not null && held.SequenceEqual(asked);

    // Whether the message the engine holds is the one the history replays: the same, or the person's message as it
    // was sent with what followed it then (the loop's reminder, after a blank line), which the history replays
    // without, since a reminder is never recorded. The engine holds what the model read, so the conversation goes on.
    private static bool Holds(LlmMessage held, LlmMessage replayed)
    {
        if (Same(held, replayed))
            return true;
        if (held.Role != LlmRole.User || replayed.Role != LlmRole.User || (held.Images?.Count ?? 0) != (replayed.Images?.Count ?? 0))
            return false;
        var sent = held.Content.Trim();
        var kept = replayed.Content.Trim();
        return kept.Length > 0 && sent.Length > kept.Length && sent.StartsWith(kept, StringComparison.Ordinal)
            && sent.AsSpan(kept.Length).StartsWith("\n\n", StringComparison.Ordinal);
    }

    // Two messages the model reads alike: their call ids are the provider's own and are left out.
    private static bool Same(LlmMessage a, LlmMessage b) =>
        a.Role == b.Role
        && a.Content.Trim() == b.Content.Trim()
        && a.ToolName == b.ToolName
        && (a.Images?.Count ?? 0) == (b.Images?.Count ?? 0)
        && (a.ToolCalls?.Count ?? 0) == (b.ToolCalls?.Count ?? 0)
        && (a.ToolCalls ?? []).Zip(b.ToolCalls ?? []).All(p => p.First.Name == p.Second.Name && JsonElement.DeepEquals(p.First.Arguments, p.Second.Arguments));

    private sealed class Answer
    {
        public StringBuilder Text { get; } = new();

        public List<LlmToolCall> Calls { get; } = [];

        public bool Done { get; set; }

        public bool Repaired { get; set; }

        public bool CallsLeftOut { get; set; }

        public int PromptTokens { get; set; }

        public int ResponseTokens { get; set; }
    }
}

/// <summary>The engine failed a request; the message says how.</summary>
public sealed class LiteRtLmException(string message) : Exception(message);
