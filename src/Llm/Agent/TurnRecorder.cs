using System.Text;

using Microsoft.Extensions.Logging;

using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Hooks;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Agent;

/// <summary>
/// What one turn leaves in the conversation store: the steps it writes as it runs (<see cref="TurnStep"/>,
/// <see cref="TurnResult"/>) and its record at the end. Every <see cref="ITurnRunner"/> records through it, so a turn reads
/// the same whatever answered it.
/// </summary>
/// <remarks>
/// It is failure-isolated: a write that fails is logged and the turn's end then carries all of its calls, so
/// nothing a reader needs is missing from the end, and no turn fails over its own bookkeeping.
/// </remarks>
internal sealed class TurnRecorder(
    IConversationStore store, AgentTurn turn, DateTimeOffset startedAt, string? resumedKey, ILogger logger, TimeProvider clock)
{
    private int _thinkingWritten;

    /// <summary>Every call the turn made, with what came of it, in order.</summary>
    public List<RecordedToolCall> Calls { get; } = [];

    /// <summary>The reasoning of the whole turn.</summary>
    public StringBuilder Thinking { get; } = new();

    /// <summary>Whether the turn's end is recorded.</summary>
    public bool Ended { get; private set; }

    /// <summary>The key every step of the turn carries.</summary>
    public string Key { get; } = resumedKey ?? "u_" + Guid.NewGuid().ToString("N");

    /// <summary>Whether the turn's head is written: the turn has steps, or continues a turn that has.</summary>
    public bool Opened { get; private set; } = resumedKey is not null;

    /// <summary>What followed the prompt in the message the model was sent, recorded with the turn.</summary>
    public string? Reminder { get; set; }

    /// <summary>Whether every step the turn took is written, so that its end need carry none of them.</summary>
    public bool Covers => Opened && _failed == 0;

    private int _failed;

    /// <summary>Whether the turn was said to be over its budget.</summary>
    public bool OverBudget { get; set; }

    /// <summary>Ends the conversation's unfinished turns other than the one this turn continues.</summary>
    public async Task EndOthersAsync()
    {
        if (turn.Ephemeral)
            return;

        try
        {
            await store.InterruptUnfinishedAsync(turn.Plugin, turn.ConversationId, resumedKey, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not end the unfinished turns of conversation {Conversation}", turn.ConversationId);
        }
    }

    /// <summary>Writes a response of the model's that calls tools, with the reasoning since the last.</summary>
    public async Task StepAsync(IReadOnlyList<LlmToolCall> calls)
    {
        if (turn.Ephemeral)
            return;

        try
        {
            if (!Opened)
            {
                await store.AppendTurnStartAsync(turn.Plugin, Head(), CancellationToken.None);
                Opened = true;
            }

            var written = Thinking.ToString(_thinkingWritten, Thinking.Length - _thinkingWritten);
            await store.AppendTurnStepAsync(
                turn.Plugin,
                new TurnStep(Key, turn.ConversationId, clock.GetUtcNow(), [.. calls], written.Length == 0 ? null : written),
                CancellationToken.None);
            _thinkingWritten = Thinking.Length;
        }
        catch (Exception ex)
        {
            _failed++;
            logger.LogWarning(ex, "Failed to write a step of conversation {Conversation}", turn.ConversationId);
        }
    }

    /// <summary>The steers the turn took, in the order delivered.</summary>
    public List<TurnSteer> Steers { get; } = [];

    /// <summary>The times a stop gate sent the reply back.</summary>
    public List<TurnGate> Gates { get; } = [];

    /// <summary>The turn's hooks, whose answers are recorded with it.</summary>
    public HookRunner? Hooks { get; set; }

    /// <summary>When the turn picked up after a restart.</summary>
    public List<TurnResume> Resumes { get; } = [];

    /// <summary>Takes a message the person sent while the turn ran, and writes it.</summary>
    public async Task SteerAsync(TurnSteer steer)
    {
        Steers.Add(steer);
        if (turn.Ephemeral)
            return;

        try
        {
            if (!Opened)
            {
                await store.AppendTurnStartAsync(turn.Plugin, Head(), CancellationToken.None);
                Opened = true;
            }

            var written = Thinking.ToString(_thinkingWritten, Thinking.Length - _thinkingWritten);
            await store.AppendTurnStepAsync(
                turn.Plugin,
                new TurnStep(Key, turn.ConversationId, steer.At, [], written.Length == 0 ? null : written, steer),
                CancellationToken.None);
            _thinkingWritten = Thinking.Length;
        }
        catch (Exception ex)
        {
            _failed++;
            logger.LogWarning(ex, "Failed to write a steered message of conversation {Conversation}", turn.ConversationId);
        }
    }

    /// <summary>Takes a call that has come to something, and writes it.</summary>
    public async Task ResultAsync(RecordedToolCall call)
    {
        Calls.Add(call);
        if (turn.Ephemeral)
            return;

        if (!Opened)
        {
            _failed++;
            return;
        }

        try
        {
            await store.AppendTurnResultAsync(
                turn.Plugin, new TurnResult(Key, turn.ConversationId, clock.GetUtcNow(), call), CancellationToken.None);
        }
        catch (Exception ex)
        {
            _failed++;
            logger.LogWarning(ex, "Failed to write a result of conversation {Conversation}", turn.ConversationId);
        }
    }

    /// <summary>The reasoning the steps did not take with them: all of it when the end carries the trajectory.</summary>
    private string Unwritten() => Covers ? Thinking.ToString(_thinkingWritten, Thinking.Length - _thinkingWritten) : Thinking.ToString();

    private ConversationTurnRecord Head() => new()
    {
        ConversationId = turn.ConversationId,
        UserDisplay = turn.UserDisplay,
        StartedAt = startedAt,
        CompletedAt = startedAt,
        UserPrompt = turn.UserPrompt,
        Reminder = Reminder,
        Memories = turn.MemoryUses is { Count: > 0 } heldUses ? heldUses : null,
        PastFound = turn.PastFound is { Count: > 0 } heldPast ? heldPast : null,
        Attachments = turn.Attachments.Count > 0 ? turn.Attachments.Select(a => a.Attachment).ToList() : null,
        SystemPromptHash = turn.SystemPromptHash ?? PromptHash.Short(turn.SystemPrompt),
        Tools = [],
        Iterations = 0,
        Outcome = TurnOutcome.Unfinished,
        Think = turn.Think,
        TurnKey = Key,
        Continues = turn.ContinuesKey,
        Unattended = turn.Unattended ? true : null,
        Source = turn.Source,
        MessageId = turn.MessageId,
    };

    /// <summary>
    /// Records the turn's end. Returns the id
    /// the turn is stored under, or 0 when the write failed and the turn has no durable handle. The
    /// write is not tied to the caller's token: a turn that was cancelled is recorded as cancelled.
    /// </summary>
    public async Task<long> EndAsync(int iterations, TurnOutcome outcome, string? final, LlmUsage? usage, string? error = null)
    {
        Ended = true;
        if (turn.Ephemeral)
            return 0;

        try
        {
            return await store.AppendTurnAsync(turn.Plugin, new ConversationTurnRecord
            {
                ConversationId = turn.ConversationId,
                UserDisplay = turn.UserDisplay,
                StartedAt = startedAt,
                CompletedAt = clock.GetUtcNow(),
                UserPrompt = turn.UserPrompt,
                Reminder = Reminder,
                Memories = turn.MemoryUses is { Count: > 0 } uses ? uses : null,
                PastFound = turn.PastFound is { Count: > 0 } found ? found : null,
                Past = final is { Length: > 0 } && turn.PastDrawnOn?.Invoke(final) is { Count: > 0 } drawnOn ? drawnOn : null,
                Attachments = turn.Attachments.Count > 0 ? turn.Attachments.Select(a => a.Attachment).ToList() : null,
                // Prefer the host's template fingerprint (tracks prompt EDITS, not injected lists);
                // fall back to hashing the whole assembled prompt for hosts that don't supply one.
                SystemPromptHash = turn.SystemPromptHash ?? PromptHash.Short(turn.SystemPrompt),
                // A turn whose steps are all written ends with none of them: the store reads them back by the key.
                Tools = Covers ? [] : Calls,
                Steers = Covers || Steers.Count == 0 ? null : [.. Steers],
                Gates = Gates.Count == 0 ? null : [.. Gates],
                Hooks = Hooks?.Runs is { Count: > 0 } ran ? ran : null,
                Resumes = Resumes.Count == 0 ? null : [.. Resumes],
                Iterations = iterations,
                Outcome = outcome,
                Think = turn.Think,
                Thinking = Unwritten() is { Length: > 0 } unwritten ? unwritten : null,
                TurnKey = Opened ? Key : null,
                Continues = turn.ContinuesKey,
                Unattended = turn.Unattended ? true : null,
                Source = turn.Source,
                MessageId = turn.MessageId,
                Final = final,
                Usage = usage,
                Error = error,
            }, CancellationToken.None);
        }
        catch (Exception ex)
        {
            // Defence in depth: never fail a turn over persisting its record. The turn is unaddressable
            // after this — 0 says so, and a surface that can't name the turn simply offers nothing to act
            // on rather than pointing at whatever id happens to be nearby.
            logger.LogWarning(ex, "Failed to persist conversation turn for {Conversation}", turn.ConversationId);
            return 0;
        }
    }
}
