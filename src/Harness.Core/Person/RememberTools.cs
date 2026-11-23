using System.Globalization;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Agent.Memory;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Person;

/// <summary>
/// <c>remember</c>, <c>forget</c> and <c>recall</c> over everything the assistant knows of the person: a key that is
/// one of the fields the plugin reads is a <b>fact</b>, a key given an end or a check-back day is a <b>situation</b>,
/// and any other is a <b>note</b>, which the memory tools write as they always have. Three tools rather than one per
/// kind of record, since on a small model every tool offered costs every turn, and a model with a tool per kind saved
/// a fact it held with the wrong one. A write equal to what is stored changes nothing and says it is already known.
/// </summary>
internal sealed class RememberTools(
    PluginProfile profile, string plugin, string subject, string conversationId,
    IPersonStore store, PersonKnowledge person, PersonOptions limits, MemoryTools memory, MemoryToolNames names)
{
    private readonly IReadOnlyList<ReadField> _fields = PersonFieldCatalog.For(profile);

    /// <summary>The definition of <c>remember</c> for a profile, naming its fields.</summary>
    public static LlmToolDefinition Remember(PluginProfile profile, MemoryOptions notes, PersonOptions limits) => new(
        new Tool(BaseTools.Remember),
        $"Fails, and says why, on a value in the wrong form, or past {notes.MaxPerOwner} notes or {limits.MaxSituations} things true for now.\n"
        + "Saves one thing about the person for later conversations; the same key replaces it.\n"
        + $"key: {KeyList(profile)} for a lasting fact (where they live is home; their sister Ana is people, summary Ana, relation sister); "
        + "any other short name saves a note.\n"
        + $"summary: the fact, one line, at most {notes.MaxSummaryLength} characters.\n"
        + "until: its last day, yyyy-MM-dd, for something true only for now (the car in the garage until Friday).\n"
        + "Save what the person told you, not what a tool measured or is already known.",
        [
            new LlmToolParameter("key", "A field, or a short name for a note."),
            new LlmToolParameter("summary", "The fact itself, one line; dates yyyy-MM-dd, a place its address."),
            new LlmToolParameter("relation", "How a person is related to them.", Required: false),
            new LlmToolParameter("birthday", "A person's birthday.", Required: false),
            new LlmToolParameter("address", "A place's address.", Required: false),
            new LlmToolParameter("kind", "A pet's kind.", Required: false),
            new LlmToolParameter("until", "The last day it holds.", Required: false),
            new LlmToolParameter("check_back", "The day to ask whether it still holds, when the end is not known.", Required: false),
            new LlmToolParameter("body", $"A note's detail, at most {notes.MaxBodyLength} characters, shown only by recall.", Required: false),
        ])
    {
        Title = "Remember {key}",
        Kind = ToolClasses.Write,
    };

    /// <summary>The field keys a profile reads, as <c>remember</c>'s description lists them.</summary>
    public static string KeyList(PluginProfile profile) => string.Join(", ", PersonFieldCatalog.For(profile).Select(f => f.Key));

    /// <summary>The definition of <c>forget</c>.</summary>
    public static LlmToolDefinition Forget { get; } = new(
        new Tool(BaseTools.Forget),
        "Fails and lists the keys there are when nothing has this key.\n"
        + "Removes one thing about the person: clears a field, ends something true for now (it is kept as a note), or drops a note.\n"
        + "name: for people, places and pets, the entry to remove.",
        [
            new LlmToolParameter("key", "The key, as the person block shows it."),
            new LlmToolParameter("name", "The entry to remove from a list.", Required: false),
        ])
    {
        Title = "Forget {key}",
        Kind = ToolClasses.Write,
    };

    /// <summary>The definition of <c>recall</c>.</summary>
    public static LlmToolDefinition Recall { get; } = new(
        new Tool(BaseTools.Recall),
        "Fails and lists the keys that exist when no note has this key.\n"
        + "Reads one note in full: summary, body, when it was written and which product wrote it.\n"
        + "The person block shows notes as summaries; facts and situations are whole there.",
        [new LlmToolParameter("key", "The note's key, from the person block.")])
    {
        Title = "Recall {key}",
        Kind = ToolClasses.Read,
    };

    public async Task<ToolOutput> RememberAsync(LlmToolCall call, CancellationToken cancellationToken)
    {
        var raw = call.Arg("key")?.Trim();
        var key = MemoryKey.Sanitize(raw);
        var summary = Line(call.Arg("summary"));
        var until = call.Arg("until");
        var back = call.Arg("check_back");

        if (Field(raw, key) is { } field)
        {
            if (until is not null || back is not null)
                return ToolOutput.Failure(
                    $"'{field.Key}' is a lasting fact and holds until it is changed. For something true only for now, use a key of its own with until.");
            return await FactAsync(field, summary, call, cancellationToken);
        }

        if (key is null)
            return ToolOutput.Failure($"{BaseTools.Remember} needs a 'key': a field, or a short name for a note like 'preferred-test-game'. Letters and numbers only.");

        var holding = await person.HoldingAsync(subject, cancellationToken);
        var stood = holding.FirstOrDefault(s => s.Key == key);
        if (until is not null || back is not null || stood is not null)
            return await SituationAsync(key, summary, until, back, stood, cancellationToken);

        if (await person.Memories.GetAsync(subject, key, cancellationToken) is { } note
            && note.Summary == summary && note.Body == (call.Arg("body")?.Trim() ?? ""))
            return $"Already known, under '{key}': {summary}. Nothing changed.";

        using (MemoryOwner.BeginTurn(subject))
            return await memory.RememberAsync(call, names, cancellationToken);
    }

    public async Task<ToolOutput> ForgetAsync(LlmToolCall call, CancellationToken cancellationToken)
    {
        var raw = call.Arg("key")?.Trim();
        var key = MemoryKey.Sanitize(raw);
        if (Field(raw, key) is { } field)
            return await ClearAsync(field, call.Arg("name")?.Trim(), cancellationToken);

        if (key is not null && await person.EndAsync(subject, key, cancellationToken) is { } ended)
            return MemoryCard.Result(
                $"Ended '{key}': it no longer holds, and it is kept as a note under 'situation-{key}'.", MemoryCard.Forgotten, key, ended.Text);

        if (key is not null && await person.Memories.GetAsync(subject, key, cancellationToken) is not null)
            using (MemoryOwner.BeginTurn(subject))
                return await memory.ForgetAsync(call, names, cancellationToken);

        var known = await KeysAsync(cancellationToken);
        return known.Count == 0
            ? $"Nothing is known about this person, so there is no '{raw}' to forget."
            : $"Nothing has the key '{raw}'. The keys there are: {string.Join(", ", known.Select(k => $"'{k}'"))}.";
    }

    public async Task<ToolOutput> RecallAsync(LlmToolCall call, CancellationToken cancellationToken)
    {
        var raw = call.Arg("key")?.Trim();
        var key = MemoryKey.Sanitize(raw);
        if (Field(raw, key) is { } field)
        {
            var fact = (await store.ListFactsAsync(subject, cancellationToken)).FirstOrDefault(f => f.Key == field.StoreKey);
            return fact is null ? $"'{field.Key}' holds nothing yet." : $"'{field.Key}': {PersonValues.Render(fact, field.Field.Type)}";
        }

        if ((await person.HoldingAsync(subject, cancellationToken)).FirstOrDefault(s => s.Key == key) is { } situation)
            return $"'{situation.Key}', true for now: {situation.Text}"
                   + (situation.Ends is { } ends ? $", until {PersonValues.Words(PersonKnowledge.Day(ends))}." : ".");

        using (MemoryOwner.BeginTurn(subject))
            return await memory.RecallAsync(call, names, cancellationToken);
    }

    // ---- facts ----------------------------------------------------------------------------------

    private async Task<ToolOutput> FactAsync(ReadField field, string summary, LlmToolCall call, CancellationToken cancellationToken)
    {
        var stored = (await store.ListFactsAsync(subject, cancellationToken)).FirstOrDefault(f => f.Key == field.StoreKey);

        if (!PersonFieldTypes.IsList(field.Field.Type))
        {
            // A place is an address, and a model writing one may name it so.
            var given = summary.Length > 0 ? summary : field.Field.Type == PersonFieldTypes.Place ? Line(call.Arg("address")) : "";
            var value = PersonValues.Value(field.Field, given, limits);
            if (value.IsFailure)
                return ToolOutput.Failure(value.Error!);
            var line = PersonValues.Render(new PersonFactRecord(field.StoreKey, value.Value, null, person.Now, null, plugin), field.Field.Type);
            if (stored?.Value == value.Value)
                return $"Already known: {field.Key} is {line}. Nothing changed.";

            await store.WriteFactAsync(subject, new PersonFactRecord(field.StoreKey, value.Value, null, person.Now, conversationId, plugin), cancellationToken);
            return MemoryCard.Result(
                $"Saved: {field.Key} is {line}. Every later conversation starts with it.", MemoryCard.Remembered, field.Key, $"{field.Field.Label}: {line}");
        }

        if (summary.Length == 0)
            return ToolOutput.Failure($"'{field.Key}' is a list: the summary is the entry's name.");

        var entries = stored?.Entries?.ToList() ?? [];
        var at = entries.FindIndex(e => string.Equals(e.Name, summary, StringComparison.OrdinalIgnoreCase));
        // What the call leaves out of an entry it updates stays as it was.
        var before = at >= 0 ? entries[at] : null;
        var entry = PersonValues.Entry(field.Field, new PersonEntry
        {
            Name = before?.Name ?? summary,
            Relation = call.Arg("relation") ?? before?.Relation,
            Kind = call.Arg("kind") ?? before?.Kind,
            Address = call.Arg("address") ?? before?.Address,
            Birthday = call.Arg("birthday") ?? before?.Birthday,
        }, limits);
        if (entry.IsFailure)
            return ToolOutput.Failure(entry.Error!);

        var shown = PersonValues.Render(new PersonFactRecord(field.StoreKey, null, [entry.Value!], person.Now, null, plugin));
        if (before == entry.Value)
            return $"Already known, in {field.Key}: {shown}. Nothing changed.";
        if (at < 0 && entries.Count >= limits.MaxEntries)
            return ToolOutput.Failure($"'{field.Key}' already holds {limits.MaxEntries} entries, which is the limit. Forget one first.");

        if (at >= 0)
            entries[at] = entry.Value!;
        else
            entries.Add(entry.Value!);
        await store.WriteFactAsync(subject, new PersonFactRecord(field.StoreKey, null, entries, person.Now, conversationId, plugin), cancellationToken);
        return MemoryCard.Result(
            $"Saved in {field.Key}: {shown}. Every later conversation starts with it.", MemoryCard.Remembered, field.Key, $"{field.Field.Label}: {shown}");
    }

    private async Task<ToolOutput> ClearAsync(ReadField field, string? name, CancellationToken cancellationToken)
    {
        var stored = (await store.ListFactsAsync(subject, cancellationToken)).FirstOrDefault(f => f.Key == field.StoreKey);
        if (stored is null)
            return $"'{field.Key}' holds nothing, so there is nothing to forget.";

        if (!PersonFieldTypes.IsList(field.Field.Type) || string.IsNullOrEmpty(name))
        {
            await store.ClearFactAsync(subject, field.StoreKey, cancellationToken);
            return MemoryCard.Result(
                $"Cleared '{field.Key}'.", MemoryCard.Forgotten, field.Key, $"{field.Field.Label}: {PersonValues.Render(stored, field.Field.Type)}");
        }

        var entries = stored.Entries?.ToList() ?? [];
        var at = entries.FindIndex(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));
        if (at < 0)
            return $"'{field.Key}' has no '{name}'. It holds: {string.Join(", ", entries.Select(e => e.Name))}.";

        var gone = entries[at];
        entries.RemoveAt(at);
        if (entries.Count == 0)
            await store.ClearFactAsync(subject, field.StoreKey, cancellationToken);
        else
            await store.WriteFactAsync(subject, new PersonFactRecord(field.StoreKey, null, entries, person.Now, conversationId, plugin), cancellationToken);
        return MemoryCard.Result(
            $"Removed {gone.Name} from '{field.Key}'.", MemoryCard.Forgotten, field.Key,
            $"{field.Field.Label}: {PersonValues.Render(new PersonFactRecord(field.StoreKey, null, [gone], person.Now, null, plugin))}");
    }

    // ---- situations ---------------------------------------------------------------------------

    private async Task<ToolOutput> SituationAsync(
        string key, string summary, string? until, string? back, SituationRecord? stood, CancellationToken cancellationToken)
    {
        var text = summary.Length > 0 ? summary : stood?.Text ?? "";
        if (text.Length == 0)
            return ToolOutput.Failure($"{BaseTools.Remember} needs a 'summary': what holds, in one line.");
        if (text.Length > limits.MaxSituationLength)
            return ToolOutput.Failure($"That summary is {text.Length} characters and the limit is {limits.MaxSituationLength}.");
        if (!TryDay(until, out var ends) || !TryDay(back, out var checkBack))
            return ToolOutput.Failure("A day is yyyy-MM-dd.");
        ends ??= until is null ? stood?.Ends : null;
        checkBack ??= back is null ? stood?.CheckBack : null;
        if (ends is { } last && last < person.Today)
            return ToolOutput.Failure($"{PersonKnowledge.Day(last)} has passed; something that no longer holds is removed with {BaseTools.Forget}.");
        if (stood is not null && stood.Text == text && stood.Ends == ends && stood.CheckBack == checkBack)
            return $"Already known, under '{key}': {text}. Nothing changed.";

        var situation = new SituationRecord(key, text, stood?.Since ?? person.Now, ends, checkBack, conversationId, plugin);
        if (!await store.WriteSituationAsync(subject, situation, cancellationToken))
            return ToolOutput.Failure(
                $"The person already has {limits.MaxSituations} things true for now, which is the limit. Forget one that no longer holds, then save this one again.");

        var lasts = ends is { } e ? $" until {PersonValues.Words(PersonKnowledge.Day(e))}" : " until it is forgotten";
        return MemoryCard.Result($"Saved under '{key}', true for now: {text}. Every turn shows it{lasts}.", MemoryCard.Remembered, key, text);
    }

    // ---- shared -------------------------------------------------------------------------------

    // A field by the key as written or as a note's key would be filed.
    private ReadField? Field(string? raw, string? key) =>
        _fields.FirstOrDefault(f => f.Key == raw) ?? _fields.FirstOrDefault(f => f.Key == key);

    private async Task<List<string>> KeysAsync(CancellationToken cancellationToken)
    {
        var facts = (await store.ListFactsAsync(subject, cancellationToken)).Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
        var keys = _fields.Where(f => facts.Contains(f.StoreKey)).Select(f => f.Key).ToList();
        keys.AddRange((await person.HoldingAsync(subject, cancellationToken)).Select(s => s.Key));
        keys.AddRange((await person.Memories.ListAsync(subject, cancellationToken)).Select(m => m.Key));
        return keys;
    }

    private static string Line(string? raw) => string.Join(' ', (raw ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static bool TryDay(string? raw, out DateOnly? day)
    {
        day = null;
        if (string.IsNullOrWhiteSpace(raw))
            return true;
        if (!DateOnly.TryParseExact(raw.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            return false;
        day = parsed;
        return true;
    }
}
