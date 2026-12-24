using System.Security.Cryptography;
using System.Text;

using Microsoft.Extensions.Logging;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Harness.Tools;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Monitors;

// Work a tool began that goes on after its call (AgentWork). Each piece is one monitor of its conversation, made by the
// harness when the call returns: it reads how the work stands with the work's own hidden read tool, as the person. News puts one
// wake in the conversation's inbox, whatever number of works or parts it is of. The wake is only a sign that there is news: its
// text is read when its turn starts, so it says how things stand then, and a wake whose news is gone starts no turn. The read
// moves on past what a turn told once that turn has ended, so news is told at least once.
public sealed partial class MonitorBook
{
    /// <summary>How long a read of how work stands is waited on before a turn starts without it.</summary>
    private static readonly TimeSpan WorkReadLimit = TimeSpan.FromSeconds(10);

    /// <summary>How many turns in a row may fail while telling the same news before it counts as told.</summary>
    private const int MostUntold = 3;

    /// <summary>The most works put beside a message, those that go on first.</summary>
    private const int MostBeside = 5;

    /// <summary>
    /// Follows work a call of the conversation began, or goes on following it when the conversation has it already. Answers the
    /// line the call's result ends with, or null when it was followed before or is over.
    /// </summary>
    internal async Task<string?> FollowAsync(AgentWork work, MonitorScope scope, CancellationToken cancellationToken)
    {
        var id = WorkMonitorId(scope.Subject, scope.ConversationId, work.Id);
        string? line = null;
        using (await GateAsync(scope.Plugin, id, cancellationToken))
        {
            var now = _clock.GetUtcNow();
            var held = await _store.GetAsync(scope.Plugin, id, cancellationToken);
            if (work.Over)
            {
                // The call itself ended it, and the model reads so in its result.
                if (held is { EndedAt: null })
                    await SaveAsync(Ended(held, now, "over"), cancellationToken);
                return null;
            }

            if (held is { EndedAt: null })
            {
                // What ended before this call and was not told yet is still news: the read stays where it was. Work that was
                // over goes on again with this call.
                await SaveAsync(held with
                {
                    Description = Name(work), NextAt = now + Pace(work.Next), EndsAt = now + _options.LongestPollFor,
                    Shown = held.Shown is { Over: true } shown ? shown with { Over = false } : held.Shown,
                }, cancellationToken);
            }
            else
            {
                var followed = (await _store.ListAsync(scope.Plugin, scope.Subject, cancellationToken))
                    .Count(m => m.EndedAt is null && m.Source == MonitorSources.Work);
                if (followed >= _options.MaxWorkPerPerson)
                    return WorkText.NotFollowed(_options.MaxWorkPerPerson);
                await SaveAsync(new MonitorRecord
                {
                    Id = id,
                    Plugin = scope.Plugin,
                    Subject = scope.Subject,
                    DisplayName = scope.DisplayName,
                    ConversationId = scope.ConversationId,
                    Zone = scope.Zone.Id,
                    Description = Name(work),
                    Source = MonitorSources.Work,
                    Target = work.Tool,
                    Arguments = work.Arguments,
                    CreatedAt = now,
                    EndsAt = now + _options.LongestPollFor,
                    NextAt = now + Pace(work.Next),
                    Wakes = held?.Wakes ?? 0,
                    Runs = held?.Runs ?? [],
                }, cancellationToken);
                line = WorkText.Followed;
            }
        }

        Changed?.Invoke();
        return line;
    }

    /// <summary>One work, followed under one monitor of the conversation however many calls add to it.</summary>
    private static string WorkMonitorId(string subject, string conversationId, string workId) =>
        "w_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{subject}\n{conversationId}\n{workId}")))[..16];

    private static string Name(AgentWork work) => Cut(work.Title.ReplaceLineEndings(" ").Trim() is { Length: > 0 } title ? title : work.Id, 80);

    private TimeSpan Pace(TimeSpan? next) =>
        next is not { } wait || wait < _options.MinimumPoll ? _options.MinimumPoll : wait > _options.MaximumPoll ? _options.MaximumPoll : wait;

    private static MonitorRecord Ended(MonitorRecord m, DateTimeOffset now, string because) =>
        m with { EndedAt = now, EndedBecause = because, NextAt = null, Shown = null };

    // One look at followed work that is due. Under the monitor's gate.
    private async Task<MonitorRecord> LookAtWorkAsync(MonitorRecord m, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // One wake at a time: the one that waits reads everything when its turn comes. What ends while a turn runs is told after
        // it, together.
        if (_turns.HoldsWorkWake(m.Plugin, m.Subject, m.ConversationId) || _turns.Busy(m.Plugin, ConversationKeys.Of(m.Subject, m.ConversationId)))
            return m with { NextAt = now + _options.MinimumPoll };

        if (m.EndsAt <= now)
            return await SavedAsync(HoldWake(m, WorkText.Endless(ClockTimes.Length(now - m.CreatedAt), m.LastResult)) with { NextAt = now + _options.MinimumPoll }, cancellationToken);

        var read = await ReadWorkAsync(m, cancellationToken);
        if (read.Refused)
            return await SavedAsync(Ended(m, now, "stopped by the server"), cancellationToken);
        if (read.Work is not { } work)
        {
            var failed = m.Runs.Count > 0 && m.Runs[^1].Outcome == MonitorOutcomes.Failed;
            return await SavedAsync(m with
            {
                NextAt = now + EventRetry,
                Runs = failed ? m.Runs : Kept(m.Runs, new MonitorRun(now, MonitorOutcomes.Failed, FirstLine(read.Text))),
            }, cancellationToken);
        }

        // The work may be known by another name by now, such as that of the file it was begun for.
        var looked = m with { Description = Name(work), LastResult = Cut(read.Text, MonitorRecord.ResultChars), LastCheckAt = now, Checks = m.Checks + 1, NextAt = now + Pace(work.Next) };
        // Over with nothing to tell is work the person stopped or deleted. A turn that is telling its last news ends it itself.
        if (work.Over && !work.News)
            return await SavedAsync(Ended(looked, now, "over"), cancellationToken);
        return await SavedAsync(work.News ? HoldWake(looked, read.Text) : looked, cancellationToken);
    }

    private MonitorRecord HoldWake(MonitorRecord m, string standing)
    {
        var wake = $"work_{m.Id}_{Guid.NewGuid().ToString("N")[..8]}";
        var shown = new StringBuilder();
        WorkText.Quote(shown, m.Description, Cut(standing, MonitorRecord.ResultChars));
        _turns.HoldInput(
            m.Plugin, m.Subject, m.DisplayName, m.Zone, m.ConversationId, wake, shown.ToString().Trim(),
            new InputSource { Kind = InputSources.Work, Id = m.Id, Title = m.Description }, _registry.Current(m.Plugin)!.Hash, joinsRun: false);
        return m with { WakeId = wake };
    }

    private async Task<MonitorRecord> SavedAsync(MonitorRecord m, CancellationToken cancellationToken)
    {
        await SaveAsync(m, cancellationToken);
        return m;
    }

    private sealed record WorkAnswer(string Text, AgentWork? Work, bool Refused = false);

    // How the work stands, as its server tells the person: a read nobody watches, which asks nobody anything.
    private async Task<WorkAnswer> ReadWorkAsync(MonitorRecord m, CancellationToken cancellationToken)
    {
        if (_agents is null || !_agents.Serves(m.Plugin))
            return new WorkAnswer("The agent's server is not reached from here.", null);
        using var limit = new CancellationTokenSource(WorkReadLimit);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        try
        {
            var result = await _agents.CallAsync(
                new AgentCall
                {
                    Agent = m.Plugin,
                    Subject = m.Subject,
                    Tool = m.Target!,
                    Arguments = m.Arguments,
                    ConversationId = m.ConversationId,
                    TurnId = "work_" + m.Id,
                    CallId = "work_" + Guid.NewGuid().ToString("N"),
                    Attended = false,
                    TimeZone = m.Zone,
                    TurnStartedAt = _clock.GetUtcNow(),
                },
                new NobodyAsked(), either.Token);
            if (result.IsError || result.Suspended)
                return new WorkAnswer(result.Text, null, Refused: result.Refused);
            return result.Work is { } work ? new WorkAnswer(result.Text, work) : new WorkAnswer($"{m.Target} did not say how the work stands.", null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new WorkAnswer("Its server did not answer in time.", null);
        }
    }

    private sealed class NobodyAsked : IAgentCallSession
    {
        public void Progress(string text)
        {
        }

        public Task<string> AskAsync(PermissionAskPost ask, CancellationToken cancellationToken) => Task.FromResult(PermissionReplies.Reject);
    }

    // ---- telling ------------------------------------------------------------------------------

    /// <summary>
    /// What the wake <paramref name="messageId"/> tells, read now: every work of the conversation with news, whole, in one
    /// text. Null when none has any: it was told beside a message meanwhile, or the person stopped the work.
    /// </summary>
    internal async Task<(string Text, InputSource Source)?> TellAsync(
        string plugin, string subject, string conversationId, string messageId, CancellationToken cancellationToken)
    {
        var shown = (await ShowAsync(plugin, subject, conversationId, messageId, cancellationToken)).Where(s => s.News).ToList();
        if (shown.Count == 0)
            return null;
        return (
            WorkText.Wake([.. shown.Select(s => (s.Monitor.Description, s.Text))], shown.Any(s => s.Tell)),
            new InputSource { Kind = InputSources.Work, Id = shown[0].Monitor.Id, Title = string.Join(", ", shown.Select(s => s.Monitor.Description)) });
    }

    /// <summary>
    /// How the conversation's work stands, for the reminder beside the person's message <paramref name="messageId"/>, read now:
    /// the works that go on, then the latest that ended, while their server still has them. News in it counts as told. Null when
    /// there is none.
    /// </summary>
    internal async Task<string?> BesideMessageAsync(
        string plugin, string subject, string conversationId, string messageId, CancellationToken cancellationToken)
    {
        var shown = await ShowAsync(plugin, subject, conversationId, messageId, cancellationToken);
        var works = shown.Select(s => (s.Monitor.Description, s.Text)).Take(MostBeside).ToList();
        var since = _clock.GetUtcNow() - EndedListedFor;
        var going = shown.Select(s => s.Monitor.Id).ToHashSet(StringComparer.Ordinal);
        // What ended is read again and never told from what is kept here: its files may be gone since.
        var ended = (await WorksAsync(plugin, subject, conversationId, cancellationToken))
            .Where(m => m is { EndedBecause: "over" } && m.EndedAt >= since && !going.Contains(m.Id))
            .OrderByDescending(m => m.EndedAt).Take(MostBeside - works.Count).ToList();
        foreach (var (m, read) in ended.Zip(await Task.WhenAll(ended.Select(m => ReadWorkAsync(m, cancellationToken)))))
            if (read.Work is { } work)
                works.Add((Name(work), Cut(read.Text, MonitorRecord.ResultChars)));
        return works.Count == 0 ? null : WorkText.Beside(works, shown.Any(s => s.News));
    }

    /// <summary>Whether the turn of <paramref name="messageId"/> shows news the person is to hear, so it may not stay silent.</summary>
    internal async Task<bool> TellsAsync(string plugin, string subject, string conversationId, string messageId, CancellationToken cancellationToken) =>
        (await WorksAsync(plugin, subject, conversationId, cancellationToken)).Any(m => m.Shown is { Tell: true } s && s.MessageId == messageId);

    /// <summary>
    /// The turn of <paramref name="messageId"/> has ended. What it showed is told, and each work is read on from there; work that
    /// was over ends. A turn that <paramref name="failed"/> told nothing: its news stands and wakes again, a few times.
    /// </summary>
    internal async Task SettleAsync(string plugin, string subject, string conversationId, string messageId, bool failed, CancellationToken cancellationToken)
    {
        foreach (var listed in await WorksAsync(plugin, subject, conversationId, cancellationToken))
        {
            if (listed.Shown?.MessageId != messageId)
                continue;
            using var held = await GateAsync(plugin, listed.Id, cancellationToken);
            if (await _store.GetAsync(plugin, listed.Id, cancellationToken) is not { EndedAt: null, Shown: { } shown } m || shown.MessageId != messageId)
                continue;
            var now = _clock.GetUtcNow();
            if (failed && m.Untold + 1 < MostUntold)
            {
                await SaveAsync(m with { Shown = null, Untold = m.Untold + 1, NextAt = now + EventRetry }, cancellationToken);
                continue;
            }

            var told = m with
            {
                Target = shown.Tool, Arguments = shown.Arguments, Shown = null, Untold = 0, Wakes = m.Wakes + 1, NextAt = now,
                Runs = Kept(m.Runs, new MonitorRun(now, MonitorOutcomes.Woke, FirstLine(m.LastResult ?? ""))),
            };
            await SaveAsync(shown.Over ? Ended(told, now, "over") : told, cancellationToken);
        }

        Changed?.Invoke();
    }

    /// <summary>
    /// The person cancelled the wake <paramref name="messageId"/>: what it would have told now counts as told, and what comes of the
    /// work after that wakes the conversation as before.
    /// </summary>
    internal async Task CancelWakeAsync(string plugin, string subject, string conversationId, string messageId, CancellationToken cancellationToken)
    {
        await ShowAsync(plugin, subject, conversationId, messageId, cancellationToken);
        await SettleAsync(plugin, subject, conversationId, messageId, failed: false, cancellationToken);
    }

    /// <summary>Stops following the conversation's work: the conversation is gone.</summary>
    internal async Task StopWorkAsync(string plugin, string subject, string conversationId, CancellationToken cancellationToken)
    {
        foreach (var m in (await WorksAsync(plugin, subject, conversationId, cancellationToken)).Where(m => m.EndedAt is null))
            await StopAsync(plugin, subject, m.Id, StoppedByThePerson, cancellationToken);
    }

    private async Task<IReadOnlyList<MonitorRecord>> WorksAsync(string plugin, string subject, string conversationId, CancellationToken cancellationToken) =>
        [.. (await _store.ListAsync(plugin, subject, cancellationToken)).Where(m => m.Source == MonitorSources.Work && m.ConversationId == conversationId)];

    private sealed record WorkStanding(MonitorRecord Monitor, string Text, bool News, bool Tell);

    // Reads every work of the conversation that goes on, side by side, and notes what each has new as shown in the message's turn.
    private async Task<IReadOnlyList<WorkStanding>> ShowAsync(
        string plugin, string subject, string conversationId, string messageId, CancellationToken cancellationToken)
    {
        var standing = (await WorksAsync(plugin, subject, conversationId, cancellationToken)).Where(m => m.EndedAt is null).ToList();
        var shown = await Task.WhenAll(standing.Select(async listed =>
        {
            using var held = await GateAsync(plugin, listed.Id, cancellationToken);
            if (await _store.GetAsync(plugin, listed.Id, cancellationToken) is not { EndedAt: null } m)
                return null;
            var now = _clock.GetUtcNow();
            if (m.EndsAt <= now)
            {
                m = m with { Shown = new WorkShown(messageId, m.Target!, m.Arguments, Tell: true, Over: true) };
                await SaveAsync(m, cancellationToken);
                return new WorkStanding(m, WorkText.Endless(ClockTimes.Length(now - m.CreatedAt), m.LastResult), News: true, Tell: true);
            }

            var read = await ReadWorkAsync(m, cancellationToken);
            if (read.Refused)
            {
                await SaveAsync(Ended(m, now, "stopped by the server"), cancellationToken);
                return null;
            }

            if (read.Work is not { } work)
            {
                _logger.LogWarning("How work {Work} of {Agent} stands could not be read: {Reason}", m.Id, plugin, FirstLine(read.Text));
                await SaveAsync(m with { NextAt = now + EventRetry }, cancellationToken);
                return new WorkStanding(m, WorkText.Unread(m.LastResult), News: false, Tell: false);
            }

            var text = Cut(read.Text, MonitorRecord.ResultChars);
            m = m with { Description = Name(work), LastResult = text, LastCheckAt = now, Checks = m.Checks + 1, NextAt = now + Pace(work.Next) };
            if (work.Over && !work.News)
            {
                await SaveAsync(Ended(m, now, "over"), cancellationToken);
                return new WorkStanding(m, text, News: false, Tell: false);
            }

            m = m with { Shown = work.News ? new WorkShown(messageId, work.Tool, work.Arguments, work.Tell, work.Over) : null };
            await SaveAsync(m, cancellationToken);
            return new WorkStanding(m, text, work.News, work.Tell);
        }));
        return [.. shown.OfType<WorkStanding>()];
    }
}
