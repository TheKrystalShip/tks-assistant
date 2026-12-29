using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Harness.Outside.Vendors;
using TheKrystalShip.Hosting;
using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Files;
using TheKrystalShip.Llm.Hooks;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Outside;

/// <summary>
/// Answers a turn with another company's agent, over version 2 of the Agent Client Protocol, in place of the language model. The vendor thinks and
/// keeps the conversation in a session of its own; the instructions, the tools and everything they may do are the harness's.
/// </summary>
/// <remarks>
/// <b>It answers one person.</b> They are signed in to the vendor with an account of their own, and nobody else is answered on it: the first person
/// it answers is the only one until the harness starts again.
/// </remarks>
internal sealed class OutsideAgent(
    IVendor vendor, VendorProcess process, OutsideStanding standing, Door door, OutsideSessions sessions, IConversationStore store,
    IOptions<LlmAgentOptions> loop, IOptions<ConversationOptions> conversation, TimeProvider clock,
    ILogger<OutsideAgent> logger) : ITurnRunner, IAsyncDisposable
{
    // How long the vendor has to come to rest once it was asked to stop.
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(2);

    /// <summary>How long it may be silent before it is looked whether its server is reached.</summary>
    internal TimeSpan Silence { get; init; } = TimeSpan.FromSeconds(4);

    // How long a message that goes beside a result has to be taken in before the result is given.
    private static readonly TimeSpan Beside = TimeSpan.FromMilliseconds(200);

    // The most of an earlier conversation a new session is told, from its end.
    private const int MostPast = 24_000;

    private readonly ConcurrentDictionary<(string Plugin, string Conversation), Opened> _open = new();
    private string? _person;

    /// <summary>A session of a run of the vendor's program, and what it was opened with.</summary>
    private sealed class Opened(OutsideAgent agent, IReadOnlyList<LlmToolDefinition> tools) : IBehindTheDoor
    {
        public required string Setup { get; init; }
        public required string Instructions { get; init; }
        public string? Preamble { get; set; }
        public int Run { get; set; }
        public string Session { get; set; } = "";
        public DoorAddress? Address { get; set; }

        /// <summary>The turn that runs in it; null between turns, when a call finds nobody to act for.</summary>
        public OutsideTurn? Turn { get; set; }

        public IReadOnlyList<LlmToolDefinition> Tools => tools;

        public Task<DoorAnswer> CallAsync(string tool, JsonElement arguments, CancellationToken cancellationToken)
        {
            if (Turn is { } turn)
                return turn.CallAsync(tool, arguments, cancellationToken);
            agent.Late(tool);
            return Task.FromResult(new DoorAnswer(["Nobody asked for anything now. Nothing was done."], [], true));
        }
    }

    private void Late(string tool) => logger.LogWarning("{Vendor} called {Tool} with no turn running, and was refused", vendor.Name, tool);

    /// <summary>There is no model to load.</summary>
    public bool Ready => true;

    public async IAsyncEnumerable<AgentEvent> RunStreamAsync(AgentTurn turn, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var told = Channel.CreateUnbounded<AgentEvent>(new UnboundedChannelOptions { SingleReader = true });
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var work = Task.Run(() => RunAsync(turn, told.Writer, stopping.Token), CancellationToken.None);
        try
        {
            await foreach (var happened in told.Reader.ReadAllAsync(CancellationToken.None))
                yield return happened;
            await work;
        }
        finally
        {
            // Whoever followed it stopped listening: the turn stops with them, and is recorded so.
            await stopping.CancelAsync();
            await work.ContinueWith(_ => { }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }
    }

    public async Task ForgetAsync(string plugin, IReadOnlyList<string> conversationIds, CancellationToken cancellationToken = default)
    {
        foreach (var id in conversationIds)
        {
            if (_open.TryRemove((plugin, id), out var opened) && opened.Address is { } address)
                door.Close(address);
            if (sessions.Of(plugin, id) is not { } held || held.Vendor != vendor.Id)
                continue;
            sessions.Drop(plugin, id);
            try
            {
                using var patience = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                patience.CancelAfter(TimeSpan.FromSeconds(10));
                await process.DeleteAsync(held.Session, patience.Token);
            }
            catch (Exception ex) when (ex is VendorException or VendorGoneException or OperationCanceledException)
            {
                logger.LogWarning("{Vendor} did not delete its session of a deleted conversation: {Reason}", vendor.Name, ex.Message);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await process.DisposeAsync();
        await door.DisposeAsync();
    }

    // ---- a turn -----------------------------------------------------------------------------------

    private async Task RunAsync(AgentTurn turn, ChannelWriter<AgentEvent> told, CancellationToken stopped)
    {
        var recorder = new TurnRecorder(store, turn, turn.Resume?.Entry.Turn?.StartedAt ?? clock.GetUtcNow(), turn.Resume?.TurnKey, logger, clock) { Reminder = turn.Reminder };
        var hooks = new HookRunner(turn.Hooks, clock, logger);
        recorder.Hooks = hooks;
        var results = new TurnResults(store, turn);
        var calls = new CallRunner(turn, hooks, turn.Dispatcher ?? throw new InvalidOperationException("The turn has nothing to run its calls."), results.Mount(), conversation.Value.CutCallNote);
        OutsideTurn? running = null;
        Opened? opened = null;
        try
        {
            await recorder.EndOthersAsync();
            var history = await store.GetHistoryAsync(turn.Plugin, turn.ConversationId, stopped);
            foreach (var done in turn.Resume?.Rounds.SelectMany(r => r.Results) ?? [])
                recorder.Calls.Add(done);
            running = new OutsideTurn(
                turn, vendor, recorder, calls, results, hooks, loop.Value, history.Sum(e => e.Turn?.Tools.Count ?? 0) + recorder.Calls.Count, told, BesideAsync, clock, logger, stopped);

            if (!Answers(turn))
            {
                await FailAsync($"{vendor.Name} answers one person here, with an account of their own.");
                return;
            }

            await process.ReadyAsync(stopped);
            var last = history.LastOrDefault(e => e.Turn is { Outcome: not TurnOutcome.Unfinished })?.Id ?? 0;
            (opened, var isNew) = await OpenAsync(turn, last, stopped);
            opened.Turn = running;
            using (process.Follow(opened.Session, running.Take))
            {
                var message = await FirstMessageAsync(turn, opened, isNew, stopped);
                while (true)
                {
                    await SendAsync(opened, running, message, stopped);
                    var rest = await RestAsync(opened, running, stopped);
                    if (running.Over is { } over)
                    {
                        await StopAsync(opened, running);
                        await OverAsync(over);
                        return;
                    }

                    if (rest.Error is { } error)
                        throw new VendorException(error);

                    // What the person sent while it wrote its answer is answered in the same turn.
                    var late = await running.SaidMeanwhileAsync(closing: true, stopped);
                    if (late.Count == 0)
                        break;
                    message = [.. late.Select(text => new PromptPart("text", text))];
                    running.GoesOn();
                }
            }

            standing.Answered();
            var (reply, outcome) = running.Text is { Length: > 0 } text ? (text, TurnOutcome.Ok) : (loop.Value.EmptyReplyReply, TurnOutcome.Empty);
            if (outcome == TurnOutcome.Empty)
                told.TryWrite(AgentEvent.Token(reply));
            var steps = turn.Steps is { } most && running.Rounds > most ? TurnLimits.Steps : null;
            told.TryWrite(AgentEvent.Final(reply, running.Usage, await EndAsync(outcome, reply), outcome, steps, steps is null ? null : running.Rounds));
        }
        catch (OperationCanceledException) when (stopped.IsCancellationRequested)
        {
            if (opened is not null && running is not null)
                await StopAsync(opened, running);
            // The host is stopping and the turn wrote steps: it stays unfinished, and is gone on with when the host is back.
            if (!(recorder.Opened && turn.Abandoned?.Invoke() == true))
                await EndAsync(TurnOutcome.Cancelled, running?.Text);
            throw;
        }
        catch (VendorException refused)
        {
            var trouble = vendor.Read(refused.Error);
            standing.Failed(trouble, refused.Error.Data?.RetryAfterMs is { } after ? clock.GetUtcNow().AddMilliseconds(after) : null);
            if (trouble == VendorTrouble.SignedOut)
                process.SignedOut();
            await FailAsync(trouble switch
            {
                VendorTrouble.SignedOut => $"{vendor.Name} is not signed in, so it cannot answer. Sign in to it and ask again.",
                VendorTrouble.NoModels => $"{vendor.Name} has no model for this account that can answer here. It needs a plan or credits.",
                VendorTrouble.OutOfFree => $"{vendor.Name} gives no free answers for now. Pick another model, or ask again later.",
                VendorTrouble.OutOfUsage => $"{vendor.Name} has no usage left for now. {refused.Message}",
                _ => $"{vendor.Name} could not answer: {refused.Message}",
            });
        }
        catch (VendorUnreachableException)
        {
            standing.Failed(VendorTrouble.Unreachable);
            await FailAsync($"{vendor.Name} cannot be reached. Look at the connection of this computer and ask again.");
        }
        catch (VendorGoneException gone)
        {
            logger.LogWarning("{Vendor} is gone in the middle of a turn: {Reason}", vendor.Name, gone.Message);
            await FailAsync($"{vendor.Name} stopped working, so there is no answer. Ask again to start it anew.");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "A turn of {Vendor} failed", vendor.Name);
            await FailAsync("The assistant failed.");
        }
        finally
        {
            if (opened is not null)
                opened.Turn = null;
            told.TryComplete();
        }

        async Task BesideAsync(IReadOnlyList<PromptPart> message)
        {
            await SendAsync(opened!, running!, message, stopped);
            // It answers nothing when it has taken it, and what its other input brings may overtake it.
            await Task.Delay(Beside, clock, stopped);
        }

        // Records the turn's end, and that the session holds the conversation up to it.
        async Task<long> EndAsync(TurnOutcome outcome, string? text, string? error = null)
        {
            if (running is not null)
                await running.SettleAsync();
            running?.KeepThoughts();
            var id = await recorder.EndAsync(running?.Rounds + 1 ?? 0, outcome, string.IsNullOrEmpty(text) ? null : text, running?.Usage, error);
            if (id > 0 && opened is not null)
                sessions.Keep(turn.Plugin, turn.ConversationId, new OutsideSession(vendor.Id, opened.Session, id));
            return id;
        }

        async Task FailAsync(string why)
        {
            await EndAsync(TurnOutcome.Error, running?.Text, why);
            told.TryWrite(AgentEvent.Error(why));
        }

        async Task OverAsync(TurnOver over)
        {
            var text = running.Text;
            var id = await EndAsync(over.Outcome, text, over.Outcome == TurnOutcome.Ok ? null : over.Why);
            told.TryWrite(over switch
            {
                { Hook: { } hook } => AgentEvent.HookBroke(hook),
                { Outcome: TurnOutcome.Ok } => AgentEvent.Final(text, running.Usage, id),
                { Outcome: TurnOutcome.Interrupted } => AgentEvent.Interrupted(over.Why!),
                _ => AgentEvent.Error(over.Why!),
            });
        }
    }

    // Gives it a message of the turn. Version 2 takes it and says by itself when it rests; version 1 answers it once the turn is over.
    private async Task SendAsync(Opened opened, OutsideTurn running, IReadOnlyList<PromptPart> message, CancellationToken stopped)
    {
        var sent = new PromptSent(opened.Session, message);
        if (vendor.Protocol > 1)
        {
            await process.AskAsync("session/prompt", sent, VendorJson.Default.AcpCallPromptSent, VendorJson.Default.AnswerOfAnyResult, stopped);
            return;
        }

        running.Asked();
        _ = AnsweredAsync(process.AskAsync("session/prompt", sent, VendorJson.Default.AcpCallPromptSent, VendorJson.Default.AnswerOfPromptDone, CancellationToken.None));

        async Task AnsweredAsync(Task<PromptDone> answer)
        {
            try
            {
                running.Answered((await answer).StopReason, null);
            }
            catch (VendorException refused)
            {
                running.Answered(null, refused.Error);
            }
            catch (VendorGoneException)
            {
                // Whoever follows the session is told so.
            }
        }
    }

    // Waits until it comes to rest. One that is silent may be working or may have no connection, and does not say which.
    private async Task<RestUpdate> RestAsync(Opened opened, OutsideTurn running, CancellationToken stopped)
    {
        var rest = running.RestAsync();
        while (true)
        {
            var before = running.Heard;
            using var waiting = CancellationTokenSource.CreateLinkedTokenSource(stopped);
            var ended = await Task.WhenAny(rest, Task.Delay(Silence, clock, waiting.Token)) == rest;
            await waiting.CancelAsync();
            stopped.ThrowIfCancellationRequested();
            if (ended)
                return await rest;
            if (before < 0 || running.Heard != before || await process.ReachesAsync(stopped))
                continue;
            logger.LogWarning("{Vendor} is silent and its server is not reached", vendor.Name);
            await StopAsync(opened, running);
            throw new VendorUnreachableException();
        }
    }

    // A conversation's key begins with whose it is.
    private bool Answers(AgentTurn turn)
    {
        var whose = ConversationKeys.Split(turn.ConversationId)?.Subject ?? turn.ConversationId;
        return (Interlocked.CompareExchange(ref _person, whose, null) ?? whose) == whose;
    }

    // Has the vendor stop, and ends its program when it does not: nothing of the turn may go on after the person's stop.
    private async Task StopAsync(Opened opened, OutsideTurn running)
    {
        opened.Turn = null;
        if (running.RestAsync() is { IsCompletedSuccessfully: true } && running.Over is null)
            return;
        if (vendor.Protocol == 1)
        {
            await process.TellAsync("session/cancel", new OfSession(opened.Session), VendorJson.Default.AcpCallOfSession);
            var answered = running.AnsweredAsync();
            if (await Task.WhenAny(answered, Task.Delay(Patience, clock)) == answered)
                return;
            await KillAsync();
            return;
        }

        var rested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (process.Follow(opened.Session, message =>
        {
            if (message is null || message.Params(VendorJson.Default.AcpCallUpdateHead).Update?.SessionUpdate == "state_update"
                && message.Params(VendorJson.Default.AcpCallUpdateOfRestUpdate).Update.State == "idle")
                rested.TrySetResult();
        }))
        {
            await process.TellAsync("session/cancel", new OfSession(opened.Session), VendorJson.Default.AcpCallOfSession);
            if (await Task.WhenAny(rested.Task, Task.Delay(Patience, clock)) == rested.Task)
                return;
        }

        await KillAsync();

        async Task KillAsync()
        {
            logger.LogWarning("{Vendor} did not stop when it was asked to, and was ended", vendor.Name);
            await process.EndAsync();
        }
    }

    // ---- its session ------------------------------------------------------------------------------

    // The conversation's session in the program that runs, with the instructions and the tools of this turn.
    private async Task<(Opened Opened, bool IsNew)> OpenAsync(AgentTurn turn, long last, CancellationToken cancellationToken)
    {
        var key = (turn.Plugin, turn.ConversationId);
        var setup = SetupOf(turn);
        var held = sessions.Of(turn.Plugin, turn.ConversationId) is { } kept && kept.Vendor == vendor.Id ? kept : null;
        // A turn that was cut off is in the session though not yet in the conversation.
        var holds = held is not null && (held.Through == last || turn.Resume is not null);
        if (_open.TryGetValue(key, out var there))
        {
            if (holds && there.Session == held!.Session && there.Run == process.Run && there.Setup == setup)
            {
                process.Instruct(there.Instructions);
                return (there, false);
            }

            _open.TryRemove(key, out _);
            if (there.Address is { } old)
                door.Close(old);
        }

        var instructions = string.IsNullOrWhiteSpace(turn.Preamble) ? turn.SystemPrompt : turn.SystemPrompt + "\n\n" + turn.Preamble;
        var opened = new Opened(this, turn.Tools) { Setup = setup, Instructions = instructions, Preamble = turn.Preamble };
        opened.Address = await door.OpenAsync(opened, cancellationToken);
        var folder = process.Folder;
        var isNew = !holds;
        try
        {
            if (holds)
            {
                try
                {
                    standing.Opened(await AskOpenAsync(held!.Session));
                    opened.Session = held.Session;
                }
                catch (VendorException refused) when (vendor.Read(refused.Error) == VendorTrouble.Other)
                {
                    logger.LogWarning("{Vendor} did not take a session up again, and a new one is told the conversation: {Reason}", vendor.Name, refused.Message);
                    isNew = true;
                }
            }

            if (isNew)
            {
                var made = await AskOpenAsync(null);
                opened.Session = made.SessionId ?? throw new VendorException(0, "It opened no session.");
                standing.Opened(made);
            }
        }
        catch
        {
            door.Close(opened.Address);
            throw;
        }

        opened.Run = process.Run;
        _open[key] = opened;
        sessions.Keep(turn.Plugin, turn.ConversationId, new OutsideSession(vendor.Id, opened.Session, last));
        return (opened, isNew);

        Task<SessionOpened> AskOpenAsync(string? session) => process.OpenAsync(new SessionWish(session, folder, instructions, opened.Address, standing.Options), cancellationToken);
    }

    // What a session is opened with. Another one opens it anew.
    private static string SetupOf(AgentTurn turn)
    {
        var all = new StringBuilder(turn.SystemPrompt);
        foreach (var tool in turn.Tools)
            all.Append('\n').Append(tool.Name).Append('\n').Append(tool.Description).Append('\n').Append(tool.ParametersSchema.GetRawText());
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(all.ToString())));
    }

    // ---- what it is told --------------------------------------------------------------------------

    private async Task<IReadOnlyList<PromptPart>> FirstMessageAsync(AgentTurn turn, Opened opened, bool isNew, CancellationToken cancellationToken)
    {
        var before = new StringBuilder();
        if (isNew && await PastAsync(turn, cancellationToken) is { } past)
            before.Append(past).Append("\n\n");
        // What is known of the person was told as the session began, and has changed since.
        if (!isNew && opened.Preamble != turn.Preamble && !string.IsNullOrWhiteSpace(turn.Preamble))
            before.Append(turn.Preamble).Append("\n\n");
        opened.Preamble = turn.Preamble;

        var said = turn.Resume is not null && !isNew ? "You were cut off while you worked on this. Go on from where you were, and do nothing twice."
            : turn.Continuation ? "Go on from where you were."
            : SpeakerAttribution.Compose(turn.Speaker, turn.UserPrompt);
        var message = AttachmentMessage.User(before + ModelContextProjection.WithReminder(said, turn.Reminder), turn.Attachments);
        return
        [
            new PromptPart("text", message.Content),
            .. (message.Images ?? []).Select(i => PromptPart.Of(PictureScale.Shrink(i, vendor.Picture))),
        ];
    }

    // The conversation so far, for a session that was not there for it: what was said, without what the tools answered.
    private async Task<string?> PastAsync(AgentTurn turn, CancellationToken cancellationToken)
    {
        var said = (await store.GetModelContextAsync(turn.Plugin, turn.ConversationId, turn.Speaker is not null, cancellationToken))
            .Where(m => m.Role is LlmRole.User or LlmRole.Assistant && m.ToolCalls is null && !m.FromTool && m.Content.Length > 0)
            .Select(m => $"{(m.Role == LlmRole.User ? "The person" : "You")}: {m.Content}").ToList();
        if (said.Count == 0)
            return null;
        var all = string.Join("\n\n", said);
        if (all.Length > MostPast)
            all = "[...]" + all[^MostPast..];
        return $"What was said in this conversation before, the oldest first:\n<conversation>\n{Enclosed.In("conversation", all)}\n</conversation>";
    }
}
