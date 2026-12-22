using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Harness.Tools;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Harness.Turns;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Schedules;

/// <summary>Where a turn's schedule tools act: its plugin, person and conversation, the profile and the person's zone.</summary>
internal sealed record ScheduleScope(
    string Plugin, string Subject, string DisplayName, string ConversationId, PluginProfile Profile, TimeZoneInfo Zone);

/// <summary>
/// The conversations' schedules (decision 0138, after OpenCode's): made, listed and removed by the model for its own
/// conversation and by the person for any of theirs, and fired by <see cref="ScheduleClock"/>. A schedule is an entry of
/// its conversation. A fire puts a wake in the conversation's inbox, which the
/// plugin starts as an unattended turn, after a check the schedule names when it names one.
/// </summary>
public sealed class ScheduleBook
{
    /// <summary>The most schedules a conversation holds at once.</summary>
    public const int MaxStanding = 20;

    /// <summary>The shortest interval between a schedule's wakes.</summary>
    public static readonly TimeSpan Shortest = TimeSpan.FromMinutes(5);

    private static readonly Regex Duration = new(
        @"^\s*(\d+)\s*(s|sec|secs|seconds?|m|min|mins|minutes?|h|hr|hrs|hours?|d|days?)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly IConversationStore _store;
    private readonly PersonEvents _events;
    private readonly TurnManager _turns;
    private readonly ProfileRegistry _registry;
    private readonly TimeProvider _clock;
    private readonly ILogger<ScheduleBook> _logger;
    private readonly HashSet<string> _checked = [];

    internal ScheduleBook(
        IConversationStore store, PersonEvents events, TurnManager turns, ProfileRegistry registry, TimeProvider clock,
        ILogger<ScheduleBook> logger, IAgentAccess? access = null)
    {
        _access = access;
        _store = store;
        _events = events;
        _turns = turns;
        _registry = registry;
        _clock = clock;
        _logger = logger;
        turns.Schedules = this;
    }

    /// <summary>Raised when a schedule is made or removed, so the clock looks again at what is due.</summary>
    private readonly IAgentAccess? _access;

    internal event Action? Changed;

    // ---- the model's tools --------------------------------------------------------------------

    /// <summary>Runs one of <see cref="ScheduleTools"/> for the turn's conversation.</summary>
    internal async Task<ToolOutput> RunAsync(LlmToolCall call, ScheduleScope scope, CancellationToken cancellationToken)
    {
        switch (call.Name.Name)
        {
            case ScheduleTools.Create:
                return await CreateAsync(call, scope, cancellationToken);
            case ScheduleTools.List:
            {
                var schedules = await OfAsync(scope.Plugin, scope.Subject, scope.ConversationId, cancellationToken);
                var standing = schedules.Where(s => s.NextAt is not null).ToList();
                var text = standing.Count == 0
                    ? "This conversation has no schedules."
                    : string.Join('\n', standing.Select(s =>
                        $"- {s.Id}: {s.Title}. {s.When}; next {Local(s.NextAt!.Value, scope.Zone)}"
                        + (s.Runs.Count > 0 ? $"; last {Said(s.Runs[^1])}" : "") + "."));
                var elsewhere = (await StandingAsync(scope.Plugin, scope.Subject, cancellationToken))
                    .Where(s => s.ConversationId != scope.ConversationId).ToList();
                if (elsewhere.Count > 0)
                    text += "\nIn the person's other conversations, which delete them: "
                        + string.Join("; ", elsewhere.Select(s => $"{s.Title}, {s.When}, next {Local(s.NextAt!.Value, scope.Zone)}")) + ".";
                return ToolOutput.Card(text, new ScheduleList { Schedules = standing }, ScheduleJson.Default.ScheduleList)
                    with { Outcome = standing.Count == 1 ? "1 schedule" : $"{standing.Count} schedules" };
            }
            default:
            {
                var id = call.GetString("id")?.Trim() ?? "";
                var removed = await RemoveAsync(scope.Plugin, scope.Subject, scope.ConversationId, id, "assistant", cancellationToken);
                return removed is null
                    ? ToolOutput.Failure($"This conversation has no schedule {id}; cron_list gives the ids.")
                    : ToolOutput.Card($"Removed the schedule {removed.Title}.", removed, ScheduleJson.Default.ScheduleInfo)
                        with { Outcome = "removed" };
            }
        }
    }

    private async Task<ToolOutput> CreateAsync(LlmToolCall call, ScheduleScope scope, CancellationToken cancellationToken)
    {
        // A profile whose tools run on the person's device runs only while the device is there: nothing could run a wake's tools.
        if (scope.Profile.ToolTimeout == ToolTimeouts.Interrupt)
            return ToolOutput.Failure(
                "Nothing can wake this conversation: its tools run on the person's device, which is not always there. "
                + "Tell the person it cannot be scheduled here.");

        ScheduleCreateArgs? args;
        try
        {
            args = call.Arguments.ValueKind == JsonValueKind.Object ? call.Arguments.Deserialize(ScheduleJson.Default.ScheduleCreateArgs) : null;
        }
        catch (JsonException)
        {
            args = null;
        }

        if (args is null)
            return ToolOutput.Failure("cron_create takes an object with title, prompt and when.");

        var title = args.Title?.Trim() ?? "";
        var prompt = args.Prompt?.Trim() ?? "";
        if (title.Length is 0 or > 60)
            return ToolOutput.Failure("title is required, at most 60 characters.");
        if (prompt.Length is 0 or > 2000)
            return ToolOutput.Failure("prompt is required, at most 2000 characters.");

        var now = _clock.GetUtcNow();
        if (When(args.When, scope.Zone, now) is not { } when)
            return ToolOutput.Failure(Forms);
        if (when.Error is { } error)
            return ToolOutput.Failure(error);
        var (kind, at, everySeconds, cron) = (when.Kind, when.At, when.EverySeconds, when.Cron);

        if (args.If is not null && args.Until is not null)
            return ToolOutput.Failure("Give if or until, not both.");
        ScheduleCheck? check = null;
        if ((args.If ?? args.Until) is { } given)
        {
            var tool = given.Tool?.Trim() ?? "";
            if (scope.Profile.Tools.FirstOrDefault(t => t.Name == tool) is not { Class: ToolClasses.Read })
                return ToolOutput.Failure($"A check calls one of your read tools; {tool} is not one.");
            if (string.IsNullOrWhiteSpace(given.Matches) || !ValidPattern(given.Matches))
                return ToolOutput.Failure("matches is a regular expression matched against the tool's result.");
            if (given.Says?.Trim() is not { Length: > 0 and <= 120 } says)
                return ToolOutput.Failure("says is what a match means in the person's words, at most 120 characters.");
            var arguments = given.Arguments is { ValueKind: JsonValueKind.Object } a ? a : Empty;
            check = new ScheduleCheck(tool, arguments, given.Matches, says);
        }

        var key = ConversationKeys.Of(scope.Subject, scope.ConversationId);
        var standing = (await _store.ListSchedulesAsync(scope.Plugin, key, cancellationToken)).Count(s => ScheduleTimes.NextDue(s) is not null);
        if (standing >= MaxStanding)
            return ToolOutput.Failure($"This conversation holds {MaxStanding} schedules; remove one first.");

        var spec = new ScheduleSpec(
            "s_" + Guid.NewGuid().ToString("N")[..12], title, prompt, kind, at, everySeconds, cron, scope.Zone.Id,
            args.If is null ? null : check, args.Until is null ? null : check,
            scope.Subject, scope.DisplayName, now);
        await _store.AddScheduleAsync(scope.Plugin, key, spec, cancellationToken);
        var info = await PublishAsync(scope.Plugin, scope.Subject, scope.ConversationId, spec.Id, cancellationToken);
        Changed?.Invoke();
        return ToolOutput.Card(
            $"Made the schedule {title} ({spec.Id}): {info!.When}" + (info.NextAt is { } next2 ? $"; first {Local(next2, scope.Zone)}" : "") + ".",
            info, ScheduleJson.Default.ScheduleInfo) with { Outcome = info.When };
    }

    internal const string Forms =
        "when is one of: 'in 30m' (once, after a delay), 'at 08:00' or 'at 2026-12-05 09:00' (once, local), "
        + "'every 15m' or 'every 1d at 08:00' (repeating, from a first local time), or a five-field cron, minute hour day "
        + "month weekday: '0 8 * * *'.";

    private static readonly Regex EveryForm = new(
        @"^every\s+(?<span>.+?)(?:\s+(?:at|from)\s+(?<first>.+))?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>When a schedule fires, read from <c>when</c>, or why it cannot be; null when it is none of the forms.</summary>
    internal sealed record ParsedWhen(string Kind, DateTimeOffset At, int? EverySeconds = null, string? Cron = null, string? Error = null)
    {
        public static ParsedWhen Refused(string error) => new("", default, Error: error);
    }

    // One string for every form: a delay, a local time, an interval with its first time, or a cron.
    internal static ParsedWhen? When(string? text, TimeZoneInfo zone, DateTimeOffset now)
    {
        // A model quotes the date it writes, at '2026-12-05 09:00'; no form holds a quote.
        text = string.Join(' ', (text ?? "").Replace("'", "", StringComparison.Ordinal).Replace("\"", "", StringComparison.Ordinal).Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        if (text.Length == 0)
            return null;

        var space = text.IndexOf(' ');
        var (word, rest) = space < 0 ? (text, "") : (text[..space], text[(space + 1)..]);
        switch (word.ToLowerInvariant())
        {
            case "in":
                return SpanOf(rest) is { } delay && delay >= TimeSpan.FromMinutes(1)
                    ? new ParsedWhen(ScheduleKinds.Once, now + delay)
                    : ParsedWhen.Refused("A delay is a minute or more: 'in 30m', 'in 2h', 'in 1d'.");
            case "at":
                return LocalTime(rest, zone, now) is { } once && once > now
                    ? new ParsedWhen(ScheduleKinds.Once, once)
                    : ParsedWhen.Refused("at is a local time to come, 'at 2026-12-05 09:00', or a time of day, 'at 08:00'.");
            case "every":
            {
                var form = EveryForm.Match(text);
                if (SpanOf(form.Groups["span"].Value) is not { } interval || interval < Shortest)
                    return ParsedWhen.Refused("An interval is 5 minutes or more: 'every 15m', 'every 1h', 'every 1d'.");
                if (!form.Groups["first"].Success)
                    return new ParsedWhen(ScheduleKinds.Every, now + interval, (int)interval.TotalSeconds);
                return LocalTime(form.Groups["first"].Value, zone, now) is { } first
                    ? new ParsedWhen(ScheduleKinds.Every, first, (int)interval.TotalSeconds)
                    : ParsedWhen.Refused("The first time is a local time, 'every 1d at 2026-12-05 08:00', or a time of day, 'every 1d at 08:00'.");
            }
        }

        if (CronExpression.Parse(text) is not { } parsed)
            return null;
        if (parsed.Next(now, zone) is not { } next || parsed.Next(next, zone) is not { } after)
            return ParsedWhen.Refused("That cron names no time to come.");
        return after - next < Shortest
            ? ParsedWhen.Refused("A cron fires at most every 5 minutes.")
            : new ParsedWhen(ScheduleKinds.Cron, now, Cron: text);
    }

    private static readonly JsonElement Empty = JsonSerializer.SerializeToElement(new ScheduleCreateArgs(), ScheduleJson.Default.ScheduleCreateArgs);

    internal static bool ValidPattern(string pattern)
    {
        try
        {
            _ = new Regex(pattern, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    // A delay or interval: '30m', '2 hours', '1d'.
    internal static TimeSpan? SpanOf(string? text)
    {
        var m = Duration.Match(text ?? "");
        if (!m.Success || !int.TryParse(m.Groups[1].Value, out var n))
            return null;
        return char.ToLowerInvariant(m.Groups[2].Value[0]) switch
        {
            's' => TimeSpan.FromSeconds(n),
            'm' => TimeSpan.FromMinutes(n),
            'h' => TimeSpan.FromHours(n),
            _ => TimeSpan.FromDays(n),
        };
    }

    // A local time in the person's zone: a full one, or a time of day, the next one to come.
    private static DateTimeOffset? LocalTime(string text, TimeZoneInfo zone, DateTimeOffset now)
    {
        text = text.Trim();
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var stamped)
            && (text.EndsWith('Z') || text.Contains('+') || text.LastIndexOf('-') > 9))
            return stamped;
        if (DateTime.TryParseExact(text, ["yyyy-MM-ddTHH:mm", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-dd HH:mm"],
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
            return new DateTimeOffset(local, zone.GetUtcOffset(local));
        if (TimeOnly.TryParseExact(text, ["HH:mm", "H:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
        {
            var today = TimeZoneInfo.ConvertTime(now, zone).Date.Add(time.ToTimeSpan());
            var candidate = new DateTimeOffset(today, zone.GetUtcOffset(today));
            if (candidate <= now)
            {
                var tomorrow = today.AddDays(1);
                candidate = new DateTimeOffset(tomorrow, zone.GetUtcOffset(tomorrow));
            }

            return candidate;
        }

        return null;
    }

    private static string Local(DateTimeOffset at, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(at, zone).ToString("ddd d MMM h:mm tt", CultureInfo.InvariantCulture);

    private static string Said(ScheduleRunInfo run) => run.Outcome + (run.Detail is { Length: > 0 } d ? $" ({d})" : "");

    // ---- the person's routes ------------------------------------------------------------------

    /// <summary>A conversation's schedules, removed ones included, in the order they were made.</summary>
    public async Task<IReadOnlyList<ScheduleInfo>> OfAsync(
        string plugin, string subject, string conversationId, CancellationToken cancellationToken) =>
        [.. (await _store.ListSchedulesAsync(plugin, ConversationKeys.Of(subject, conversationId), cancellationToken))
            .Select(s => InfoOf(s, conversationId))];

    /// <summary>The lines a conversation's history carries for its schedules that were suspended, in the order they were.</summary>
    internal async Task<IReadOnlyList<(DateTimeOffset At, string Text)>> NoticesAsync(
        string plugin, string subject, string conversationId, CancellationToken cancellationToken) =>
        [.. (await _store.ListSchedulesAsync(plugin, ConversationKeys.Of(subject, conversationId), cancellationToken))
            .SelectMany(s => s.Runs.Where(r => r.Outcome == ScheduleOutcomes.Suspended)
                .Select(r => (r.At, $"The schedule {s.Spec.Title} is suspended: {r.Detail}.")))
            .OrderBy(n => n.At)];

    /// <summary>Every schedule of the person's conversations under the plugin that still stands, soonest first.</summary>
    public async Task<IReadOnlyList<ScheduleInfo>> StandingAsync(string plugin, string subject, CancellationToken cancellationToken) =>
        [.. (await _store.ListSchedulesAsync(plugin, null, cancellationToken))
            .Where(s => s.Spec.Subject == subject && ScheduleTimes.NextDue(s) is not null)
            .Select(s => InfoOf(s, ConversationKeys.IdOf(subject, s.ConversationKey)))
            .OrderBy(s => s.NextAt)];

    /// <summary>Removes a schedule of a conversation; null when the conversation holds no standing one of that id.</summary>
    public async Task<ScheduleInfo?> RemoveAsync(
        string plugin, string subject, string conversationId, string scheduleId, string by, CancellationToken cancellationToken)
    {
        var key = ConversationKeys.Of(subject, conversationId);
        var state = (await _store.ListSchedulesAsync(plugin, key, cancellationToken)).FirstOrDefault(s => s.Spec.Id == scheduleId);
        if (state is null || state.RemovedAt is not null)
            return null;

        await _store.RemoveScheduleAsync(plugin, key, scheduleId, by, _clock.GetUtcNow(), cancellationToken);
        var info = await PublishAsync(plugin, subject, conversationId, scheduleId, cancellationToken);
        Changed?.Invoke();
        return info;
    }

    // Tells the person's surfaces where the conversation's schedules stand; answers the one named.
    private async Task<ScheduleInfo?> PublishAsync(
        string plugin, string subject, string conversationId, string scheduleId, CancellationToken cancellationToken)
    {
        var all = await OfAsync(plugin, subject, conversationId, cancellationToken);
        _events.Publish(plugin, subject, new SchedulesUpdatedEvent { ConversationId = conversationId, Schedules = all });
        return all.FirstOrDefault(s => s.Id == scheduleId);
    }

    internal static ScheduleInfo InfoOf(ScheduleState state, string conversationId)
    {
        var spec = state.Spec;
        return new ScheduleInfo
        {
            Id = spec.Id,
            ConversationId = conversationId,
            Title = spec.Title,
            Prompt = spec.Prompt,
            When = ScheduleTimes.Words(spec),
            Kind = spec.Kind,
            Zone = spec.Zone,
            NextAt = ScheduleTimes.NextDue(state),
            If = spec.If is { } i ? new ScheduleCheckInfo { Tool = i.Tool, Says = i.Says } : null,
            Until = spec.Until is { } u ? new ScheduleCheckInfo { Tool = u.Tool, Says = u.Says } : null,
            CreatedAt = spec.CreatedAt,
            RemovedAt = state.RemovedAt,
            RemovedBy = state.RemovedBy,
            Runs = [.. state.Runs.TakeLast(20).Select(r => new ScheduleRunInfo { Due = r.Due, At = r.At, Outcome = r.Outcome, Detail = r.Detail })],
        };
    }

    // ---- firing -------------------------------------------------------------------------------

    /// <summary>
    /// Fires every schedule of this harness's conversations that is due at <paramref name="now"/>, and answers when the
    /// next one is due. A schedule whose plugin has no profile here waits for it, as does one whose person the harness may not act for; one
    /// whose time passed fires once, late.
    /// </summary>
    internal async Task<DateTimeOffset?> FireDueAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        DateTimeOffset? soonest = null;
        foreach (var state in await _store.ListSchedulesAsync(null, null, cancellationToken))
        {
            if (ScheduleTimes.NextDue(state) is not { } due)
                continue;
            if (due > now)
            {
                soonest = soonest is null || due < soonest ? due : soonest;
                continue;
            }

            try
            {
                await FireAsync(state, due, now, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Could not fire schedule {Schedule} of {Plugin}", state.Spec.Id, state.Plugin);
            }

            if (ScheduleTimes.NextDue(state with { Runs = [.. state.Runs, new(state.Spec.Id, ScheduleTimes.Latest(state.Spec, due, now), now, ScheduleOutcomes.Woke, null)] }) is { } next)
                soonest = soonest is null || next < soonest ? next : soonest;
        }

        return soonest;
    }

    private async Task FireAsync(ScheduleState state, DateTimeOffset due, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var spec = state.Spec;
        // A plugin with no profile here has nothing to start the wake with; it fires once the plugin registers.
        if (_registry.Current(state.Plugin) is not { } registered)
            return;

        var conversationId = ConversationKeys.IdOf(spec.Subject, state.ConversationKey);
        var stands = ScheduleTimes.Latest(spec, due, now);
        var late = now - due > ScheduleTimes.Grace;

        // Nothing runs as a person the harness may not act for. The conversation is told once, and the schedule waits: it
        // fires, late, when the person's access is back.
        if (_access is not null)
        {
            var access = await _access.AccessAsync(state.Plugin, spec.Subject, cancellationToken);
            if (access.State == AgentAccessState.Unknown)
                return;
            if (access.HeldBecause is { } because)
            {
                if (state.Runs.Count == 0 || state.Runs[^1].Outcome != ScheduleOutcomes.Suspended)
                    await RecordAsync(state, conversationId, new ScheduleRun(spec.Id, stands, now, ScheduleOutcomes.Suspended, because), cancellationToken);
                return;
            }
        }
        if (_turns.WakeWaiting(state.Plugin, state.ConversationKey, spec.Id))
        {
            await RecordAsync(state, conversationId, new ScheduleRun(spec.Id, stands, now, ScheduleOutcomes.Skipped, "its last wake still waits"), cancellationToken);
            return;
        }

        _turns.HoldWake(state.Plugin, registered.Hash, conversationId, spec, stands);
        // A wake with a check is told when the plugin posts the check's result.
        if (spec.If is null && spec.Until is null)
            await RecordAsync(state, conversationId, new ScheduleRun(
                spec.Id, stands, now, late ? ScheduleOutcomes.Missed : ScheduleOutcomes.Woke,
                late ? "ran at " + Local(now, ScheduleTimes.ZoneOf(spec)) : null), cancellationToken);
        else
            await RecordAsync(state, conversationId, new ScheduleRun(spec.Id, stands, now, ScheduleOutcomes.Woke, "checking"), cancellationToken);
    }

    private async Task RecordAsync(ScheduleState state, string conversationId, ScheduleRun run, CancellationToken cancellationToken)
    {
        await _store.RecordScheduleRunAsync(state.Plugin, state.ConversationKey, run, cancellationToken);
        await PublishAsync(state.Plugin, state.Spec.Subject, conversationId, state.Spec.Id, cancellationToken);
    }

    // ---- checks -------------------------------------------------------------------------------

    /// <summary>The check the plugin runs before it starts a wake's turn; null when it has none or was already checked.</summary>
    internal async Task<WorkCheck?> CheckOfAsync(string plugin, InboxRow row, CancellationToken cancellationToken)
    {
        if (row.Source is not { Kind: InputSources.Schedule } source)
            return null;
        lock (_checked)
            if (_checked.Contains(row.Id))
                return null;
        var state = (await _store.ListSchedulesAsync(plugin, row.ConversationKey, cancellationToken)).FirstOrDefault(s => s.Spec.Id == source.Id);
        return (state?.Spec.If ?? state?.Spec.Until) is { } check ? new WorkCheck { Tool = check.Tool, Arguments = check.Arguments } : null;
    }

    /// <summary>
    /// Takes what a wake's check answered. An <c>if</c> that matched, or an <c>until</c> that did not, starts the turn;
    /// otherwise the wake leaves the inbox and the schedule records why. A check that failed wakes nobody. Null when the
    /// inbox holds no such wake.
    /// </summary>
    internal async Task<WorkCheckAnswer?> CheckedAsync(string plugin, string inputId, WorkCheckPost post, CancellationToken cancellationToken)
    {
        if (_turns.QueuedInput(plugin, inputId) is not { Row: { Source: { Kind: InputSources.Schedule } source } row })
            return null;
        var state = (await _store.ListSchedulesAsync(plugin, row.ConversationKey, cancellationToken)).FirstOrDefault(s => s.Spec.Id == source.Id);
        if (state?.Spec.If is null && state?.Spec.Until is null)
            return new WorkCheckAnswer { Wake = true };

        var spec = state!.Spec;
        var check = (spec.If ?? spec.Until)!;
        var now = _clock.GetUtcNow();
        var due = state.Runs.Count > 0 ? state.Runs[^1].Due : now;
        var matched = !post.IsError && Matches(check.Matches, post.Text);
        var wake = !post.IsError && (spec.If is not null ? matched : !matched);
        var conversationId = ConversationKeys.IdOf(spec.Subject, row.ConversationKey);
        var said = FirstLine(post.Text);
        var run = post.IsError ? new ScheduleRun(spec.Id, due, now, ScheduleOutcomes.Failed, "the check failed: " + said)
            : wake ? new ScheduleRun(spec.Id, due, now, ScheduleOutcomes.Woke, spec.If is not null ? check.Says : null)
            : spec.If is not null ? new ScheduleRun(spec.Id, due, now, ScheduleOutcomes.Skipped, said)
            : new ScheduleRun(spec.Id, due, now, ScheduleOutcomes.Ended, check.Says);

        if (wake)
            lock (_checked)
                _checked.Add(inputId);
        else
            _turns.CancelInput(plugin, row.Subject, conversationId, inputId);
        await RecordAsync(state, conversationId, run, cancellationToken);
        if (run.Outcome == ScheduleOutcomes.Ended)
            Changed?.Invoke();
        return new WorkCheckAnswer { Wake = wake };
    }

    /// <summary>
    /// Records that a wake waiting in the inbox cannot start because the person cannot be acted for. The wake stays; the
    /// schedule says so once.
    /// </summary>
    internal async Task SuspendWakeAsync(string plugin, string inputId, AgentAccess access, CancellationToken cancellationToken)
    {
        if (access.HeldBecause is not { } because
            || _turns.QueuedInput(plugin, inputId) is not { Row: { Source: { Kind: InputSources.Schedule } source } row })
            return;

        var state = (await _store.ListSchedulesAsync(plugin, row.ConversationKey, cancellationToken)).FirstOrDefault(s => s.Spec.Id == source.Id);
        if (state is null || (state.Runs.Count > 0 && state.Runs[^1].Outcome == ScheduleOutcomes.Suspended))
            return;

        var now = _clock.GetUtcNow();
        var due = state.Runs.Count > 0 ? state.Runs[^1].Due : now;
        await RecordAsync(state, ConversationKeys.IdOf(state.Spec.Subject, row.ConversationKey),
            new ScheduleRun(state.Spec.Id, due, now, ScheduleOutcomes.Suspended, because), cancellationToken);
    }

    private static bool Matches(string pattern, string text)
    {
        try
        {
            return Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(200));
        }
        catch (Exception ex) when (ex is ArgumentException or RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static string FirstLine(string text)
    {
        var line = text.Split('\n', 2)[0].Trim();
        return line.Length > 120 ? line[..119] + "…" : line;
    }
}
