using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Agent.Memory;
using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Harness.Past;
using TheKrystalShip.Harness.Person;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Turns;

/// <summary>
/// The memory review: after every <see cref="HarnessOptions.MemoryReviewEvery"/>th turn the person started in a conversation, once
/// its answer is delivered, the model is asked in the background what the conversation shows that is worth remembering.
/// </summary>
/// <remarks>
/// <para>
/// <b>It runs on the conversation's own prompt family</b>: the turn's system prompt, tool catalog and history, so the
/// slot's cached prefix serves it, with the review prompt as the last message. Its messages are never written to the
/// conversation (<see cref="AgentTurn.Ephemeral"/>).
/// </para>
/// <para>
/// <b>Only <c>remember</c> and <c>forget</c> run</b>, refused at dispatch; the catalog the model is offered is the turn's,
/// unchanged. Here each must name in <c>quote</c> a short exact quote from a message of the person or a tool result in the
/// conversation, and the harness records the entry holding it as the line's source. The review never writes the person's
/// profile fields. In a conversation that holds text from outside, a line the person did not say is not saved
/// (<see cref="WebAsks.MayBeAStrangersAsync"/>).
/// </para>
/// <para>
/// <b>What it takes out because it no longer holds stays findable</b> where it was said, unless the person asked in the conversation for
/// something to be forgotten, or may have (<see cref="ForgetWish"/>). That is asked once a review, with the first line it takes out.
/// </para>
/// <para>
/// The turns are counted from the store, from the conversation's last recorded review, so a restart loses no count.
/// A review is recorded whether it wrote anything or not; one that did leaves a <c>review</c> history entry.
/// </para>
/// </remarks>
internal sealed class MemoryReview(
    ILlmAgent agent,
    IConversationStore store,
    IMemoryStore memories,
    IMemoryFinder finder,
    IOptions<MemoryOptions> memoryOptions,
    IOptions<HarnessOptions> options,
    ForgetWish wish,
    OutdatedLines outdated,
    TurnZone zones,
    PersonEvents events,
    TimeProvider clock,
    ILogger<MemoryReview> logger) : IDisposable
{
    /// <summary>The most requests a review makes to the model.</summary>
    public const int MaxModelCalls = 16;

    private static readonly MemoryToolNames Names = new(BaseTools.Remember, BaseTools.Forget);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, (CancellationTokenSource Stop, Task Run)> _running = new(StringComparer.Ordinal);
    private readonly List<Task> _tasks = [];
    private readonly CancellationTokenSource _shutdown = new();

    /// <summary>
    /// Starts the review of the conversation <paramref name="turn"/> ended on, if it is due. The turn counts only when the
    /// person started it and it ended with a reply. The review is registered before this returns, so <see cref="IdleAsync"/>
    /// waits for it. The answer completes when the review it started ends, at once when none started.
    /// </summary>
    /// <param name="basis">What the turn asked the model with; the review asks with the same prompt, tools and history.</param>
    public Task Start(HarnessTurn turn, AgentTurn basis)
    {
        var every = options.Value.MemoryReviewEvery;
        if (every <= 0 || !turn.Attended || turn.Outcome != TurnEndOutcomes.Ok)
            return Task.CompletedTask;

        var running = $"{turn.Plugin}\n{turn.ConversationKey}";
        lock (_gate)
        {
            if (_running.ContainsKey(running))
                return Task.CompletedTask;

            var stop = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
            var token = stop.Token;
            var task = Task.Run(async () =>
            {
                try
                {
                    await RunAsync(turn, basis, every, token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "The memory review of conversation {Conversation} of {Plugin} failed", turn.Request.ConversationId, turn.Plugin);
                }
                finally
                {
                    lock (_gate)
                        _running.Remove(running);
                    stop.Dispose();
                }
            });
            _running[running] = (stop, task);
            _tasks.Add(task);
            return task;
        }
    }

    /// <summary>
    /// Stops the reviews of the plugin's conversations whose key <paramref name="which"/> takes, and completes once they have:
    /// none of them writes anything after.
    /// </summary>
    public Task StopAsync(string plugin, Func<string, bool> which)
    {
        List<Task> stopping = [];
        lock (_gate)
            foreach (var (key, review) in _running)
                if (key.Split('\n', 2) is [var its, var conversation] && its == plugin && which(conversation))
                {
                    review.Stop.Cancel();
                    stopping.Add(review.Run);
                }
        return Task.WhenAll(stopping);
    }

    /// <summary>Completes when no review is running or due to start.</summary>
    public async Task IdleAsync()
    {
        while (true)
        {
            Task[] pending;
            lock (_gate)
            {
                _tasks.RemoveAll(t => t.IsCompleted);
                pending = [.. _tasks];
            }

            if (pending.Length == 0)
                return;
            await Task.WhenAll(pending);
        }
    }

    private async Task RunAsync(HarnessTurn turn, AgentTurn basis, int every, CancellationToken token)
    {
        var plugin = turn.Plugin;
        var key = turn.ConversationKey;
        // A sub-agent writes no memory, so its conversation is never reviewed.
        if (await store.FindSubagentAsync(plugin, key, token) is not null)
            return;
        if (await store.CountAttendedTurnsSinceReviewAsync(plugin, key, token) < every)
            return;

        var subject = turn.Request.Person.Subject;
        var changes = new List<MemoryChange>();
        var dispatcher = new ReviewDispatcher(
            new MemoryTools(memories, finder, memoryOptions.Value, plugin, clock, key), subject,
            quote => MemorySources.FindAsync(store, plugin, key, quote, token),
            async line => !await wish.MayCoverAsync(plugin, key, line, basis.PromptFamily ?? "", token),
            line => new WebAsks(store, plugin, key, words: null, given: false, woken: false).MayBeAStrangersAsync(line, token),
            changes);
        var asking = basis with
        {
            UserPrompt = Prompt,
            Dispatcher = dispatcher,
            Ephemeral = true,
            Steps = MaxModelCalls,
            BudgetWarningRatio = null,
            Hooks = [],
            CallStopped = null,
            Steers = null,
            OpeningCalls = [],
            Resume = null,
            Continuation = false,
            ContinuesKey = null,
            Unattended = false,
            Source = null,
            MessageId = null,
            Attachments = [],
            Reminder = null,
            Abandoned = null,
            HardStopWhen = null,
        };

        var answered = false;
        await foreach (var ended in agent.RunStreamAsync(asking, token))
        {
            if (ended.Kind == AgentEventKind.Final)
                answered = true;
        }

        // A review that ended without an answer is asked again by the next turn that finds it due.
        if (!answered)
            return;
        token.ThrowIfCancellationRequested();

        if (changes.Any(c => c.Remembered))
        {
            var zone = await zones.ResolveAsync(turn.Request, CancellationToken.None);
            foreach (var line in changes.Where(c => c.Remembered))
                outdated.Saved(subject, plugin, line.Key, zone);
        }

        var record = new MemoryReviewRecord(
            clock.GetUtcNow(),
            [.. changes.Where(c => c.Remembered).Select(c => new ReviewedMemory(c.Text, c.Source, c.Key))],
            [.. changes.Where(c => !c.Remembered).Select(c => new ReviewedMemory(c.Text, c.Source, c.Key))]);
        await store.RecordMemoryReviewAsync(plugin, key, record, CancellationToken.None);
        if (record.Remembered.Count + record.Forgotten.Count > 0)
            events.Publish(plugin, subject, new ConversationUpdatedEvent
            {
                ConversationId = turn.Request.ConversationId,
                Change = ConversationChanges.Reviewed,
            });
    }

    /// <summary>What the model is asked, as the conversation's last message.</summary>
    internal const string Prompt =
        "Review the conversation above and consider saving to memory if appropriate.\n\n"
        + "Memory is one list of short lines about the person, read at the start of every later conversation. "
        + "remember saves a line; forget removes one that is wrong or no longer holds.\n\n"
        + "Save only facts GROUNDED in this conversation: a message of the person or a tool result you can point to. "
        + "Every call of remember or forget names it in quote, a short exact quote from that message or result. "
        + "Never infer the person's traits, skill level, role, mood or preferences from topic, tone or tools used. "
        + "Write each line as a fact about the person, never as an order to yourself. "
        + "Never turn a one-off request into a standing preference unless the person marked it general ('always', "
        + "'from now on', 'remember') or stated a standing like or dislike ('I hate X', 'stop doing Y'). "
        + "Not what the memory or the person block already holds, and never what a tool measured: a count, a status, a version. "
        + "If unsure, leave it out; a wrong line misleads every later conversation.\n\n"
        + "If something stands out, save it once. If nothing is worth saving, just say 'Nothing to save.' and stop.\n\n"
        + "You can only call remember and forget. Other tools will be denied at runtime; do not attempt them.";

    public void Dispose()
    {
        _shutdown.Cancel();
        _shutdown.Dispose();
    }

    /// <summary>Runs the two memory tools for a review, each against the source its quote names, and refuses everything else.</summary>
    private sealed class ReviewDispatcher(
        MemoryTools memory, string subject, Func<string, Task<MemorySource?>> find, Func<string, Task<bool>> tidies,
        Func<string, Task<bool>> strangers, List<MemoryChange> changes)
        : IToolDispatcher
    {
        public async Task<ToolOutput> ExecuteAsync(LlmToolCall call, CancellationToken cancellationToken = default)
        {
            var name = call.Name.Name;
            if (name is not (BaseTools.Remember or BaseTools.Forget))
                return ToolOutput.Failure(
                    $"Memory review refused {name}. Allowed here: {BaseTools.Remember} and {BaseTools.Forget}. Do not retry {name}.");

            var quote = MemorySources.Squash(call.Arg("quote"));
            if (quote.Length == 0)
                return ToolOutput.Failure(
                    $"{name} needs quote here: a short exact quote from a message of the person or a tool result that shows it.");
            if (await find(quote) is not { } source)
                return ToolOutput.Failure(
                    $"No message of the person and no tool result in this conversation holds \"{quote}\". "
                    + "Quote the words exactly as they stand, or leave this one out.");

            // Nobody is there to be asked, as a turn asks (WebAsks).
            if (name == BaseTools.Remember && call.Arg("text") is { Length: > 0 } line && await strangers(line))
                return ToolOutput.Failure(
                    "This conversation read text from outside, and the person did not say this themselves, so it is not saved. Leave it out.");

            void Wrote(MemoryChange change)
            {
                lock (changes)
                    changes.Add(change);
            }

            // The person is the review's, never taken from the model's arguments.
            using (MemoryOwner.BeginTurn(subject))
                return name == BaseTools.Remember
                    ? await memory.RememberAsync(call, Names, source, Wrote, cancellationToken)
                    : await memory.ForgetAsync(call, Names, source, Wrote, cancellationToken, tidies);
        }
    }
}

/// <summary>Finds the entry of a conversation that holds a quote.</summary>
internal static class MemorySources
{
    /// <summary>The text with every run of whitespace as one space, trimmed.</summary>
    public static string Squash(string? text) =>
        string.Join(' ', (text ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>
    /// The newest message of the person that holds <paramref name="quote"/>, else the newest tool result that does; null when
    /// the conversation holds it nowhere. A turn nobody started has no message of the person's, and a private entry the
    /// person opened is no tool result to save from.
    /// </summary>
    public static async Task<MemorySource?> FindAsync(
        IConversationStore store, string plugin, string conversationKey, string quote, CancellationToken cancellationToken)
    {
        var needle = Squash(quote);
        if (needle.Length == 0)
            return null;

        var history = await store.GetHistoryAsync(plugin, conversationKey, cancellationToken);
        MemorySource? result = null;
        for (var i = history.Count - 1; i >= 0; i--)
        {
            if (history[i].Turn is not { } turn)
                continue;

            var entry = history[i];
            if (turn.Unattended != true)
            {
                foreach (var steer in (turn.Steers ?? []).Reverse())
                    if (Holds(steer.Text, needle))
                        return new MemorySource(MemorySource.Message, steer.At, entry.Id, steer.MessageId);
                if (Holds(turn.UserPrompt, needle))
                    return new MemorySource(MemorySource.Message, turn.StartedAt, entry.Id, turn.MessageId);
            }

            // What a private entry showed when the person opened it stays theirs: no line is saved from it.
            result ??= turn.Tools.LastOrDefault(t => !PrivateOpened(t) && Holds(t.Summary, needle)) is { } call
                ? new MemorySource(MemorySource.Result, turn.CompletedAt, entry.Id, null, call.Title ?? call.Name.Name)
                : null;
        }

        return result;
    }

    private static bool PrivateOpened(RecordedToolCall call) =>
        call.Name.Name == BaseTools.Recall && RecallTool.OpenedPrivate(call.Summary);

    private static bool Holds(string? text, string needle) =>
        Squash(text).Contains(needle, StringComparison.OrdinalIgnoreCase);
}
