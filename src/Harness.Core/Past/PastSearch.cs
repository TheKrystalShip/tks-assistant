using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Embedding;
using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Past;

/// <summary>Whose past conversations a turn searches, and from where.</summary>
/// <param name="Plugin">The agent.</param>
/// <param name="Subject">The person.</param>
/// <param name="Person">What the person is called in an excerpt.</param>
/// <param name="Conversation">The conversation at hand, by its key in the store; nothing of it is found.</param>
/// <param name="Family">The prompt family of the turn, whose slot a reading leaves alone.</param>
/// <param name="Zone">The zone the turn's days are in.</param>
internal sealed record PastScope(string Plugin, string Subject, string Person, string Conversation, string Family, TimeZoneInfo Zone);

/// <summary>
/// The search of a person's past conversations. On each message of theirs the engine is asked (<see cref="PastIndex"/>); when the nearest
/// turn reaches the gate measured for the embedding model, the main model reads the best matches in a short request of its own and names
/// those that answer, at most three, or none, and those stand beside the message. The model searches with <c>search_conversations</c> too
/// (<see cref="PastTurns"/>).
/// </summary>
/// <remarks>
/// <para>
/// The engine alone cannot say that nothing answers: a question whose answer was never given has a nearest turn like any other. A model that
/// reads the matches can, and it knows the newest excerpt where a thing changed. The gate only spares the reading for a message that is
/// near nothing.
/// </para>
/// <para>
/// The reading runs in a slot nobody talks in, and a turn waits for it no longer than <see cref="PastOptions.ReadingTimeout"/>. With no such
/// slot, no gate or no answer in time the turn goes on without it, and the model still has the tool. Nothing that goes wrong here ends
/// a turn.
/// </para>
/// </remarks>
internal sealed partial class PastSearch(
    PastIndex index, EmbeddingEngine engine, IBackendScheduler scheduler, IConversationStore conversations, ILlmContextWindow window,
    IOptions<HarnessOptions> options, TimeProvider clock, ILogger<PastSearch> logger)
{
    /// <summary>How many matches are read, and how many the tool lists.</summary>
    private const int Matches = 10;

    /// <summary>The most turns put beside a message.</summary>
    private const int MostBeside = 3;

    /// <summary>The most characters an excerpt keeps of what either said.</summary>
    internal const int ExcerptChars = 600;

    /// <summary>The most characters of a message its reading holds: past them it is pasted text, and the reading's window is a slot's.</summary>
    private const int MessageChars = 2_000;

    private readonly PastOptions _options = options.Value.PastConversations;

    /// <summary>
    /// What a turn has of the past: the tool, when the person's conversations are searched, and with <paramref name="message"/> the turns
    /// that answer it.
    /// </summary>
    /// <param name="message">The person's message the turn begins with; null for a turn that begins with none.</param>
    /// <param name="replayed">The turns the conversation replays, whose own quotations the model still reads.</param>
    /// <param name="resumed">The unfinished turn this one goes on with, which keeps what stood beside its message.</param>
    public async Task<PastTurns> BeginAsync(
        PastScope scope, string? message, IReadOnlyList<ConversationTurnRecord> replayed, ConversationTurnRecord? resumed,
        CancellationToken cancellationToken)
    {
        try
        {
            return await BeginSearchAsync(scope, message, replayed, resumed, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Past conversations of {Agent} could not be searched, and the turn goes on without them", scope.Plugin);
            // The tool stays, so that what is above the message does not change for one turn; a call of it says that it fails.
            return new PastTurns(this, scope, message ?? "", [], [], offered: true);
        }
    }

    private async Task<PastTurns> BeginSearchAsync(
        PastScope scope, string? message, IReadOnlyList<ConversationTurnRecord> replayed, ConversationTurnRecord? resumed,
        CancellationToken cancellationToken)
    {
        if (!IsOn(scope))
            return None(scope);
        if (resumed is not null)
        {
            // Its message is written anew, with those of the turns that may still be found.
            var shown = index.Standing(scope.Plugin, scope.Subject, [.. TurnFacts.ShownIn(resumed)]);
            return new PastTurns(
                this, scope, resumed.UserPrompt, [.. (resumed.PastFound ?? []).SelectMany(p => shown.Where(t => t.Id == p.RecordId))], shown, offered: true);
        }

        var beside = _options.Reading && !string.IsNullOrWhiteSpace(message)
            ? await BesideAsync(scope, message, [.. replayed.SelectMany(TurnFacts.ShownIn)], cancellationToken)
            : [];
        return new PastTurns(this, scope, message ?? "", beside, beside, offered: true);
    }

    /// <summary>What a turn has that searches nothing.</summary>
    public PastTurns None(PastScope scope) => new(this, scope, "", [], [], offered: false);

    /// <summary>Whether the person's past conversations with the agent are searched now.</summary>
    internal bool IsOn(PastScope scope) => index.IsOn(scope.Plugin, scope.Subject);

    /// <summary>Whether conversations of theirs are still to be read, so that a search may miss what they hold.</summary>
    internal bool IsReading(PastScope scope) => index.IsReading(scope.Plugin, scope.Subject);

    private async Task<IReadOnlyList<SaidTurn>> BesideAsync(
        PastScope scope, string message, HashSet<long> quoted, CancellationToken cancellationToken)
    {
        var (gate, found) = await FindAsync(scope, HostSearchCallers.Message, message, null, null, cancellationToken);
        if (!gate || found.All(t => quoted.Contains(t.Id)))
            return [];

        var started = clock.GetTimestamp();
        // In the order of time, so what is newer stands lower.
        List<SaidTurn> read = [.. found.OrderBy(t => t.At).ThenBy(t => t.Id)];
        var answer = await scheduler.ChatAsideAsync(
            scope.Family, [LlmMessage.User(Reading(read, message, scope))], new LlmRequestOptions { Think = false, WithoutThinking = true, MaxTokens = 32 },
            _options.SlotQuiet, _options.ReadingTimeout, cancellationToken);
        // What the conversation quotes already is read with the rest, so that an older turn does not pass for the newest, and is not quoted again.
        List<SaidTurn> picked = answer is null ? [] : [.. Named(answer.Content ?? "", read).Where(t => !quoted.Contains(t.Id))];
        // One that was taken back while it was read is not shown.
        var standing = index.Standing(scope.Plugin, scope.Subject, [.. picked.Select(t => t.Id)]).Select(t => t.Id).ToHashSet();
        picked.RemoveAll(t => !standing.Contains(t.Id));
        logger.LogInformation(
            "Past conversations of {Agent}: {Matches} matches, {Reading}, {Milliseconds:0} ms", scope.Plugin, read.Count,
            answer is null ? "not read, with no slot free or no answer in time" : $"{picked.Count} answer the message", clock.GetElapsedTime(started).TotalMilliseconds);
        return picked;
    }

    /// <summary>The turns that hold what <paramref name="text"/> says, best first, and whether the nearest reached the gate.</summary>
    internal async Task<(bool Gate, IReadOnlyList<SaidTurn> Turns)> FindAsync(
        PastScope scope, string caller, string text, DateTimeOffset? from, DateTimeOffset? until, CancellationToken cancellationToken)
    {
        var found = await engine.SearchItemsAsync(
            new HostSearchRequest(ItemKinds.ConversationTurn, caller, new ItemOwner(scope.Subject, scope.Plugin), text, Matches)
            {
                AsideSubject = scope.Conversation,
                // The turns a branch inherits are in front of the model, though they belong to another conversation.
                Shown = [.. (await InheritedAsync(scope, cancellationToken)).Select(PastIndex.KeyOf)],
                From = from,
                Until = until,
            },
            cancellationToken);
        var standing = index.Standing(scope.Plugin, scope.Subject, [.. found.Hits.Select(h => long.Parse(h.Key, CultureInfo.InvariantCulture))])
            .ToDictionary(t => t.Id);
        return (found.PastGate,
            [.. found.Hits.Select(h => standing.GetValueOrDefault(long.Parse(h.Key, CultureInfo.InvariantCulture)) is { } turn ? turn with { Matched = h.Excerpt } : null)
                .OfType<SaidTurn>()]);
    }

    private async Task<IReadOnlyList<long>> InheritedAsync(PastScope scope, CancellationToken cancellationToken) =>
        await conversations.GetBranchSourceAsync(scope.Plugin, scope.Conversation, cancellationToken) is null
            ? []
            : [.. (await conversations.GetHistoryAsync(scope.Plugin, scope.Conversation, cancellationToken))
                .Where(e => e.Turn is { } turn && turn.ConversationId != scope.Conversation).Select(e => e.Id)];

    /// <summary>The turns said before and after <paramref name="id"/> in its conversation, and itself, oldest first; none when it may not be read.</summary>
    internal IReadOnlyList<SaidTurn> Around(PastScope scope, long id) => index.Around(scope.Plugin, scope.Subject, id);

    /// <summary>What a result may hold, in characters.</summary>
    internal async Task<int> BudgetAsync(CancellationToken cancellationToken)
    {
        // The share recall has, by the same estimate of a token's characters and the same window before the server told one.
        var known = await window.GetAsync(cancellationToken);
        return (int)((known > 0 ? known : 4096) * options.Value.RecallShare * 3.5);
    }

    /// <summary>The past turns <paramref name="found"/> names, as a surface shows them.</summary>
    public IReadOnlyList<Agent.Contracts.PastTurn> Shown(string plugin, string subject, IReadOnlyList<PastTurnRecord>? found)
    {
        try
        {
            return index.Shown(plugin, subject, found);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The past conversations of {Agent} an answer drew on could not be named", plugin);
            return [];
        }
    }

    /// <summary>Notes a call of the tool that went wrong.</summary>
    internal void Failed(PastScope scope, Exception ex) => logger.LogWarning(ex, "A search of the past conversations of {Agent} failed", scope.Plugin);

    /// <summary>A turn as it is quoted: what each said within <see cref="ExcerptChars"/>, and where the match lies further on, that part of it.</summary>
    internal static PastExcerpt ExcerptOf(SaidTurn turn, TimeZoneInfo zone) =>
        new(turn.Id, TimeZoneInfo.ConvertTime(turn.At, zone), Part(turn.Said, turn.Matched), Part(turn.Reply, turn.Matched));

    internal static string Part(string text, string matched)
    {
        if (text.Length <= ExcerptChars)
            return text;
        // The passage the search matched, as far as it is one run of this text: its longest line.
        var line = matched.Split('…', '\n').Select(l => l.Trim()).MaxBy(l => l.Length) ?? "";
        var at = line.Length == 0 ? -1 : text.IndexOf(line, StringComparison.Ordinal);
        if (at < 0 || at + Math.Min(line.Length, ExcerptChars / 2) <= ExcerptChars)
            return Cut(text, ExcerptChars);
        // From the first word that begins shortly before the match, or, in a text without blanks, from shortly before it.
        var start = Math.Max(0, Math.Min(at - 60, text.Length - ExcerptChars));
        if (text.IndexOf(' ', start, at - start) is >= 0 and var blank)
            start = blank + 1;
        else if (char.IsLowSurrogate(text[start]))
            start++;
        return "…" + Cut(text[start..], ExcerptChars);
    }

    /// <summary>The first <paramref name="most"/> characters of a text, none of them half of one, and a mark where it goes on.</summary>
    internal static string Cut(string text, int most) =>
        text.Length <= most ? text : text[..(char.IsHighSurrogate(text[most - 1]) ? most - 1 : most)].TrimEnd() + "…";

    private string Reading(IReadOnlyList<SaidTurn> turns, string message, PastScope scope)
    {
        var text = new StringBuilder()
            .Append(CultureInfo.InvariantCulture, $"Below are excerpts of past conversations between {scope.Person} and their assistant, found by a search, each with its number and its day. ")
            .Append(CultureInfo.InvariantCulture, $"Say which excerpts answer the question {scope.Person} asks now.\n\n")
            .Append("- An excerpt answers when it holds the very thing they ask for. One that is only about the same subject does not.\n")
            .Append("- When a thing changed over time and they ask how it is now or ended up, the newest excerpt that says so answers.\n")
            .Append("- Reply with the numbers alone, the best first, at most three, such as: 4, 11\n")
            .Append("- When no excerpt answers, reply: none\n\n");
        for (var i = 0; i < turns.Count; i++)
        {
            var excerpt = ExcerptOf(turns[i], scope.Zone);
            text.Append(CultureInfo.InvariantCulture, $"[{i + 1}] {excerpt.At:dddd d MMMM yyyy}\n{scope.Person}: {excerpt.Said}\n");
            if (excerpt.Reply.Length > 0)
                text.Append("Assistant: ").Append(excerpt.Reply).Append('\n');
            text.Append('\n');
        }

        var today = TimeZoneInfo.ConvertTime(clock.GetUtcNow(), scope.Zone);
        return text.Append(CultureInfo.InvariantCulture, $"Today is {today:dddd d MMMM yyyy}. {scope.Person} asks: {Cut(message, MessageChars)}").ToString();
    }

    /// <summary>
    /// The turns a reading's reply names by number, best first, each once: the numbers it puts in brackets, as the excerpts have them, or
    /// those it begins with. Any other figure is one of what the excerpts say.
    /// </summary>
    internal static IReadOnlyList<SaidTurn> Named(string reply, IReadOnlyList<SaidTurn> read)
    {
        var numbers = Bracketed().Matches(reply).Select(m => m.Groups["n"].Value).ToList();
        if (numbers.Count == 0)
            numbers = [.. Leading().Match(reply).Groups["n"].Captures.Select(c => c.Value)];
        return [.. numbers.Select(n => int.Parse(n, CultureInfo.InvariantCulture)).Where(n => n >= 1 && n <= read.Count).Distinct().Take(MostBeside).Select(n => read[n - 1])];
    }

    [GeneratedRegex(@"\[(?<n>\d{1,3})\]")]
    private static partial Regex Bracketed();

    [GeneratedRegex(@"^\W*(?:(?:excerpts?|numbers?)\W+)?(?<n>\d{1,3})\b(?:\s*(?:,|and|&|\n)\s*(?<n>\d{1,3})\b)*", RegexOptions.IgnoreCase)]
    private static partial Regex Leading();
}
