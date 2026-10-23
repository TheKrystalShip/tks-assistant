using System.Globalization;

using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Agent.Memory;

/// <summary>
/// The names a deployment's catalog gives the three memory tools — what the model is offered and calls
/// them by, and so what a refusal pointing at another of them has to say.
/// </summary>
public sealed record MemoryToolNames(string Remember, string Forget, string Recall);

/// <summary>
/// Durable memory as the model writes and reads it: <c>remember</c>, <c>forget</c> and <c>recall</c>,
/// keyed to the owner the turn runs for (<see cref="MemoryOwner"/>) rather than to any one conversation.
/// </summary>
/// <remarks>
/// <para>
/// <b>Three tools rather than one verb-enum tool</b>, because they are three different acts on the
/// store and a mistaken verb on a single tool would forget what it was asked to record.
/// </para>
/// <para>
/// <b>None of them takes an owner.</b> It is ambient for the turn, derived from the conversation by the
/// host. An owner the model could name is one it could get wrong, and getting it wrong writes into
/// somebody else's memory.
/// </para>
/// <para>
/// <b>Every refusal names the way forward.</b> A refusal that does not gets the identical call re-sent,
/// and a memory the model believes it stored and did not is worse than one it knows it could not store,
/// because only the second one gets said out loud.
/// </para>
/// <para>
/// Offered, never imposed: a host composes these into its dispatcher under the capabilities named here,
/// and its catalog decides whether its model is handed them and what they are called.
/// </para>
/// </remarks>
/// <param name="memories">The store a person's memory lives in.</param>
/// <param name="options">The bounds a memory is written within.</param>
/// <param name="plugin">The plugin these tools run for, recorded on every memory they write.</param>
public sealed class MemoryTools(IMemoryStore memories, MemoryOptions options, string plugin)
{
    /// <summary>The capability <c>remember</c> implements.</summary>
    public const string WriteCapability = "memory.write";

    /// <summary>The capability <c>forget</c> implements.</summary>
    public const string ForgetCapability = "memory.forget";

    /// <summary>The capability <c>recall</c> implements.</summary>
    public const string ReadCapability = "memory.read";

    /// <summary>
    /// The owner whose memory this turn may touch, or a refusal explaining that there is none.
    /// </summary>
    /// <remarks>
    /// A turn whose conversation resolved to nothing has no owner, and the only safe reading of that is
    /// "no memory", never a namespace shared by everyone in the same position. The refusal names what
    /// cannot be done rather than reporting an empty memory, which the model would relay as the person
    /// having none.
    /// </remarks>
    private static bool TryOwner(out string owner, out string refusal)
    {
        owner = MemoryOwner.Key ?? string.Empty;
        refusal = owner.Length > 0
            ? string.Empty
            : "Error: this conversation has no memory attached to it, so nothing can be remembered or "
            + "recalled here. Answer from what is in front of you and do not offer to remember anything.";
        return owner.Length > 0;
    }

    /// <summary>Writes one thing down about the person so later conversations start knowing it.</summary>
    public async Task<ToolOutput> RememberAsync(
        LlmToolCall call, MemoryToolNames names, CancellationToken cancellationToken = default)
    {
        if (!TryOwner(out var owner, out var refusal))
            return refusal;

        var key = MemoryKey.Sanitize(call.Arg("key"));
        if (key is null)
            return $"Error: {names.Remember} needs a 'key' — a short name for this memory, "
                 + "like 'preferred-test-game', so it can be corrected or forgotten later. Letters and "
                 + "numbers only.";

        var summary = call.Arg("summary")?.Trim();
        if (string.IsNullOrWhiteSpace(summary))
            return $"Error: {names.Remember} needs a 'summary' — the one line that gets "
                 + "recalled. State the fact itself, not that a note exists.";

        if (summary.Length > options.MaxSummaryLength)
            return $"Error: that summary is {summary.Length} characters and the limit is "
                 + $"{options.MaxSummaryLength}. Shorten it to the fact itself and put the "
                 + "detail in 'body'.";

        var body = call.Arg("body")?.Trim() ?? string.Empty;
        if (body.Length > options.MaxBodyLength)
            return $"Error: that body is {body.Length} characters and the limit is "
                 + $"{options.MaxBodyLength}. Keep what matters and drop the rest.";

        var memory = new MemoryRecord(key, summary, body, DateTimeOffset.UtcNow, owner, plugin);
        if (!await memories.WriteAsync(owner, memory, cancellationToken))
            return $"Error: this person already has {options.MaxPerOwner} memories, which is the "
                 + $"limit. Use {names.Forget} on one that no longer matters, then write this "
                 + "one again.";

        return ToolOutput.Card(
            $"Remembered, under the key '{key}': {summary}\n"
            + $"It will be there at the start of every later conversation with this person. "
            + $"Write it again under the same key to correct it, or {names.Forget} to drop it.",
            new MemoryCard { Action = MemoryCard.Remembered, Key = key, Summary = summary },
            MemoryCardJsonContext.Default.MemoryCard);
    }

    /// <summary>Drops one memory. An unknown key lists what does exist, so the model corrects the key
    /// rather than re-sending the same call.</summary>
    public async Task<ToolOutput> ForgetAsync(
        LlmToolCall call, MemoryToolNames names, CancellationToken cancellationToken = default)
    {
        if (!TryOwner(out var owner, out var refusal))
            return refusal;

        var key = MemoryKey.Sanitize(call.Arg("key"));
        if (key is null)
            return $"Error: {names.Forget} needs a 'key' — the name of the memory to drop.";

        // Read before it goes, so the card says what was forgotten in the words the person knows it by.
        var standingMemory = await memories.GetAsync(owner, key, cancellationToken);
        if (await memories.ForgetAsync(owner, key, cancellationToken))
            return ToolOutput.Card(
                $"Forgotten: '{key}' is no longer remembered about this person.",
                new MemoryCard { Action = MemoryCard.Forgotten, Key = key, Summary = standingMemory?.Summary ?? key },
                MemoryCardJsonContext.Default.MemoryCard);

        var standing = await memories.ListAsync(owner, cancellationToken);
        return standing.Count == 0
            ? $"Nothing is remembered about this person, so there is no '{key}' to forget."
            : $"There is no memory called '{key}'. What is remembered: "
              + $"{Quoted(standing.Select(m => m.Key))}.";
    }

    /// <summary>Reads one memory in full — the bodies a per-turn index leaves out.</summary>
    public async Task<ToolOutput> RecallAsync(
        LlmToolCall call, MemoryToolNames names, CancellationToken cancellationToken = default)
    {
        if (!TryOwner(out var owner, out var refusal))
            return refusal;

        var key = MemoryKey.Sanitize(call.Arg("key"));
        if (key is null)
            return $"Error: {names.Recall} needs a 'key' — the name of the memory to read.";

        if (await memories.GetAsync(owner, key, cancellationToken) is not { } memory)
        {
            var standing = await memories.ListAsync(owner, cancellationToken);
            return standing.Count == 0
                ? "Nothing is remembered about this person yet."
                : $"There is no memory called '{key}'. What is remembered: "
                  + $"{Quoted(standing.Select(m => m.Key))}.";
        }

        // Dated. It was written down, not measured — and how long ago is the only thing that says how
        // much weight it still carries. Host-local with its offset, so it reads against a wall clock.
        var written = "written "
            + memory.WrittenAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm zzz", CultureInfo.InvariantCulture)
            // A note another product wrote says which one, so it is not read as something said here.
            + (string.Equals(memory.Plugin, plugin, StringComparison.Ordinal) ? string.Empty : $" via {memory.Plugin}");
        return string.IsNullOrWhiteSpace(memory.Body)
            ? $"'{memory.Key}' ({written}): {memory.Summary}"
            : $"'{memory.Key}' ({written}): {memory.Summary}\n\n{memory.Body}";
    }

    /// <summary>Names in the form the model has to reproduce them — quoted, so the boundary of each
    /// one is unambiguous in a sentence.</summary>
    private static string Quoted(IEnumerable<string> names) =>
        string.Join(", ", names.Select(name => $"'{name}'"));
}
