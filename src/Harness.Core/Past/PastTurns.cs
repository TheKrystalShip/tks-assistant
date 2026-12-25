using System.Globalization;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Embedding;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Past;

/// <summary>A turn of a past conversation as the store holds it now, and the passage of it a search matched.</summary>
internal sealed record SaidTurn(long Id, string ConversationId, DateTimeOffset At, string Said, string Reply)
{
    public string Matched { get; init; } = "";
}

/// <summary>
/// What one turn has of the person's past conversations: the turns that stand beside its message, the tool <c>search_conversations</c>, and
/// which of the turns either showed the reply drew on.
/// </summary>
/// <param name="message">The person's message, whose own words show nothing of what the reply drew on.</param>
/// <param name="beside">The turns beside the message, best first.</param>
/// <param name="shown">Every turn the model reads so far.</param>
/// <param name="offered">Whether the turn has the tool: the harness searches past conversations, the person has not switched it off, and it is no sub-agent's.</param>
internal sealed class PastTurns(
    PastSearch search, PastScope scope, string message, IReadOnlyList<SaidTurn> beside, IReadOnlyList<SaidTurn> shown, bool offered)
{
    /// <summary>The most conversations named under a reply.</summary>
    private const int MostNamed = 3;

    // For the cards.
    private readonly Dictionary<long, SaidTurn> _shown = shown.ToDictionary(t => t.Id);
    // Those the model picked when it read the matches.
    private readonly HashSet<long> _picked = [.. beside.Select(t => t.Id)];
    private readonly Lock _gate = new();

    /// <summary>The definition of <c>search_conversations</c> for an agent with the person's memory or without it.</summary>
    public static LlmToolDefinition Definition(bool memory) => memory ? WithMemory : WithoutMemory;

    private static readonly LlmToolDefinition WithMemory = Define("that <memory> does not show"), WithoutMemory = Define("in another conversation");

    private static LlmToolDefinition Define(string where) => new(
        new Tool(BaseTools.SearchConversations),
        "Searches what the person and you said in past conversations, by words and by meaning.\n"
        + $"- Use when they ask about something they told you or you told them before {where}.\n"
        + "- Give words it would hold.",
        [
            new LlmToolParameter("query", "Words that were said, or what it was about."),
            new LlmToolParameter("from", "The first day to look in, as 2026-05-01, when they name a time. Leave it out otherwise.", Required: false),
            new LlmToolParameter("to", "The last day to look in, as 2026-05-31, when they name a time. Leave it out otherwise.", Required: false),
            new LlmToolParameter("around", "The number of a turn an earlier search listed, to read what was said before and after it. Leave it out to search.",
                Required: false, Type: "integer"),
        ])
    {
        // The tool sizes its own result by the window; this only keeps the harness's default cut from applying.
        ResultLimit = 64_000,
        Title = "Look through past conversations for \"{query}\"",
        Kind = ToolClasses.Read,
    };

    /// <summary>Whether the turn has the tool.</summary>
    public bool Offered => offered;

    /// <summary>The turns beside the message, best first, as the turn is recorded with.</summary>
    public IReadOnlyList<PastTurnRecord> Found { get; } = [.. beside.Select(RecordOf)];

    /// <summary>The section of the reminder that quotes them; null when none answers the message.</summary>
    public string? Section => beside.Count == 0 ? null : PastQuotes.BesideMessage(beside.Select(t => PastSearch.ExcerptOf(t, scope.Zone)), scope.Person);

    /// <summary>The turns as a surface shows them: one that was forgotten while the reply was written is not among them.</summary>
    public IReadOnlyList<Agent.Contracts.PastTurn> Shown(IReadOnlyList<PastTurnRecord> records) => search.Shown(scope.Plugin, scope.Subject, records);

    /// <summary>The turns <paramref name="reply"/> drew on, best first, one for a conversation (<see cref="PastCards"/>).</summary>
    public IReadOnlyList<PastTurnRecord> DrawnOn(string reply)
    {
        List<SaidTurn> read;
        lock (_gate)
            read = [.. _shown.Values];
        return [.. PastCards.DrawnOn(reply, message, [.. read.Select(t => ($"{t.Said}\n{t.Reply}", _picked.Contains(t.Id)))])
            .Select(i => read[i]).DistinctBy(t => t.ConversationId, StringComparer.Ordinal).Take(MostNamed).Select(RecordOf)];
    }

    /// <summary>Runs a call of the tool; one that goes wrong is answered as that.</summary>
    public async Task<ToolOutput> RunAsync(LlmToolCall call, CancellationToken cancellationToken)
    {
        try
        {
            return await SearchAsync(call, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            search.Failed(scope, ex);
            return ToolOutput.Failure("The past conversations could not be searched now. Say so, and answer from what you have.");
        }
    }

    private async Task<ToolOutput> SearchAsync(LlmToolCall call, CancellationToken cancellationToken)
    {
        // The switch may have gone off while the turn runs.
        if (!search.IsOn(scope))
            return ToolOutput.Failure("The person has switched off the search of past conversations.");
        if (!offered)
            return ToolOutput.Failure("Past conversations are searched by the assistant that asked for this work, not here.");
        // No turn has the number 0, which a call that means to search fills in.
        if (call.GetInt("around") is > 0 and var id)
            return await AroundAsync(id, cancellationToken);

        var query = (call.Arg("query") ?? "").Trim();
        if (query.Length == 0)
            return ToolOutput.Failure($"{BaseTools.SearchConversations} needs query: words that were said, or what it was about.");
        var (from, to) = (Day(call.Arg("from")), Day(call.Arg("to")));
        if (from is { Said: true, Read: null } || to is { Said: true, Read: null })
            return ToolOutput.Failure("from and to are days, written as 2026-05-01.");
        if (from.Read > to.Read)
            return ToolOutput.Failure("from is a later day than to.");

        var turns = (await search.FindAsync(
            scope, HostSearchCallers.Recall, query, Start(from.Read), End(to.Read), cancellationToken)).Turns;
        if (turns.Count == 0)
            return new ToolOutput(
                search.IsReading(scope)
                    ? $"Nothing was found for \"{query}\" yet: older conversations are still being read. Say that you do not find it now and may later."
                    : $"Nothing said in past conversations answers \"{query}\". Say that you do not find it.");

        var budget = await search.BudgetAsync(cancellationToken);
        PastExcerpt Excerpt(SaidTurn turn) => Within(PastSearch.ExcerptOf(turn, scope.Zone), budget);
        var listed = new List<SaidTurn>();
        var left = budget;
        foreach (var turn in turns)
        {
            // The best come first here and stand in the order of time in the result, so what does not fit is the least of them.
            left -= Size(Excerpt(turn));
            if (listed.Count > 0 && left < 0)
                break;
            listed.Add(turn);
        }

        return Quote(listed, Excerpt);
    }

    // The turn whole and, while they fit, the turns next to it, first the one before.
    private async Task<ToolOutput> AroundAsync(long id, CancellationToken cancellationToken)
    {
        var turns = search.Around(scope, id);
        var at = turns.ToList().FindIndex(t => t.Id == id);
        if (at < 0)
            return ToolOutput.Failure("No past conversation has that turn. Search with a query, and give the number of a turn it lists.");

        var budget = await search.BudgetAsync(cancellationToken);
        PastExcerpt Whole(SaidTurn turn) => Within(new(turn.Id, TimeZoneInfo.ConvertTime(turn.At, scope.Zone), turn.Said, turn.Reply), budget);
        int Size(int i) => this.Size(Whole(turns[i]));
        var (first, last) = (at, at);
        var left = budget - Size(at);
        for (var (before, after) = (true, true); before || after;)
        {
            if (before && (before = first > 0 && Size(first - 1) <= left))
                left -= Size(--first);
            if (after && (after = last < turns.Count - 1 && Size(last + 1) <= left))
                left -= Size(++last);
        }

        return Quote([.. turns.Skip(first).Take(last - first + 1)], Whole);
    }

    // What either said, cut to its half of a result: one turn never takes more than a result may hold.
    private static PastExcerpt Within(PastExcerpt turn, int budget) => turn with { Said = Half(turn.Said, budget), Reply = Half(turn.Reply, budget) };

    private static string Half(string text, int budget) => PastSearch.Cut(text, TokenEstimate.CharactersWithin(text, budget / 2));

    private int Size(PastExcerpt turn) => TokenEstimate.Of(PastQuotes.Of(turn, scope.Person));

    private ToolOutput Quote(IReadOnlyList<SaidTurn> turns, Func<SaidTurn, PastExcerpt> excerpt)
    {
        lock (_gate)
            foreach (var turn in turns)
                _shown[turn.Id] = turn;
        // The nearest turns come back whether they answer or not, so their number says nothing to a person beside the call.
        return new ToolOutput(PastQuotes.Quoted(turns.Select(excerpt), scope.Person));
    }

    private static PastTurnRecord RecordOf(SaidTurn turn) => new(turn.ConversationId, turn.Id, turn.At);

    // When a day begins where the person is, and the one after it, which a last day ends with. The first and the last year there is
    // are how a call writes that it names no day.
    private DateTimeOffset? Start(DateOnly? day) =>
        day is { Year: > 1 and < 9999 } on ? new DateTimeOffset(on.ToDateTime(TimeOnly.MinValue), scope.Zone.GetUtcOffset(on.ToDateTime(TimeOnly.MinValue))) : null;

    private DateTimeOffset? End(DateOnly? day) => day is { Year: > 1 and < 9999 } on ? Start(on.AddDays(1)) : null;

    private static (bool Said, DateOnly? Read) Day(string? said) =>
        string.IsNullOrWhiteSpace(said) ? (false, null)
        : DateOnly.TryParseExact(said.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? (true, day) : (true, null);
}
