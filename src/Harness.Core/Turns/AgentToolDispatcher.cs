using System.Text.Json;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Agent.Replies;
using TheKrystalShip.Harness.Events;
using TheKrystalShip.Harness.Monitors;
using TheKrystalShip.Harness.Person;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Harness.Tools;
using TheKrystalShip.Llm.Files;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Turns;

/// <summary>
/// Runs a turn's tool calls: the harness's own tools in this process, an MCP agent's tools on its server as the
/// person, and every other tool by announcing the call on the turn's stream to the in-process host that owns it.
/// </summary>
/// <remarks>
/// <para>
/// A call to an agent's tool the harness runs itself (<see cref="IAgentTools"/>) is made as the person, and what
/// the call asks while it runs goes through the turn: its progress restarts the call's idle clock, its permission
/// asks go through the permission engine, and its question ends the turn as <c>question</c> does.
/// A call to any other tool is a <c>tool.called</c> frame; the host that owns the tool runs it and answers.
/// </para>
/// <para>
/// Either way the wait is idle-based: it ends when the call has had neither an answer nor a progress report
/// for the tool's timeout (the profile's <c>timeoutSeconds</c> for the tool, or the harness default), and
/// the model is then given an error result. An answer that arrives late finds the call closed.
/// </para>
/// <para>
/// On a profile whose <c>toolTimeout</c> is <c>interrupt</c>, a timed-out call is returned as an interrupting output
/// (<see cref="ToolOutput.Interrupts"/>), which ends the turn as interrupted instead of going on with the model.
/// </para>
/// <para>
/// A cancelled turn abandons its waiting calls by throwing, as a dispatcher does for a cancellation.
/// </para>
/// <para>
/// It runs the file tools too (<see cref="IFileToolHost"/>), each call as a call of the turn, over the conversation's
/// results the loop hands it, the harness's own mounts and the agent's mount (<see cref="FileSpace"/>): a change asks the
/// person through the permission engine and is kept with its undo, as an agent's reversible call is.
/// </para>
/// </remarks>
internal sealed class AgentToolDispatcher(
    HarnessTurn turn, BaseToolHost baseTools, TimeSpan defaultTimeout, TurnManager turns, IAgentTools? agents,
    string timeZone, ToolResume? resume = null, EventBook? events = null, EventScope? eventScope = null, FileSpace? files = null,
    MemoryReads? memoryReads = null, MonitorBook? monitors = null, MonitorScope? monitorScope = null)
    : IToolDispatcher, IFileToolHost
{
    public async Task<ToolOutput> ExecuteAsync(LlmToolCall call, CancellationToken cancellationToken = default)
    {
        if (baseTools.RefusalFor(call.Name) is { } refusal)
            return ToolOutput.Failure(refusal) with { Refused = true };

        // A skill's tool called before its skill, the harness's own as well as the agent's: the harness knows which skill the
        // call needs, so it loads it. A reading runs at once; a change waits for a call made with the steps read.
        if (baseTools.SkillsBefore(call.Name) is { Count: > 0 } skills)
        {
            if (OnlyReads(call.Name.Name))
            {
                baseTools.BringIn(call.Name);
                var read = await RunCallAsync(call, cancellationToken);
                return read with { Skill = baseTools.LoadFor(skills) };
            }

            if (await AnswerBeforeAskAsync(call, cancellationToken) is not { } answered)
                return baseTools.HeldBack(call.Name, skills);
            if (!answered.IsError)
                baseTools.BringIn(call.Name);
            return answered;
        }

        return await RunCallAsync(call, cancellationToken);
    }

    // Whether a call of the tool only reads, and asks the person nothing: the agent's own, or one of the harness's.
    private bool OnlyReads(string tool) =>
        !AsksFirst(tool)
        && (Reads(tool) || HarnessSkills.DeferredBaseTools(turn.Profile.Profile).Any(t => t.Name == tool && t.Kind == ToolClasses.Read));

    private async Task<ToolOutput> RunCallAsync(LlmToolCall call, CancellationToken cancellationToken)
    {
        if (BaseToolHost.Handles(call.Name))
        {
            // Once the conversation has read a memory entry whole, or a photo or document of the person's, what it held may be
            // in a query or an address: the person sees each one before it leaves.
            if (memoryReads is not null && call.Name.Name is BaseTools.WebSearch or BaseTools.WebFetch
                && await memoryReads.ReadAsync(cancellationToken) is var read and not PrivateRead.None
                && WebAsk(call, read) is { } ask)
                return await RunAskingFirstAsync(call, ask, cancellationToken);

            var output = await baseTools.ExecuteAsync(call, cancellationToken);
            memoryReads?.Note(call, output);
            return output;
        }
        if (EventTools.Handles(call.Name))
            return events is null || eventScope is null
                ? ToolOutput.Failure("This assistant follows no events.")
                : await RunEventToolAsync(call, events, eventScope, cancellationToken);
        if (MonitorTool.Handles(call.Name))
            return monitors is null || monitorScope is null
                ? ToolOutput.Failure("This assistant keeps no monitors.")
                : await RunMonitorAsync(call, monitors, monitorScope, cancellationToken);

        var timeout = turn.Profile.TimeoutSecondsOf(call.Name.Name) is { } seconds
            ? TimeSpan.FromSeconds(seconds)
            : defaultTimeout;
        var delivers = resume is not null && call.Id == resume.CallId ? resume : null;
        var callId = call.Id ?? Guid.NewGuid().ToString("N");
        var serves = agents is not null && agents.Serves(turn.Plugin);
        var pending = turn.OpenCall(callId, call.Name.Name, call.Arguments, timeout, delivers, announce: !serves);
        var interrupts = turn.Profile.Profile.ToolTimeout == ToolTimeouts.Interrupt;

        // The call runs beside the wait, which is the one place a timeout or a cancelled turn ends it.
        using var running = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            if (serves)
                _ = RunAsync(agents!, pending, delivers, running.Token);

            var output = await WaitAsync(pending, cancellationToken, interrupts);
            return delivers is null ? output : Delivered(call, delivers, output);
        }
        catch
        {
            turn.Abandon(pending);
            throw;
        }
        finally
        {
            await running.CancelAsync();
        }
    }

    public async Task<ToolOutput> ExecuteAsync(LlmToolCall call, IFileMount results, CancellationToken cancellationToken)
    {
        var callId = call.Id ?? Guid.NewGuid().ToString("N");
        var timeout = turn.Profile.TimeoutSecondsOf(call.Name.Name) is { } seconds ? TimeSpan.FromSeconds(seconds) : defaultTimeout;
        var pending = turn.OpenCall(callId, call.Name.Name, call.Arguments, timeout, null, announce: false);
        using var running = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            _ = RunFilesAsync(call, pending, results, running.Token);
            var output = await WaitAsync(pending, cancellationToken, interrupts: false);

            // The loop answers the file tools beside the turn's measuring dispatcher, so what they report is noted here.
            MeasuredValues.Note(output.Summary);
            if (output.Images is { Count: > 0 })
                MeasuredValues.NotePictures();
            memoryReads?.Note(call, output);
            if (call.Name.Name is FileTools.Write or FileTools.Edit)
                MeasuredValues.NoteChange(made: !output.IsError);
            return output;
        }
        catch
        {
            turn.Abandon(pending);
            throw;
        }
        finally
        {
            await running.CancelAsync();
        }
    }

    // A file tool runs over every mount of the conversation, the agent's reached as the person within this call.
    private async Task RunFilesAsync(LlmToolCall call, ToolCall pending, IFileMount results, CancellationToken cancellationToken)
    {
        var started = Environment.TickCount64;
        ToolResultPost post;
        try
        {
            List<IFileMount> mounts = [.. files?.Harness() ?? [], results];
            AgentFilesMount? agentMount = null;
            if (turn.Profile.Profile.Mount is { } mount)
            {
                agentMount = new AgentFilesMount(mount, agents, (tool, arguments, ct) => HostStorageAsync(pending, tool, arguments, ct), new AgentCall
                {
                    Agent = turn.Plugin,
                    Subject = turn.Request.Person.Subject,
                    Tool = pending.Tool,
                    Arguments = pending.Arguments,
                    ConversationId = turn.Request.ConversationId,
                    TurnId = turn.Id,
                    CallId = pending.Id,
                    Attended = turn.Attended,
                    TimeZone = timeZone,
                    TurnStartedAt = turn.BeganAt,
                }, new CallSession(turn, pending, turns));
                mounts.Add(agentMount);
            }

            var output = await FileTools.ExecuteAsync(call, mounts, cancellationToken);
            pending.Pictures = output.Images;
            post = new ToolResultPost
            {
                Text = output.Summary,
                IsError = output.IsError,
                Outcome = output.Outcome,
                Terminate = agentMount?.Suspended == true,
                DurationMs = Environment.TickCount64 - started,
                Pending = output.Pending is { } change && !output.IsError ? ConfirmationOf(change) : null,
            };
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            post = new ToolResultPost
            {
                Text = $"Error: the {pending.Tool} tool could not be run: {ex.Message}",
                IsError = true,
                DurationMs = Environment.TickCount64 - started,
            };
        }

        turn.Answer(pending.Id, post);
    }

    private int _storageCalls;

    // One hidden storage call on the in-process host that serves the agent: a call of its own, announced as tool.called
    // and answered as the host answers its tools, under the file tool's timeout. Its text is the storage answer's JSON, or
    // the host's refusal.
    private async Task<AgentCallResult> HostStorageAsync(ToolCall parent, string tool, JsonElement arguments, CancellationToken cancellationToken)
    {
        var id = $"{parent.Id}-{tool}-{Interlocked.Increment(ref _storageCalls)}";
        var storage = turn.OpenCall(id, tool, arguments, parent.Timeout);
        try
        {
            var output = await WaitAsync(storage, cancellationToken, interrupts: false);
            var text = output.IsError ? ToolHeadline.WithoutFailed(output.Summary) : output.Summary;
            return new AgentCallResult { Text = text, IsError = output.IsError };
        }
        catch
        {
            turn.Abandon(storage);
            throw;
        }
    }

    private static Agent.Contracts.PendingConfirmation ConfirmationOf(Llm.Models.PendingConfirmation change) => new()
    {
        Handle = change.Handle,
        Kind = ConfirmationKinds.Change,
        Verb = change.Verb,
        Subject = change.Subject,
        Target = change.Target,
        Summary = change.Summary,
        Edits = change.Edits?.Select(e => new Agent.Contracts.ChangeEdit { Path = e.Path, Before = e.Before, After = e.After, StartLine = e.StartLine }).ToList(),
        Payload = change.Payload,
        ExpiresAt = DateTimeOffset.MaxValue,
    };

    // The ask a web tool puts once the conversation has read something of the person's own: the query or the address it
    // sends. After a photo or a document it is put every time, whatever the rules say. Null for any other tool, and for a
    // call with nothing to send, which the tool refuses itself.
    private static PermissionAskPost? WebAsk(LlmToolCall call, PrivateRead read)
    {
        var why = read == PrivateRead.Files
            ? "This conversation has read your photos or documents, so what it sends to the web is shown to you first."
            : "This conversation has read from your memory, so what it sends to the web is shown to you first.";
        var everyTime = read == PrivateRead.Files;
        switch (call.Name.Name)
        {
            case BaseTools.WebSearch when call.GetString("query")?.Trim() is { Length: > 0 } query:
                return new PermissionAskPost
                {
                    Permission = BaseTools.WebSearch, Patterns = [query], EveryTime = everyTime, Title = $"Search the web for \"{query}\"", Summary = why,
                };
            case BaseTools.WebFetch when call.GetString("url")?.Trim() is { Length: > 0 } url:
                return new PermissionAskPost { Permission = BaseTools.WebFetch, Patterns = [url], EveryTime = everyTime, Title = $"Open {url}", Summary = why };
            default:
                return null;
        }
    }

    // A base tool run as a call of the turn once its ask is allowed, the way an event tool's subscription asks first.
    private async Task<ToolOutput> RunAskingFirstAsync(LlmToolCall call, PermissionAskPost ask, CancellationToken cancellationToken)
    {
        var callId = call.Id ?? Guid.NewGuid().ToString("N");
        var pending = turn.OpenCall(callId, call.Name.Name, call.Arguments, defaultTimeout, null, announce: false);
        using var running = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            _ = RunAsync(pending, async session =>
            {
                if (await session.AskAsync(ask, running.Token) == PermissionReplies.Reject)
                    return new ToolResultPost { Text = "The person did not allow it, so nothing was sent.", IsError = true };
                var output = await baseTools.ExecuteAsync(call, running.Token);
                return new ToolResultPost { Text = output.Summary, IsError = output.IsError, Outcome = output.Outcome };
            }, running.Token);
            return await WaitAsync(pending, cancellationToken, interrupts: false);
        }
        catch
        {
            turn.Abandon(pending);
            throw;
        }
        finally
        {
            await running.CancelAsync();
        }
    }

    // An event tool is run by the harness itself, as a call of the turn: it asks the person through the permission engine.
    private async Task<ToolOutput> RunEventToolAsync(LlmToolCall call, EventBook events, EventScope scope, CancellationToken cancellationToken)
    {
        var callId = call.Id ?? Guid.NewGuid().ToString("N");
        var pending = turn.OpenCall(callId, call.Name.Name, call.Arguments, defaultTimeout, null, announce: false);
        using var running = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            _ = RunAsync(pending, session => events.RunAsync(call, scope, session, running.Token), running.Token);
            return await WaitAsync(pending, cancellationToken, interrupts: false);
        }
        catch
        {
            turn.Abandon(pending);
            throw;
        }
        finally
        {
            await running.CancelAsync();
        }
    }

    // monitor is run by the harness itself, as a call of the turn: its first look at a tool is a call of that tool as the
    // person, which asks nobody anything, and making the monitor asks the person through the permission engine.
    private async Task<ToolOutput> RunMonitorAsync(LlmToolCall call, MonitorBook monitors, MonitorScope scope, CancellationToken cancellationToken)
    {
        var callId = call.Id ?? Guid.NewGuid().ToString("N");
        var pending = turn.OpenCall(callId, call.Name.Name, call.Arguments, defaultTimeout, null, announce: false);
        using var running = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            _ = RunAsync(pending, session => monitors.RunAsync(call, scope, session, (tool, arguments, ct) => LookAsync(pending, tool, arguments, ct), running.Token), running.Token);
            var output = await WaitAsync(pending, cancellationToken, interrupts: false);
            // Making or stopping a monitor is a change of the turn's: a reply that claims one after it failed is caught.
            MeasuredValues.NoteChange(made: !output.IsError);
            return output;
        }
        catch
        {
            turn.Abandon(pending);
            throw;
        }
        finally
        {
            await running.CancelAsync();
        }
    }

    private int _looks;

    // One call of a read tool for a monitor's first look, as the person: on the agent's server, refusing any ask, or on
    // the in-process host that owns the tool, announced as a call of its own.
    private async Task<MonitorRead> LookAsync(ToolCall parent, string tool, JsonElement arguments, CancellationToken cancellationToken)
    {
        var timeout = turn.Profile.TimeoutSecondsOf(tool) is { } seconds ? TimeSpan.FromSeconds(seconds) : defaultTimeout;
        if (agents is not null && agents.Serves(turn.Plugin))
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(timeout);
            try
            {
                var result = await agents.CallAsync(
                    new AgentCall
                    {
                        Agent = turn.Plugin,
                        Subject = turn.Request.Person.Subject,
                        Tool = tool,
                        Arguments = arguments,
                        ConversationId = turn.Request.ConversationId,
                        TurnId = turn.Id,
                        CallId = $"{parent.Id}-look-{Interlocked.Increment(ref _looks)}",
                        Attended = false,
                        TimeZone = timeZone,
                        TurnStartedAt = turn.BeganAt,
                    },
                    new RefusingSession(),
                    limit.Token);
                return new MonitorRead(result.Text, result.IsError || result.Suspended);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return new MonitorRead($"{tool} did not answer within {(int)timeout.TotalSeconds} seconds.", true);
            }
        }

        var id = $"{parent.Id}-look-{Interlocked.Increment(ref _looks)}";
        var look = turn.OpenCall(id, tool, arguments, timeout);
        try
        {
            var output = await WaitAsync(look, cancellationToken, interrupts: false);
            var text = output.IsError ? ToolHeadline.WithoutFailed(output.Summary) : output.Summary;
            return new MonitorRead(text, output.IsError);
        }
        catch
        {
            turn.Abandon(look);
            throw;
        }
    }

    // A call nobody is asked about: a monitor's look, and a first call of a tool that asks. A permission it wants is refused.
    private sealed class RefusingSession : IAgentCallSession
    {
        /// <summary>Whether the call got as far as asking.</summary>
        public bool Asked { get; private set; }

        public void Progress(string text)
        {
        }

        public Task<string> AskAsync(PermissionAskPost ask, CancellationToken cancellationToken)
        {
            Asked = true;
            return Task.FromResult(PermissionReplies.Reject);
        }
    }

    // What the agent itself answers to the first call of a deferred tool before it would ask the person: that they may not
    // do it, or that the call cannot be, which no skill's steps change. Only a tool the agent's rules ask about is tried, and
    // the ask is refused: a call runs again from its start with the person's answer, so what precedes its ask changes nothing.
    // Null when the call got as far as asking for a permission or putting a question, and the skill is named. A tool that
    // answered with an error is not brought in: the next call of it is again the first.
    private async Task<ToolOutput?> AnswerBeforeAskAsync(LlmToolCall call, CancellationToken cancellationToken)
    {
        if (agents is null || !agents.Serves(turn.Plugin) || !AsksFirst(call.Name.Name))
            return null;

        var session = new RefusingSession();
        var timeout = turn.Profile.TimeoutSecondsOf(call.Name.Name) is { } seconds ? TimeSpan.FromSeconds(seconds) : defaultTimeout;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        var callId = call.Id ?? Guid.NewGuid().ToString("N");
        AgentCallResult result;
        try
        {
            result = await agents.CallAsync(
                new AgentCall
                {
                    Agent = turn.Plugin,
                    Subject = turn.Request.Person.Subject,
                    Tool = call.Name.Name,
                    Arguments = call.Arguments,
                    ConversationId = turn.Request.ConversationId,
                    TurnId = turn.Id,
                    CallId = $"{callId}-first",
                    Attended = turn.Attended,
                    TimeZone = timeZone,
                    TurnStartedAt = turn.BeganAt,
                },
                session, limit.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        if (session.Asked || result.Question is not null)
            return null;
        var pending = turn.OpenCall(callId, call.Name.Name, call.Arguments, timeout, null, announce: false);
        _ = RunAsync(pending, _ => Task.FromResult(result), cancellationToken);
        return await WaitAsync(pending, cancellationToken, interrupts: false);
    }

    // Whether the agent's own rules ask the person about the tool: its declaration says a call asks before it acts.
    private bool AsksFirst(string tool) =>
        turn.Profile.Profile.Permissions?.Any(r => r.Permission == tool && r.Action == PermissionActions.Ask) == true;

    // Runs the call on the agent's server and answers it, as a host that owns the tool posts its result.
    private Task RunAsync(IAgentTools agents, ToolCall pending, ToolResume? delivers, CancellationToken cancellationToken) =>
        RunAsync(
            pending,
            session => agents.CallAsync(
                new AgentCall
                {
                    Agent = turn.Plugin,
                    Subject = turn.Request.Person.Subject,
                    Tool = pending.Tool,
                    Arguments = pending.Arguments,
                    ConversationId = turn.Request.ConversationId,
                    TurnId = turn.Id,
                    CallId = pending.Id,
                    Attended = turn.Attended,
                    TimeZone = timeZone,
                    TurnStartedAt = turn.BeganAt,
                    Resume = delivers is null ? null : new AgentResume(delivers.Payload, delivers.Answers),
                },
                session,
                cancellationToken),
            cancellationToken);

    private Task RunAsync(ToolCall pending, Func<IAgentCallSession, Task<AgentCallResult>> run, CancellationToken cancellationToken) =>
        RunAsync(pending, async (IAgentCallSession session) =>
        {
            var result = await WithKnowledgeAsync(await run(session), cancellationToken);
            if (result.Unanswered && !Reads(pending.Tool))
                result = result with { Text = $"{result.Text.TrimEnd()}\n{ToolHeadline.MayHaveRun}" };
            pending.Pictures = result.Images;
            return PostOf(result, 0);
        }, cancellationToken);

    // A result that names a subject of the agent's reference notes is followed by them: the agent knows which subject a
    // call is about (the game a server runs), and the harness keeps the notes.
    private async Task<AgentCallResult> WithKnowledgeAsync(AgentCallResult result, CancellationToken cancellationToken)
    {
        if (result.Knowledge is not { } reference || result.IsError)
            return result;

        var notes = await baseTools.KnowledgeNotesAsync(reference.Subject, reference.About, cancellationToken);
        var text = notes.Shown == 0 && reference.Missing is { Length: > 0 } missing ? missing : notes.Text;
        if (notes.Shown > 0)
        {
            foreach (var (placeholder, value) in reference.Replace ?? new Dictionary<string, string>())
                text = text.Replace(placeholder, value, StringComparison.Ordinal);
        }

        return result with
        {
            Text = result.Text.Length == 0 ? text : result.Text.TrimEnd('\n') + "\n\n" + text,
            Outcome = result.Outcome ?? (notes.Shown > 0 ? Knowledge.KnowledgeReader.Counted(notes.Shown) : null),
        };
    }

    private async Task RunAsync(ToolCall pending, Func<IAgentCallSession, Task<ToolResultPost>> run, CancellationToken cancellationToken)
    {
        var started = Environment.TickCount64;
        ToolResultPost post;
        try
        {
            post = await run(new CallSession(turn, pending, turns)) with { DurationMs = Environment.TickCount64 - started };
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            post = new ToolResultPost
            {
                Text = $"Error: the {pending.Tool} tool could not be run: {ex.Message}",
                IsError = true,
                DurationMs = Environment.TickCount64 - started,
            };
        }

        turn.Answer(pending.Id, post);
    }

    private static ToolResultPost PostOf(AgentCallResult result, long durationMs) => new()
    {
        Text = result.Suspended
            ? $"Error: {result.Text}"
            : result.Text,
        IsError = result.IsError || result.Suspended,
        Refused = result.Refused,
        Card = result.Card,
        Outcome = result.Outcome,
        Terminate = result.Terminate || result.Suspended,
        DurationMs = durationMs,
        Ask = result.IsError || result.Suspended ? null : result.Question,
        Pending = result.Change is { } change && !result.IsError ? ConfirmationOf(change) : null,
    };

    private static Agent.Contracts.PendingConfirmation ConfirmationOf(AgentChange change) => new()
    {
        Handle = "chg_" + Guid.NewGuid().ToString("N"),
        Kind = ConfirmationKinds.Change,
        Verb = change.Verb,
        Subject = change.Subject,
        Target = change.Target ?? change.Subject,
        Summary = change.Summary,
        Edits = change.Edits,
        Payload = change.Undo,
        ExpiresAt = DateTimeOffset.MaxValue,
    };

    // What the model reads of a call that delivered the person's answers: the answers, then what the tool
    // returned. A tool that asks again keeps its new question as the result.
    private static ToolOutput Delivered(LlmToolCall call, ToolResume resume, ToolOutput output)
    {
        if (output.Question is { Asks: true } asked)
            return output with { Question = asked with { Answers = true } };

        return output with
        {
            Summary = ToolQuestion.AnsweredText(call.Name.Name, AnswerText.Of("", resume.Answers), output.Summary),
            Question = new ToolQuestion(Answers: true),
        };
    }

    // Whether a call of the tool changes nothing, so one that gave no answer left nothing to check.
    private bool Reads(string tool) =>
        FileTools.Handles(tool) ? tool is not (FileTools.Write or FileTools.Edit)
        : turn.Profile.Profile.Tools.FirstOrDefault(t => t.Name == tool) is { } own ? own.Class is ToolClasses.Read or ToolClasses.Search or ToolClasses.Fetch
        : tool is BaseTools.WebSearch or BaseTools.WebFetch;

    private async Task<ToolOutput> WaitAsync(ToolCall pending, CancellationToken cancellationToken, bool interrupts)
    {
        while (true)
        {
            var remaining = pending.Timeout - TimeSpan.FromMilliseconds(pending.IdleMs);
            if (remaining <= TimeSpan.Zero)
                break;

            using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var elapsed = Task.Delay(remaining, waiting.Token);
            var done = await Task.WhenAny(pending.Result.Task, elapsed);
            await waiting.CancelAsync();
            if (done == pending.Result.Task)
                return await pending.Result.Task;

            cancellationToken.ThrowIfCancellationRequested();
        }

        // An answer that landed as the clock ran out wins; otherwise the call is closed so a later answer is refused.
        if (!turn.TryTimeout(pending))
            return await pending.Result.Task;

        return new ToolOutput(ToolHeadline.Lead(
            $"Error: The {pending.Tool} tool did not answer within {Math.Max(1, (int)pending.Timeout.TotalSeconds)} seconds, "
            + "so the call was abandoned. "
            + (Reads(pending.Tool) ? "Tell the user it did not respond, or try something else." : ToolHeadline.MayHaveRun),
            isError: true, pending: null), IsError: true, Interrupts: interrupts);
    }

    /// <summary>What a running call asks of its turn: the progress line, and the permission engine.</summary>
    private sealed class CallSession(HarnessTurn turn, ToolCall call, TurnManager turns) : IAgentCallSession
    {
        public void Progress(string text) => turn.Progress(call.Id, text);

        public async Task<string> AskAsync(PermissionAskPost ask, CancellationToken cancellationToken)
        {
            var (outcome, decision) = await turns.AskAsync(turn, call.Id, ask, cancellationToken);
            if (outcome != CallOutcome.Accepted || decision is null)
                return PermissionReplies.Reject;

            switch (decision.Effect)
            {
                case PermissionActions.Allow:
                    return PermissionReplies.Once;
                case PermissionActions.Deny:
                    return PermissionReplies.Reject;
            }

            // The person decides; the turn's end settles the ask as a rejection, so the wait always ends.
            if (turn.ReplyTo(decision.RequestId) is not { } waiting)
                return PermissionReplies.Reject;
            var settled = await waiting.WaitAsync(cancellationToken);
            return settled.Reply;
        }
    }
}
