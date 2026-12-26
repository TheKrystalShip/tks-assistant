using System.Globalization;

using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Agent.Memory;

/// <summary>
/// The names a deployment's catalog gives the two memory tools: what the model is offered and calls them by,
/// and so what a result pointing at the other has to say.
/// </summary>
public sealed record MemoryToolNames(string Remember, string Forget);

/// <summary>One change a memory tool made: a line saved, or a line removed.</summary>
/// <param name="Remembered">Whether the line was saved (otherwise removed).</param>
/// <param name="Key">The key the line is filed under.</param>
/// <param name="Text">The line.</param>
/// <param name="Source">Where the change came from: the message or result that showed the line, or told the assistant to drop it.</param>
public sealed record MemoryChange(bool Remembered, string Key, string Text, MemorySource? Source = null);

/// <summary>
/// Durable memory as the model writes it: <c>remember</c> saves a line of free text, <c>forget</c> removes the
/// line holding some text. Keyed to the owner the turn runs for (<see cref="MemoryOwner"/>), never to one
/// conversation. A line the model saves is one every turn reads in the memory block.
/// </summary>
/// <remarks>
/// <para>
/// <b>The model writes no key and no kind.</b> A line is what it would tell someone else ("Their sister Ana's
/// birthday is 2 May"), dated by the harness with the day it was saved, so a line that says "until Friday" can
/// still be read later. A key the model has to invent is a key it gets wrong.
/// </para>
/// <para>
/// <b>Nothing is dropped to make room.</b> The memory has no cap: past the block's share of the window a line leaves the
/// block and stays findable by <c>recall</c>.
/// </para>
/// <para>
/// <b>None of them takes an owner.</b> It is ambient for the turn, derived from the conversation by the host.
/// An owner the model could name is one it could get wrong, and getting it wrong writes into somebody else's
/// memory.
/// </para>
/// </remarks>
/// <param name="memories">The store a person's memory lives in.</param>
/// <param name="finder">What finds the lines nearest the words <c>forget</c> was given, when no line holds them.</param>
/// <param name="options">The bounds a memory is written within.</param>
/// <param name="plugin">The plugin these tools run for, recorded on every line they write.</param>
/// <param name="clock">What a line is dated by; the system's clock when none is given.</param>
/// <param name="conversation">The conversation they run in, by its key in the store, recorded on every line they write; null when the host names none.</param>
public sealed class MemoryTools(
    IMemoryStore memories, IMemoryFinder finder, MemoryOptions options, string plugin, TimeProvider? clock = null, string? conversation = null)
{
    // A turn whose conversation resolved to nothing has no owner, and the only safe reading of that is "no
    // memory", never a namespace shared by everyone in the same position.
    private static bool TryOwner(out string owner, out string refusal)
    {
        owner = MemoryOwner.Key ?? string.Empty;
        refusal = owner.Length > 0
            ? string.Empty
            : "Error: this conversation has no memory attached to it, so nothing can be saved here. "
            + "Answer from what is in front of you and do not offer to remember anything.";
        return owner.Length > 0;
    }

    /// <summary>Saves one line so later conversations start knowing it.</summary>
    public Task<ToolOutput> RememberAsync(LlmToolCall call, MemoryToolNames names, CancellationToken cancellationToken = default) =>
        RememberAsync(call, names, null, null, cancellationToken);

    /// <summary>
    /// Saves one line so later conversations start knowing it, recorded with <paramref name="source"/> when one is given;
    /// <paramref name="wrote"/> is told of the line once it is saved.
    /// </summary>
    public async Task<ToolOutput> RememberAsync(
        LlmToolCall call, MemoryToolNames names, MemorySource? source, Action<MemoryChange>? wrote,
        CancellationToken cancellationToken = default)
    {
        if (!TryOwner(out var owner, out var refusal))
            return refusal;

        var text = Line(call.Arg("text"));
        if (text.Length == 0)
            return $"Error: {names.Remember} needs text: the thing to keep, as a short sentence about the person.";
        if (text.Length > options.MaxSummaryLength)
            return $"Error: that is {text.Length} characters and a saved line is at most {options.MaxSummaryLength}. "
                 + "Save the fact itself, shorter.";

        var standing = await OwnLinesAsync(owner, cancellationToken);
        // A line whose last day has passed is history: what it says may hold again, and is then saved anew.
        var now = (clock ?? TimeProvider.System).GetUtcNow();
        if (standing.FirstOrDefault(m => Same(m.Summary, text) && !m.ExpiredOn(DateOnly.FromDateTime(now.UtcDateTime))) is { } known)
            return $"Already saved: {known.Summary} (key {known.Key})";

        // What forget and the plugin's surfaces take a line out by.
        var memory = new MemoryRecord(
            "m" + Guid.NewGuid().ToString("N")[..16], text, string.Empty, now, conversation ?? owner, plugin, source);
        if (!await memories.WriteAsync(owner, memory, cancellationToken))
            return "Error: the line could not be saved.";

        wrote?.Invoke(new MemoryChange(true, memory.Key, text, source));
        return ToolOutput.Card(
            $"Saved: {text}",
            new MemoryCard { Action = MemoryCard.Remembered, Key = memory.Key, Summary = text },
            MemoryCardJsonContext.Default.MemoryCard);
    }

    /// <summary>Removes the line holding some text. None or several lines holding it list what there is.</summary>
    public Task<ToolOutput> ForgetAsync(LlmToolCall call, MemoryToolNames names, CancellationToken cancellationToken = default) =>
        ForgetAsync(call, names, null, null, cancellationToken);

    /// <summary>
    /// Removes the line holding some text, and tells <paramref name="wrote"/> of the line once it is removed, with
    /// <paramref name="source"/> as what showed it was wrong. <paramref name="tidies"/> is asked with the line once it is known: whether it is taken
    /// out because it no longer holds, with nobody asking for it (<see cref="IMemoryStore.TidyAsync"/>).
    /// </summary>
    public async Task<ToolOutput> ForgetAsync(
        LlmToolCall call, MemoryToolNames names, MemorySource? source, Action<MemoryChange>? wrote,
        CancellationToken cancellationToken = default, Func<string, Task<bool>>? tidies = null)
    {
        if (!TryOwner(out var owner, out var refusal))
            return refusal;

        var text = Line(call.Arg("text"));
        if (text.Length == 0)
            return $"Error: {names.Forget} needs text: words from the saved line to remove.";

        var standing = await OwnLinesAsync(owner, cancellationToken);
        // A key from a recall's listing names its entry exactly; otherwise the words name the line that holds them.
        var matching = standing.FirstOrDefault(m => string.Equals(m.Key, text, StringComparison.Ordinal)) is { } keyed
            ? [keyed]
            : standing.Where(m => Line(m.Summary).Contains(text, StringComparison.OrdinalIgnoreCase)).ToList();

        // The person asks for what a review took out before, too: the memory holds it no more, and where it was said it is still found.
        async Task<IReadOnlyList<ReviewedMemory>> TidiedAsync() =>
            tidies is null ? await memories.ForgetTidiedAsync(owner, plugin, text, cancellationToken) : [];

        if (matching.Count == 1 && await (tidies is not null && await tidies(matching[0].Summary)
                ? memories.TidyAsync(owner, plugin, matching[0].Key, cancellationToken)
                : memories.ForgetAsync(owner, plugin, matching[0].Key, conversation is null ? null : new MemoryOrigin(conversation, source), cancellationToken)))
        {
            wrote?.Invoke(new MemoryChange(false, matching[0].Key, matching[0].Summary, source));
            return Forgotten([new ReviewedMemory(matching[0].Summary, Key: matching[0].Key), .. await TidiedAsync()]);
        }

        if (matching.Count == 0 && await TidiedAsync() is { Count: > 0 } gone)
            return Forgotten(gone);

        if (standing.Count == 0)
            return "Nothing is saved, so there is nothing to forget.";

        // The memory has no cap, so what is listed is a few lines: those nearest the words, else the newest.
        IReadOnlyList<MemoryRecord> among = matching.Count > 1
            ? matching
            : [.. (await finder.FindAsync(new MemoryFind(owner, plugin, text, MemorySearchCallers.Forget, ListedLines), cancellationToken)).Select(m => m.Memory)];
        var nearest = among.Count > 0;
        if (!nearest)
            among = standing;
        return (matching.Count > 1
                ? $"Several saved lines hold \"{text}\". Call {names.Forget} with more of the one to remove, or its key:\n"
                : $"No saved line holds \"{text}\". The {(nearest ? "nearest" : "newest")} saved lines:\n")
            + string.Join("\n", among.Take(ListedLines).Select(m => $"- {m.Summary} (key {m.Key})"));
    }

    private static ToolOutput Forgotten(IReadOnlyList<ReviewedMemory> lines)
    {
        var said = string.Join("; ", lines.Select(l => l.Text).Distinct(StringComparer.Ordinal));
        return ToolOutput.Card(
            $"Forgotten: {said}", new MemoryCard { Action = MemoryCard.Forgotten, Key = lines[0].Key, Summary = said }, MemoryCardJsonContext.Default.MemoryCard);
    }

    /// <summary>The most lines a forget that matched none or several lists.</summary>
    private const int ListedLines = 10;

    // An agent reads and writes only the lines its own id wrote.
    private async Task<IReadOnlyList<MemoryRecord>> OwnLinesAsync(string owner, CancellationToken cancellationToken) =>
        [.. await memories.ListAsync(owner, plugin, cancellationToken)];

    private static string Line(string? text) =>
        string.Join(' ', (text ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static bool Same(string a, string b) =>
        string.Equals(Line(a).TrimEnd('.'), Line(b).TrimEnd('.'), StringComparison.OrdinalIgnoreCase);
}
