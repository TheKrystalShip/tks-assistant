using System.Text;
using System.Text.Json;
using System.Threading.Channels;

using Microsoft.Extensions.Logging;

using TheKrystalShip.Harness.Outside.Vendors;
using TheKrystalShip.Hosting;
using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Llm.Hooks;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Outside;

/// <summary>
/// One turn on its way through the vendor: what it writes is told as it comes, and every call it makes comes in by the door and is run
/// here, one after another, as a call of the turn.
/// </summary>
/// <param name="beside">Gives the vendor a message while it works, for a picture its model would not see in a result.</param>
/// <remarks>
/// A call is told by the door and never by the vendor's own messages, so it reads the same for every vendor. Its messages are only counted: a call that
/// ended well and never came by the door was made with a tool of its own, and the turn is ended for it.
/// </remarks>
internal sealed class OutsideTurn(
    AgentTurn turn, IVendor vendor, TurnRecorder recorder, CallRunner runner, TurnResults results, HookRunner hooks, LlmAgentOptions options, int firstCall,
    ChannelWriter<AgentEvent> told, Func<IReadOnlyList<PromptPart>, Task> beside, TimeProvider clock, ILogger logger, CancellationToken stopped)
{
    private readonly SemaphoreSlim _oneAtATime = new(1, 1);
    private readonly Lock _gate = new();
    private readonly List<(string Id, StringBuilder Text)> _messages = [];
    private readonly HashSet<string> _endedWell = new(StringComparer.Ordinal);
    private TaskCompletionSource<RestUpdate> _rest = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly StringBuilder _thought = new();
    private int _came;
    private long _heard;
    private int _rounds;
    private bool _thinks;
    private int _unanswered;
    private int _part;
    private readonly Dictionary<string, string> _named = new(StringComparer.Ordinal);
    private TaskCompletionSource _answered = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>What it has written, a paragraph for each of its messages.</summary>
    public string Text
    {
        get
        {
            lock (_gate)
                return string.Join("\n\n", _messages.Select(m => m.Text.ToString().Trim()).Where(t => t.Length > 0));
        }
    }

    /// <summary>How full its window is, as it last said.</summary>
    public LlmUsage? Usage { get; private set; }

    /// <summary>How many calls the turn made.</summary>
    public int Rounds => Volatile.Read(ref _rounds);

    /// <summary>Why the turn is over though the vendor would go on; null while it is not.</summary>
    public TurnOver? Over { get; private set; }

    /// <summary>Completes when the vendor comes to rest, or when the turn is over without it.</summary>
    public Task<RestUpdate> RestAsync() => _rest.Task;

    /// <summary>Goes up with everything it says and every call it makes; negative while a call runs, which is waited for.</summary>
    public long Heard => _oneAtATime.CurrentCount == 0 ? -1 : Interlocked.Read(ref _heard);

    /// <summary>A further message goes to it: it comes to rest once more.</summary>
    public void GoesOn() => _rest = new TaskCompletionSource<RestUpdate>(TaskCreationOptions.RunContinuationsAsynchronously);

    // ---- version 1: a turn is over once every message of it is answered --------------------------------

    /// <summary>A message goes to it. One that comes while it works is taken into the turn that runs, and answers the one before.</summary>
    public void Asked()
    {
        lock (_gate)
        {
            if (_unanswered++ == 0)
                _answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    /// <summary>A message is answered.</summary>
    public void Answered(string? stopReason, VendorError? error)
    {
        lock (_gate)
        {
            if (--_unanswered > 0 && error is null)
                return;
        }

        _answered.TrySetResult();
        _rest.TrySetResult(new RestUpdate("idle", stopReason, error));
    }

    /// <summary>Completes when nothing it was sent is unanswered.</summary>
    public Task AnsweredAsync()
    {
        lock (_gate)
            return _unanswered <= 0 ? Task.CompletedTask : _answered.Task;
    }

    // ---- what the vendor tells --------------------------------------------------------------------

    /// <summary>Takes an update of the session; null when the program has ended.</summary>
    public void Take(AcpMessage? message)
    {
        if (message is null)
        {
            _rest.TrySetException(new VendorGoneException("Its program ended."));
            return;
        }

        Interlocked.Increment(ref _heard);
        switch (message.Params(VendorJson.Default.AcpCallUpdateHead).Update?.SessionUpdate)
        {
            case "agent_message_chunk" when message.Params(VendorJson.Default.AcpCallUpdateOfChunkUpdate).Update is { Content.Text: { Length: > 0 } text } chunk:
                Write(chunk.MessageId ?? "part " + _part, text);
                break;
            case "agent_message":
                var whole = message.Params(VendorJson.Default.AcpCallUpdateOfWholeUpdate).Update;
                Replace(whole.MessageId ?? "", string.Concat((whole.Content ?? []).Select(p => p.Text)));
                break;
            case "agent_thought_chunk" when message.Params(VendorJson.Default.AcpCallUpdateOfChunkUpdate).Update is { Content.Text: { Length: > 0 } thought }:
                lock (_gate)
                    _thought.Append(thought);
                told.TryWrite(AgentEvent.Thinking(thought));
                break;
            case "tool_call" or "tool_call_update":
                // Version 1 names no message, so what it writes after a call begins a paragraph of its own.
                _part++;
                var of = message.Params(VendorJson.Default.AcpCallUpdateOfCallUpdate).Update;
                if (of.ToolCallId is not { } call)
                    break;
                // Its name may stand in the first message of it alone.
                if ((of.Name ?? of.Title) is { } name)
                    _named[call] = name;
                if (of.Status == "completed" && !vendor.Harmless.Contains(_named.GetValueOrDefault(call) ?? ""))
                    Ended(call, _named.GetValueOrDefault(call));
                break;
            case "usage_update":
                var window = message.Params(VendorJson.Default.AcpCallUpdateOfWindowUpdate).Update;
                if (window.Size > 0)
                    Usage = new LlmUsage(window.Used, 0, window.Size);
                break;
            case "compaction_update":
                told.TryWrite(AgentEvent.Compacting(CompactionStage.Summarizing));
                break;
            case "state_update" when message.Params(VendorJson.Default.AcpCallUpdateOfRestUpdate).Update is { } state:
                if (state.State == "running")
                    _thinks = true;
                else if (state.State == "idle" && _thinks)
                {
                    _thinks = false;
                    _rest.TrySetResult(state);
                }

                break;
        }
    }

    private void Write(string id, string text)
    {
        lock (_gate)
        {
            if (_messages.Count == 0 || _messages[^1].Id != id)
            {
                if (_messages.Exists(m => m.Text.Length > 0))
                    told.TryWrite(AgentEvent.Token("\n\n"));
                _messages.Add((id, new StringBuilder()));
            }

            _messages[^1].Text.Append(text);
            told.TryWrite(AgentEvent.Token(text));
        }
    }

    // A message told whole is most often the one that came in pieces. Another text stands in its place, and what was shown is taken back.
    private void Replace(string id, string text)
    {
        lock (_gate)
        {
            var at = _messages.FindIndex(m => m.Id == id);
            if (at < 0)
            {
                if (text.Length > 0)
                    Write(id, text);
                return;
            }

            if (_messages[at].Text.ToString().Trim() == text.Trim())
                return;
            _messages[at] = (id, new StringBuilder(text));
            told.TryWrite(AgentEvent.TextReset());
            told.TryWrite(AgentEvent.Token(Text));
        }
    }

    private void Ended(string call, string? title)
    {
        lock (_gate)
        {
            if (!_endedWell.Add(call) || _endedWell.Count <= _came)
                return;
        }

        logger.LogError("{Vendor} used a tool of its own ({Tool}), and the turn was ended for it", vendor.Name, title);
        End(new TurnOver(TurnOutcome.Error, $"{vendor.Name} used a tool that is not the assistant's, so it was stopped."));
    }

    /// <summary>Hands what it thought to the record, which is written by one at a time.</summary>
    public void KeepThoughts()
    {
        lock (_gate)
        {
            recorder.Thinking.Append(_thought);
            _thought.Clear();
        }
    }

    private void End(TurnOver over)
    {
        lock (_gate)
            Over ??= over;
        _rest.TrySetResult(new RestUpdate("idle", null, null));
    }

    // ---- what comes in by the door ----------------------------------------------------------------

    /// <summary>Runs a call: guarded, told and recorded as one of the language model's is.</summary>
    public async Task<DoorAnswer> CallAsync(string tool, JsonElement arguments, CancellationToken cancellationToken)
    {
        lock (_gate)
            _came++;
        using var either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stopped);
        var token = either.Token;
        // In the order they came: two hands on one screen would undo each other.
        await _oneAtATime.WaitAsync(token);
        try
        {
            if (Over is not null)
                return new DoorAnswer(["The turn is over. Do nothing more."], [], true);
            var round = _rounds++;
            var prepared = ToolCallRepair.Prepare(new LlmToolCall(new Tool(tool), arguments, "tc_" + (firstCall + round)), turn.Tools, turn.Bridge);
            if (turn.Steps is { } most && round >= most)
                prepared = prepared with { Refusal = $"Error: this was not run. The turn has used all of its {most} steps. Answer now with what you have." };
            KeepThoughts();
            await recorder.StepAsync([prepared.Call]);
            if (runner.HoldOf(prepared) is { } hold)
                await hold.WaitAsync(token);
            told.TryWrite(CallRunner.Started(prepared));
            ToolExecution ran;
            try
            {
                ran = await runner.RunAsync(prepared, round, token);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "{Tool} failed", tool);
                ran = new ToolExecution("Error: the tool failed.", 0, IsError: true);
            }

            results.Hold(prepared.Call.Id!, prepared.Call.Name.Name, ran.Output);
            var (read, limit) = runner.Shown(prepared, ran, options.MaxToolOutputChars);
            read = await runner.NotedAsync(prepared, ran, read, token);
            await recorder.ResultAsync(CallRunner.Recorded(prepared, ran, read, limit, round));
            told.TryWrite(CallRunner.Ended(prepared, ran));

            if (hooks.Fault is { } broken)
                End(new TurnOver(TurnOutcome.Interrupted, HookText.Broken(broken)) { Hook = broken });
            else if (ran.Interrupts)
                End(new TurnOver(TurnOutcome.Interrupted, "A tool did not answer, so the turn was interrupted."));
            else if (ran.EndsTurn || ran.Terminate)
                End(new TurnOver(TurnOutcome.Ok, null));

            // What the person said meanwhile stands right after the result, as for the language model.
            var texts = new List<string> { read };
            if (Over is null)
                texts.AddRange((await SaidMeanwhileAsync(closing: false, token)).Select(SteerMarker.Wrap));
            var pictures = (ran.Images ?? []).Select(i => PictureScale.Shrink(i, vendor.Picture)).ToList();
            if (vendor.SeesResults || pictures.Count == 0 || Over is not null)
                return new DoorAnswer(texts, pictures, ran.IsError);
            // It has to be there when the result is, to be read with it.
            await beside([new PromptPart("text", $"What {tool} shows:"), .. pictures.Select(PromptPart.Of)]);
            texts.Add("The picture stands after this result.");
            return new DoorAnswer(texts, [], ran.IsError);
        }
        finally
        {
            Interlocked.Increment(ref _heard);
            _oneAtATime.Release();
        }
    }

    /// <summary>Completes once no call runs any more, so that the turn's end is the last thing written of it. A call that will not end is not waited for.</summary>
    public async Task SettleAsync()
    {
        if (await _oneAtATime.WaitAsync(TimeSpan.FromSeconds(2)))
            _oneAtATime.Release();
    }

    /// <summary>Takes what the person sent while it worked. With <paramref name="closing"/> and nothing there, the turn takes no more.</summary>
    public async Task<IReadOnlyList<string>> SaidMeanwhileAsync(bool closing, CancellationToken cancellationToken)
    {
        if (turn.Steers is not { } source)
            return [];
        var taken = await source(closing, cancellationToken);
        foreach (var input in taken)
        {
            await recorder.SteerAsync(new TurnSteer(input.Text, input.MessageId, clock.GetUtcNow(), recorder.Calls.Count, closing ? Text.Length : null));
            told.TryWrite(AgentEvent.Steered(input));
        }

        return [.. taken.Select(i => i.Text)];
    }
}

/// <summary>A turn that ended without the vendor's own end.</summary>
/// <param name="Why">What the person is told; null when what was written, or a question to them, is the answer.</param>
internal sealed record TurnOver(TurnOutcome Outcome, string? Why)
{
    public HookFault? Hook { get; init; }
}
