using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;

using Microsoft.Extensions.Logging;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Harness.Tools;
using TheKrystalShip.Harness.Turns;
using TheKrystalShip.Llm.Files;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Subagents;

/// <summary>Where a turn's <c>subagent</c> tool acts: its plugin, person and conversation, and the run that called it.</summary>
/// <param name="ProfileHash">The profile the calling turn runs under, which the sub-agent's turns run under.</param>
/// <param name="Attended">Whether a person follows the calling run: the sub-agent and its reports are attended as it is.</param>
/// <param name="ParentId">The conversation this one is a sub-agent of; null for one that is none.</param>
internal sealed record SubagentScope(
    string Plugin, string Subject, string DisplayName, string ConversationId, string ProfileHash, string Zone, bool Attended,
    string? ParentId)
{
    /// <summary>Whether the conversation is itself a sub-agent, which may start none.</summary>
    public bool IsSubagent => ParentId is not null;
}

/// <summary>
/// The conversations' sub-agents (decision 0146, after OpenCode's): started by the model with <c>subagent</c>, each a
/// conversation of the same person and agent whose first input is its task. Each time its run goes idle its parent's inbox
/// gains a report holding its whole last answer; the reports wait there until none of the parent's sub-agents works any more
/// (<see cref="WaitingReports"/>) and wake the parent together. The person opens, messages and stops a sub-agent like any
/// conversation; stopping a parent's turn stops its sub-agents.
/// </summary>
internal sealed class SubagentBook
{
    private readonly IConversationStore _store;
    private readonly PersonEvents _events;
    private readonly TurnManager _turns;
    private readonly ProfileRegistry _registry;
    private readonly TimeProvider _clock;
    private readonly ILogger<SubagentBook> _logger;
    private readonly SemaphoreSlim _spawn = new(1, 1);

    // A conversation is a sub-agent from the moment it is made, so a conversation known not to be one stays so.
    private readonly ConcurrentDictionary<string, SubagentLink?> _links = new(StringComparer.Ordinal);

    // The sub-agents whose stop came with their parent's turn, which is not told of it.
    private readonly ConcurrentDictionary<string, bool> _stoppedWithParent = new(StringComparer.Ordinal);

    // The turns that have ended and whose end is not yet reported, each with its conversation: a sub-agent works until its
    // report is held.
    private readonly ConcurrentDictionary<string, string> _ending = new(StringComparer.Ordinal);

    internal SubagentBook(
        IConversationStore store, PersonEvents events, TurnManager turns, ProfileRegistry registry, TimeProvider clock,
        ILogger<SubagentBook> logger)
    {
        _store = store;
        _events = events;
        _turns = turns;
        _registry = registry;
        _clock = clock;
        _logger = logger;
        turns.Subagents = this;
    }

    // ---- the model's tool ---------------------------------------------------------------------

    /// <summary>
    /// What the model reads when a tool a sub-agent may not use is called in one; null for a tool it may. The tool stays in
    /// the catalog, so the prompt prefix a sub-agent shares with its parent stays warm.
    /// </summary>
    internal static string? RefusalInSubagent(string tool) => tool switch
    {
        SubagentTools.Name =>
            $"Subagent depth limit reached ({SubagentTools.MaxDepth}). A subagent cannot start subagents; do the work yourself.",
        Profiles.BaseTools.Question =>
            "A subagent cannot ask the person questions. Finish with what you can, and say in your answer what is missing.",
        Profiles.BaseTools.Remember or Profiles.BaseTools.Forget or Person.KeepTool.Name =>
            "A subagent cannot write memory. Say in your answer what is worth remembering.",
        _ => null,
    };

    /// <summary>The conversation of <paramref name="subject"/> this one is a sub-agent of; null for one that is none.</summary>
    public async Task<string?> ParentIdAsync(string plugin, string subject, string conversationKey, CancellationToken cancellationToken) =>
        await LinkAsync(plugin, conversationKey, cancellationToken) is { } link ? ConversationKeys.IdOf(subject, link.ParentKey) : null;

    /// <summary>Runs <c>subagent</c> for the turn's conversation.</summary>
    internal async Task<ToolOutput> RunAsync(LlmToolCall call, SubagentScope scope, CancellationToken cancellationToken)
    {
        SubagentArgs? args;
        try
        {
            args = call.Arguments.ValueKind == JsonValueKind.Object ? call.Arguments.Deserialize(SubagentJson.Default.SubagentArgs) : null;
        }
        catch (JsonException)
        {
            args = null;
        }

        if (args is null)
            return ToolOutput.Failure("subagent takes an object with description and prompt.");
        if (scope.IsSubagent)
            return ToolOutput.Failure(RefusalInSubagent(SubagentTools.Name)!);
        var description = args.Description?.Trim() ?? "";
        var prompt = args.Prompt?.Trim() ?? "";
        if (description.Length is 0 or > 80)
            return ToolOutput.Failure("description is required: a short label of 3 to 5 words.");
        if (prompt.Length == 0)
            return ToolOutput.Failure("prompt is required: the task for the subagent.");

        var parentKey = ConversationKeys.Of(scope.Subject, scope.ConversationId);
        var followUp = args.SessionID?.Trim() is { Length: > 0 } id ? id : null;
        SubagentLink link;
        if (followUp is not null)
        {
            var found = await LinkAsync(scope.Plugin, ConversationKeys.Of(scope.Subject, followUp), cancellationToken);
            // OpenCode's task tool takes a sessionID it does not know as a new task: the model's id is only a hint.
            if (found is not null && found.ParentKey != parentKey)
                return ToolOutput.Failure($"Session {followUp} is not a child of the current session");
            link = found!;
            if (found is null)
                followUp = null;
        }
        else
        {
            link = null!;
        }

        // The count and the start are one step, so calls made at once cannot together pass the limit.
        await _spawn.WaitAsync(cancellationToken);
        SubagentSpec spec;
        string childId;
        var first = followUp is null;
        try
        {
            var running = (await InfosAsync(scope.Plugin, parentKey, cancellationToken))
                .Count(i => i.State is SubagentStates.Working or SubagentStates.Waiting && i.Id != followUp);
            if (running >= SubagentTools.MaxRunning)
                return ToolOutput.Failure(
                    $"Could not ask a sub-agent: {SubagentTools.MaxRunning} are already running in this conversation. "
                    + "Wait for a report before starting another.");

            spec = link?.Spec!;
            if (spec is null)
                (childId, spec) = await MakeAsync(scope, parentKey, description, prompt, scope.ProfileHash, cancellationToken);
            else
                childId = followUp!;

            _turns.HoldInput(
                scope.Plugin, spec.Subject, spec.DisplayName, spec.Zone, childId, "sub_" + Guid.NewGuid().ToString("N"),
                first ? SubagentTools.TaskOpening + "\n" + prompt : prompt,
                new InputSource { Kind = InputSources.Subagent, Id = scope.ConversationId, Title = spec.Description, Attended = spec.Attended, Text = prompt },
                // A helper stays on its own profile; any other child follows its parent's.
                _registry.HelperUnder(scope.Plugin, spec.ProfileHash) is null ? scope.ProfileHash : spec.ProfileHash, joinsRun: !first);


        }
        finally
        {
            _spawn.Release();
        }

        var snapshot = (await InfosAsync(scope.Plugin, parentKey, cancellationToken)).FirstOrDefault(i => i.Id == childId)
            ?? InfoOf(new SubagentLink(parentKey, spec), null, null, null, null);
        snapshot = snapshot with { Asked = first ? null : prompt };
        await PublishAsync(scope.Plugin, spec.Subject, parentKey, cancellationToken);
        return ToolOutput.Card(SubagentTools.Started(childId), snapshot, SubagentJson.Default.SubagentInfo)
            with { Outcome = first ? "started" : "asked again" };
    }

    /// <summary>
    /// Starts one of the agent's helpers (<see cref="ProfileHelper"/>) as a sub-agent of the turn's conversation. Its task is the job and,
    /// under it, what the person wrote in the conversation, word for word: the last messages, the one that is answered included.
    /// </summary>
    /// <returns>What the model reads of it and the card, or why none was started.</returns>
    internal async Task<(string? Line, JsonElement? Card, string? Problem)> StartHelperAsync(
        AgentHelperStart start, SubagentScope scope, string? message, CancellationToken cancellationToken)
    {
        if (scope.IsSubagent)
            return (null, null, RefusalInSubagent(SubagentTools.Name));
        if (_registry.Helper(scope.Plugin, start.Name) is not { } helper)
            return (null, null, $"There is no helper '{start.Name}', so nothing was started. Tell the person.");

        var parentKey = ConversationKeys.Of(scope.Subject, scope.ConversationId);
        var said = (await _store.GetHistoryAsync(scope.Plugin, parentKey, cancellationToken))
            .Select(e => e.Turn).OfType<ConversationTurnRecord>().Where(t => t.Source is null)
            .SelectMany(t => new[] { t.UserPrompt }.Concat((t.Steers ?? []).Select(s => s.Text)))
            .Append(message ?? "").Select(t => t.Trim()).Where(t => t.Length > 0).ToList();
        // The running turn's record may hold its message already.
        if (said.Count > 1 && said[^1] == said[^2])
            said.RemoveAt(said.Count - 1);
        var prompt = said.Count == 0
            ? start.Prompt
            : $"{start.Prompt.TrimEnd()}\n\n{HelperSaid}\n{string.Join('\n', said.TakeLast(HelperMessages).Select(t => $"<message>{Enclosed.In("message", t)}</message>"))}";

        await _spawn.WaitAsync(cancellationToken);
        string childId;
        SubagentSpec spec;
        try
        {
            var running = (await InfosAsync(scope.Plugin, parentKey, cancellationToken)).Count(i => i.State is SubagentStates.Working or SubagentStates.Waiting);
            if (running >= SubagentTools.MaxRunning)
                return (null, null, $"{SubagentTools.MaxRunning} sub-agents are already running in this conversation, so nothing was started. Wait for a report first.");
            (childId, spec) = await MakeAsync(scope, parentKey, start.Description, prompt, helper.Profile.Hash, cancellationToken);
            _turns.HoldInput(
                scope.Plugin, spec.Subject, spec.DisplayName, spec.Zone, childId, "sub_" + Guid.NewGuid().ToString("N"), prompt,
                new InputSource { Kind = InputSources.Subagent, Id = scope.ConversationId, Title = spec.Description, Attended = spec.Attended, Text = prompt },
                helper.Profile.Hash, joinsRun: false);
        }
        finally
        {
            _spawn.Release();
        }

        var snapshot = (await InfosAsync(scope.Plugin, parentKey, cancellationToken)).FirstOrDefault(i => i.Id == childId)
            ?? InfoOf(new SubagentLink(parentKey, spec), null, null, null, null);
        await PublishAsync(scope.Plugin, spec.Subject, parentKey, cancellationToken);
        return (SubagentTools.HelperStarted, JsonSerializer.SerializeToElement(snapshot, SubagentJson.Default.SubagentInfo), null);
    }

    /// <summary>What stands over the person's own messages in a helper's task.</summary>
    internal const string HelperSaid = "What the person wrote, word for word, oldest first:";

    // The most messages of the person's a helper is given.
    private const int HelperMessages = 6;

    /// <summary>
    /// The profile a message of the person's to this conversation runs under when it is a helper; null for any other, whose turns run under
    /// the agent's own.
    /// </summary>
    internal async Task<RegisteredProfile?> HelperProfileAsync(string plugin, string conversationKey, CancellationToken cancellationToken) =>
        await LinkAsync(plugin, conversationKey, cancellationToken) is { } link
            ? (_registry.HelperUnder(plugin, link.Spec.ProfileHash))?.Profile
            : null;

    // A child of the conversation, with its rules, on the profile given.
    private async Task<(string Id, SubagentSpec Spec)> MakeAsync(
        SubagentScope scope, string parentKey, string description, string prompt, string profileHash, CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow();
        var childId = "sa_" + Guid.NewGuid().ToString("N");
        var childKey = ConversationKeys.Of(scope.Subject, childId);
        var spec = new SubagentSpec(
            childKey, description, prompt, scope.Attended, profileHash, scope.Subject, scope.DisplayName, scope.Zone, now);
        await _store.CreateConversationAsync(scope.Plugin, childKey, cancellationToken);
        // A sub-agent never holds more permission than its parent: it starts with the conversation's rules.
        foreach (var rule in await _store.GetRulesAsync(scope.Plugin, parentKey, cancellationToken))
            await _store.SetRuleAsync(scope.Plugin, childKey, rule.Permission, rule.Title, rule.Allowed, now, cancellationToken);
        await _store.AddSubagentAsync(scope.Plugin, parentKey, spec, cancellationToken);
        _links[Cache(scope.Plugin, childKey)] = new SubagentLink(parentKey, spec);
        return (childId, spec);
    }

    // ---- what a sub-agent is now ----------------------------------------------------------------

    private static string Cache(string plugin, string key) => plugin + "\n" + key;

    private async Task<SubagentLink?> LinkAsync(string plugin, string conversationKey, CancellationToken cancellationToken)
    {
        if (_links.TryGetValue(Cache(plugin, conversationKey), out var known))
            return known;
        var found = await _store.FindSubagentAsync(plugin, conversationKey, cancellationToken);
        _links[Cache(plugin, conversationKey)] = found;
        return found;
    }

    /// <summary>A conversation's sub-agents as they stand now, oldest first.</summary>
    public async Task<IReadOnlyList<SubagentInfo>> InfosAsync(string plugin, string parentKey, CancellationToken cancellationToken) =>
        await InfosOfAsync(plugin, await _store.ListSubagentsAsync(plugin, parentKey, null, cancellationToken), cancellationToken);

    /// <summary>Every sub-agent of a person's conversations, as they stand now.</summary>
    public async Task<IReadOnlyList<SubagentInfo>> OfPersonAsync(string plugin, string subject, CancellationToken cancellationToken) =>
        await InfosOfAsync(plugin, await _store.ListSubagentsAsync(plugin, null, ConversationKeys.ScopeOf(subject), cancellationToken), cancellationToken);

    /// <summary>The conversation as a sub-agent, with the prompt it was given; null when it is not one.</summary>
    public async Task<SubagentInfo?> OfChildAsync(string plugin, string subject, string conversationId, CancellationToken cancellationToken)
    {
        var key = ConversationKeys.Of(subject, conversationId);
        if (await LinkAsync(plugin, key, cancellationToken) is not { } link)
            return null;
        return (await InfosOfAsync(plugin, [link], cancellationToken))[0] with { Prompt = link.Spec.Prompt };
    }

    private async Task<IReadOnlyList<SubagentInfo>> InfosOfAsync(
        string plugin, IReadOnlyList<SubagentLink> links, CancellationToken cancellationToken)
    {
        var open = _turns.OpenTurns(plugin);
        var infos = new List<SubagentInfo>();
        foreach (var link in links)
        {
            var turn = open.FirstOrDefault(t => t.ConversationKey == link.Spec.ChildKey);
            var report = await _store.GetSubagentReportAsync(plugin, link.Spec.ChildKey, cancellationToken);
            var childId = ConversationKeys.IdOf(link.Spec.Subject, link.Spec.ChildKey);
            var waits = _turns.InboxOf(plugin, link.Spec.Subject, childId).Count > 0;
            infos.Add(InfoOf(link, turn, report, waits ? true : null, null));
        }

        return infos;
    }

    private static SubagentInfo InfoOf(SubagentLink link, HarnessTurn? turn, SubagentReport? report, bool? inputWaits, string? asked)
    {
        var spec = link.Spec;
        var info = new SubagentInfo
        {
            Id = ConversationKeys.IdOf(spec.Subject, spec.ChildKey),
            ParentId = ConversationKeys.IdOf(spec.Subject, link.ParentKey),
            Description = spec.Description,
            CreatedAt = spec.CreatedAt,
            Unattended = spec.Attended ? null : true,
            Asked = asked,
        };
        if (turn is { Finished: false })
        {
            var ask = turn.WaitingAsks().FirstOrDefault();
            return info with
            {
                State = ask is null ? SubagentStates.Working : SubagentStates.Waiting,
                Step = turn.StepsEnded + 1,
                MaxSteps = turn.Profile.Profile.Steps,
                TurnId = turn.Id,
                Ask = ask,
                FollowUp = report is null ? null : true,
            };
        }

        if (report is null || inputWaits == true)
            return info with { State = SubagentStates.Working, FollowUp = report is null ? null : true };

        info = info with { State = StateOf(report.State) };
        return info.State switch
        {
            SubagentStates.Reported or SubagentStates.Partial => info with { ReportedAt = report.At, Limit = report.Limit, Steps = report.Steps },
            SubagentStates.Stopped => info with { StoppedAt = report.At, ParentTold = report.ParentTold ? true : null },
            _ => info with { Reason = report.Reason, ReportedAt = report.ParentTold ? report.At : null },
        };
    }

    // The state a surface shows for how a run ended.
    private static string StateOf(string reported) => reported switch
    {
        SubagentReportStates.Completed => SubagentStates.Reported,
        SubagentReportStates.Partial => SubagentStates.Partial,
        SubagentReportStates.Stopped => SubagentStates.Stopped,
        _ => SubagentStates.Failed,
    };

    // Tells the person's surfaces where the parent's sub-agents stand.
    private async Task PublishAsync(string plugin, string subject, string parentKey, CancellationToken cancellationToken) =>
        _events.Publish(plugin, subject, new SubagentsUpdatedEvent
        {
            ConversationId = ConversationKeys.IdOf(subject, parentKey),
            Subagents = await InfosAsync(plugin, parentKey, cancellationToken),
        });

    /// <summary>
    /// Tells the person's surfaces that the conversation, when it is a sub-agent, changed: its run started, took a step,
    /// asked, was answered or ended. Nothing waits on it.
    /// </summary>
    internal void Notify(string plugin, string conversationKey) =>
        _ = Task.Run(async () =>
        {
            try
            {
                if (await LinkAsync(plugin, conversationKey, CancellationToken.None) is { } link)
                    await PublishAsync(plugin, link.Spec.Subject, link.ParentKey, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not tell the person how the sub-agents of {Conversation} stand", conversationKey);
            }
        });

    /// <summary>
    /// The conversation's sub-agents that still work, oldest first: one with a task or a message waiting, a turn that runs or
    /// waits on the person, a turn the harness left unfinished (<paramref name="unfinished"/>, conversations as the store keys
    /// them), or an end that is not reported yet. The others' reports wait for these.
    /// </summary>
    internal async Task<IReadOnlyList<SubagentSpec>> AtWorkAsync(
        string plugin, string parentKey, IReadOnlySet<string> unfinished, CancellationToken cancellationToken) =>
        [.. (await _store.ListSubagentsAsync(plugin, parentKey, null, cancellationToken)).Select(l => l.Spec)
            .Where(s => _turns.Occupied(plugin, s.ChildKey) || _ending.Values.Contains(Cache(plugin, s.ChildKey)) || unfinished.Contains(s.ChildKey))];

    /// <summary>The names of the conversation's sub-agents that still work, for the turn that tells the others' reports.</summary>
    internal async Task<IReadOnlyList<string>> StillWorkingAsync(string plugin, string parentKey, CancellationToken cancellationToken) =>
        [.. (await AtWorkAsync(plugin, parentKey, await UnfinishedAsync(plugin, cancellationToken), cancellationToken)).Select(s => s.Description)];

    /// <summary>
    /// Whether a sub-agent will bring the assistant back to the conversation: one still works, or the report of one that has
    /// ended waits to be told. One that ends between the two reads has put its report there first.
    /// </summary>
    internal async Task<bool> WillReportAsync(string plugin, string parentKey, CancellationToken cancellationToken) =>
        (await AtWorkAsync(plugin, parentKey, await UnfinishedAsync(plugin, cancellationToken), cancellationToken)).Count > 0
        || _turns.HoldsReport(plugin, parentKey);

    /// <summary>
    /// Each wait of reports in the inboxes, with whether another sub-agent of the conversation still works: the agent
    /// <paramref name="plugin"/>'s, or every agent's for null. <paramref name="unfinished"/> is the agent's conversations with a
    /// turn left unfinished, read here when null.
    /// </summary>
    internal async Task<IReadOnlyList<(ReportWait Wait, bool OthersWork)>> WaitsAsync(
        string? plugin, IReadOnlySet<string>? unfinished, CancellationToken cancellationToken)
    {
        var waits = new List<(ReportWait, bool)>();
        foreach (var agent in _turns.ReportWaits().Where(w => plugin is null || w.Plugin == plugin).GroupBy(w => w.Plugin))
        {
            var left = unfinished ?? await UnfinishedAsync(agent.Key, cancellationToken);
            foreach (var conversation in agent.GroupBy(w => w.ConversationKey))
            {
                var others = (await AtWorkAsync(agent.Key, conversation.Key, left, cancellationToken)).Count > 0;
                waits.AddRange(conversation.Select(w => (w, others)));
            }
        }

        return waits;
    }

    private async Task<IReadOnlySet<string>> UnfinishedAsync(string plugin, CancellationToken cancellationToken) =>
        (await _store.ListUnfinishedAsync(plugin, cancellationToken)).Select(u => u.ConversationId).ToHashSet(StringComparer.Ordinal);

    // ---- reports ------------------------------------------------------------------------------

    /// <summary>Called before a turn that has ended leaves its lane: its conversation works until <see cref="TurnEndedAsync"/> is through.</summary>
    internal void Ending(HarnessTurn turn) => _ending[turn.Id] = Cache(turn.Plugin, turn.ConversationKey);

    /// <summary>
    /// Called when a turn has ended and left its lane. A sub-agent with nothing running or waiting is idle: its end is
    /// recorded, and its parent's inbox gains the report, unless the stop came with the parent's own turn.
    /// </summary>
    internal async Task TurnEndedAsync(HarnessTurn turn)
    {
        try
        {
            if (await LinkAsync(turn.Plugin, turn.ConversationKey, CancellationToken.None) is not { } link)
                return;

            // A turn that follows has its own end; the report is for the last of them. A wake it had nothing to say to is no report.
            if (_turns.Occupied(turn.Plugin, turn.ConversationKey) || (!turn.Attended && turn.Source?.Kind != InputSources.Subagent && SilentReply.Is(turn.FinalText)))
            {
                await PublishAsync(turn.Plugin, link.Spec.Subject, link.ParentKey, CancellationToken.None);
                return;
            }

            await ReportAsync(turn, link);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not report the end of sub-agent turn {Turn}", turn.Id);
        }
        finally
        {
            _ending.TryRemove(turn.Id, out _);
        }
    }

    private async Task ReportAsync(HarnessTurn turn, SubagentLink link)
    {
        var spec = link.Spec;
        var plugin = turn.Plugin;
        var childId = ConversationKeys.IdOf(spec.Subject, spec.ChildKey);
        var last = await _store.GetSubagentReportAsync(plugin, spec.ChildKey, CancellationToken.None);
        var history = await _store.GetHistoryAsync(plugin, spec.ChildKey, CancellationToken.None);

        // What the person wrote to the sub-agent themselves since its last report.
        var through = history.Count > 0 ? history.Max(e => e.Id) : 0;
        var told = new List<string>();
        foreach (var entry in history.Where(e => e.Id > (last?.ThroughRecordId ?? 0) && e.Turn is { Source: null }))
        {
            if (entry.Turn!.UserPrompt.Trim() is { Length: > 0 } wrote)
                told.Add(wrote);
            told.AddRange(entry.Turn.Steers?.Select(s => s.Text.Trim()).Where(t => t.Length > 0) ?? []);
        }

        var (limit, steps) = turn.Outcome == TurnEndOutcomes.Ok ? (turn.Limit, turn.StepsTaken) : (null, null);
        // What the parent reads of the end, what the sub-agent wrote, and why it failed.
        var (state, wire, text, reason) = turn.Outcome switch
        {
            TurnEndOutcomes.Ok => (
                limit is null ? SubagentReportStates.Completed : SubagentReportStates.Partial,
                limit is null ? "completed" : "partial",
                string.IsNullOrWhiteSpace(turn.FinalText) ? SubagentTools.NoText : turn.FinalText, (string?)null),
            TurnEndOutcomes.Cancelled => (SubagentReportStates.Stopped, "cancelled", null, null),
            _ => (SubagentReportStates.Failed, "error", WrittenIn(turn, history),
                string.IsNullOrWhiteSpace(turn.FailedWith) ? "Subagent failed" : turn.FailedWith),
        };

        var withParent = state == SubagentReportStates.Stopped && _stoppedWithParent.TryRemove(spec.ChildKey, out _);
        var now = _clock.GetUtcNow();
        // The report is in the inbox before the sub-agent is recorded as idle: a harness that ends between the two has it to tell.
        if (!withParent)
        {
            var body = new StringBuilder();
            if (limit is not null)
                body.Append(SubagentTools.PartOfTheWork(limit)).Append("\n\n");
            if (told.Count > 0)
            {
                body.Append("The person wrote to this subagent since its last report:\n");
                foreach (var line in told)
                    body.Append("- ").Append(line.ReplaceLineEndings(" ")).Append('\n');
                body.Append('\n');
            }

            var wrote = state == SubagentReportStates.Stopped || text == SubagentTools.NoText ? null : text;
            body.Append(state == SubagentReportStates.Stopped ? SubagentTools.Cancelled
                : reason is not null ? wrote is null ? reason : $"{reason}\n\n{SubagentTools.WrittenBefore}"
                : wrote is null ? text : "");
            var parentId = ConversationKeys.IdOf(spec.Subject, link.ParentKey);
            _turns.HoldInput(
                plugin, spec.Subject, spec.DisplayName, spec.Zone, parentId, $"report_{childId}_{now.ToUnixTimeMilliseconds()}",
                SubagentTools.Report(childId, wire, spec.Description, body.ToString().TrimEnd(), wrote),
                SourceShapes.Of(
                    InputSources.SubagentReport,
                    new SourceReport
                    {
                        Id = childId,
                        Title = spec.Description,
                        State = StateOf(state),
                        Limit = limit,
                        Steps = steps,
                        Text = text,
                        Reason = reason,
                        Told = told.Count > 0 ? told : null,
                    },
                    spec.Attended),
                // The parent of a helper is no helper: its turn runs under the agent's definition as it stands.
                _registry.HelperUnder(plugin, spec.ProfileHash) is null ? spec.ProfileHash : _registry.Current(plugin)?.Hash ?? spec.ProfileHash,
                joinsRun: false);
        }

        await _store.RecordSubagentReportAsync(
            plugin, spec.ChildKey,
            new SubagentReport(state, now, through, reason, !withParent, limit, steps),
            CancellationToken.None);
        await PublishAsync(plugin, spec.Subject, link.ParentKey, CancellationToken.None);
    }

    // What the turn had written when it failed, as its record holds it; null when it wrote nothing or left no record.
    private static string? WrittenIn(HarnessTurn turn, IReadOnlyList<ConversationEntry> history) =>
        history.LastOrDefault(e => e.Turn is not null)?.Turn is { } last
        && (turn.Request.Resume || last.MessageId == turn.Request.MessageId)
        && !string.IsNullOrWhiteSpace(last.Final)
            ? last.Final
            : null;

    // ---- stopping -----------------------------------------------------------------------------

    /// <summary>
    /// Called when a turn is stopped: the sub-agents of its conversation stop with it, and their parent is not told of it,
    /// since it asked for it.
    /// </summary>
    internal void StopChildren(HarnessTurn parent) =>
        _ = Task.Run(async () =>
        {
            try
            {
                var plugin = parent.Plugin;
                foreach (var link in await _store.ListSubagentsAsync(plugin, parent.ConversationKey, null, CancellationToken.None))
                {
                    var key = link.Spec.ChildKey;
                    var childId = ConversationKeys.IdOf(link.Spec.Subject, key);
                    var running = _turns.OpenTurns(plugin).Where(t => t.ConversationKey == key).ToList();
                    var info = (await InfosOfAsync(plugin, [link], CancellationToken.None))[0];
                    if (info.State is not (SubagentStates.Working or SubagentStates.Waiting))
                        continue;

                    _stoppedWithParent[key] = true;
                    _turns.ClearInbox(plugin, link.Spec.Subject, childId);
                    foreach (var turn in running)
                        turn.Cancel();
                    if (running.Count == 0)
                    {
                        _stoppedWithParent.TryRemove(key, out _);
                        await _store.RecordSubagentReportAsync(
                            plugin, key, new SubagentReport(SubagentReportStates.Stopped, _clock.GetUtcNow(), 0, null, false),
                            CancellationToken.None);
                    }
                }

                await PublishAsync(plugin, parent.Request.Person.Subject, parent.ConversationKey, CancellationToken.None);
                // One that had only its task waiting ends here, with no turn whose end would say so.
                _turns.WorkMayStart(plugin);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not stop the sub-agents of {Conversation}", parent.ConversationKey);
            }
        });
}
