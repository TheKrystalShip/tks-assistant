using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Agent.Memory;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Person;

/// <summary>
/// <c>update_profile</c> and <c>note_situation</c>: what the model writes of the person beside its memories. A
/// field the profile does not read is refused with the fields it does, and a value of the wrong form with the
/// form it takes. Both answer with the memory card, so a surface shows the change as it shows a memory.
/// </summary>
internal static class PersonTools
{
    /// <summary>The definition of <c>update_profile</c> for a profile, its fields named.</summary>
    public static LlmToolDefinition UpdateProfile(PluginProfile profile, PersonOptions limits) => new(
        new Tool(BaseTools.UpdateProfile),
        "Fails, and says why, on a field there is not or a value in the wrong form.\n"
        + "Sets a lasting fact about the person, read at the start of every conversation; it replaces what the field held. "
        + "A passing fact goes in remember.\n"
        + "value: dates yyyy-MM-dd, times HH:mm, hours HH:mm-HH:mm; a place is its address.\n"
        + "A list field (people, places, pets) takes one entry a call: name, with relation, address, kind or birthday; the same name updates it.\n"
        + "remove: true clears the field, or the named entry.",
        [
            new LlmToolParameter("field", "The field to set.", AllowedValues: [.. PersonFieldCatalog.For(profile).Select(f => f.Key)]),
            new LlmToolParameter("value", "The value, for a field that holds one.", Required: false),
            new LlmToolParameter("name", "The entry's name, for a list field.", Required: false),
            new LlmToolParameter("relation", "How a person is related to them.", Required: false),
            new LlmToolParameter("address", "A place's address.", Required: false),
            new LlmToolParameter("kind", "A pet's kind.", Required: false),
            new LlmToolParameter("birthday", "A person's birthday.", Required: false),
            new LlmToolParameter("remove", "Clears the field, or removes the named entry.", Required: false, Type: "boolean"),
        ])
    {
        Title = "Update {field}",
        Kind = ToolClasses.Write,
    };

    /// <summary>The definition of <c>note_situation</c>.</summary>
    public static LlmToolDefinition NoteSituation(PersonOptions limits) => new(
        new Tool(BaseTools.NoteSituation),
        $"Fails when the person already has {limits.MaxSituations} situations and the key is new.\n"
        + "Notes something true of the person for now, shown every turn until it ends: the car in the garage, a holiday, an injury.\n"
        + "key: a short name; the same key replaces it. text: what holds, one line.\n"
        + "ends: its last day, yyyy-MM-dd, when known; check_back: the day to ask whether it still holds, when not.\n"
        + "ended: true ends it; it is kept as a memory.",
        [
            new LlmToolParameter("key", "A short name for the situation."),
            new LlmToolParameter("text", "What holds, one line.", Required: false),
            new LlmToolParameter("ends", "The last day it holds.", Required: false),
            new LlmToolParameter("check_back", "The day to ask whether it still holds.", Required: false),
            new LlmToolParameter("ended", "Ends the situation.", Required: false, Type: "boolean"),
        ])
    {
        Title = "Note {key}",
        Kind = ToolClasses.Write,
    };

    /// <summary>Runs <c>update_profile</c> for the person a turn is for.</summary>
    public static async Task<ToolOutput> UpdateAsync(
        LlmToolCall call, PluginProfile profile, string plugin, string subject, string conversationId,
        IPersonStore store, PersonOptions limits, CancellationToken cancellationToken)
    {
        var fields = PersonFieldCatalog.For(profile);
        var key = call.Arg("field")?.Trim();
        if (fields.FirstOrDefault(f => f.Key == key) is not { } field)
            return ToolOutput.Failure($"There is no field '{key}'. The fields: {string.Join(", ", fields.Select(f => f.Key))}.");

        var remove = call.GetBool("remove") == true;
        var stored = (await store.ListFactsAsync(subject, cancellationToken)).FirstOrDefault(f => f.Key == field.StoreKey);

        if (!PersonFieldTypes.IsList(field.Field.Type))
        {
            if (remove)
            {
                if (!await store.ClearFactAsync(subject, field.StoreKey, cancellationToken))
                    return $"'{field.Key}' holds nothing, so there is nothing to clear.";
                return MemoryCard.Result(
                    $"Cleared '{field.Key}'.", MemoryCard.Forgotten, field.Key, $"{field.Field.Label}: {PersonValues.Render(stored!)}");
            }

            // A place is an address, and a model writing one names it so.
            var raw = call.Arg("value") ?? (field.Field.Type == PersonFieldTypes.Place ? call.Arg("address") : null);
            var value = PersonValues.Value(field.Field, raw, limits);
            if (value.IsFailure)
                return ToolOutput.Failure(value.Error!);

            await store.WriteFactAsync(
                subject, new PersonFactRecord(field.StoreKey, value.Value, null, DateTimeOffset.UtcNow, conversationId, plugin), cancellationToken);
            return MemoryCard.Result(
                $"Saved: {field.Field.Label} is {value.Value}. Every later conversation starts with it.",
                MemoryCard.Remembered, field.Key, $"{field.Field.Label}: {value.Value}");
        }

        var entries = stored?.Entries?.ToList() ?? [];
        var name = call.Arg("name")?.Trim();
        if (string.IsNullOrEmpty(name))
            return ToolOutput.Failure($"'{field.Key}' is a list: give the entry's name.");

        var at = entries.FindIndex(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));
        if (remove)
        {
            if (at < 0)
                return entries.Count == 0
                    ? $"'{field.Key}' holds nobody and nothing, so there is no '{name}' to remove."
                    : $"'{field.Key}' has no '{name}'. It holds: {string.Join(", ", entries.Select(e => e.Name))}.";
            var gone = entries[at];
            entries.RemoveAt(at);
            if (entries.Count == 0)
                await store.ClearFactAsync(subject, field.StoreKey, cancellationToken);
            else
                await store.WriteFactAsync(
                    subject, new PersonFactRecord(field.StoreKey, null, entries, DateTimeOffset.UtcNow, conversationId, plugin), cancellationToken);
            return MemoryCard.Result(
                $"Removed {gone.Name} from '{field.Key}'.", MemoryCard.Forgotten, field.Key,
                $"{field.Field.Label}: {PersonValues.Render(new PersonFactRecord(field.StoreKey, null, [gone], DateTimeOffset.UtcNow, null, plugin))}");
        }

        // What the call leaves out of an entry it updates stays as it was.
        var before = at >= 0 ? entries[at] : null;
        var entry = PersonValues.Entry(field.Field, new PersonEntry
        {
            Name = before?.Name ?? name,
            Relation = call.Arg("relation") ?? before?.Relation,
            Kind = call.Arg("kind") ?? before?.Kind,
            Address = call.Arg("address") ?? before?.Address,
            Birthday = call.Arg("birthday") ?? before?.Birthday,
        }, limits);
        if (entry.IsFailure)
            return ToolOutput.Failure(entry.Error!);
        if (at < 0 && entries.Count >= limits.MaxEntries)
            return ToolOutput.Failure($"'{field.Key}' already holds {limits.MaxEntries} entries, which is the limit. Remove one first.");

        if (at >= 0)
            entries[at] = entry.Value!;
        else
            entries.Add(entry.Value!);
        await store.WriteFactAsync(
            subject, new PersonFactRecord(field.StoreKey, null, entries, DateTimeOffset.UtcNow, conversationId, plugin), cancellationToken);
        var line = PersonValues.Render(new PersonFactRecord(field.StoreKey, null, [entry.Value!], DateTimeOffset.UtcNow, null, plugin));
        return MemoryCard.Result(
            $"Saved in '{field.Key}': {line}. Every later conversation starts with it.",
            MemoryCard.Remembered, field.Key, $"{field.Field.Label}: {line}");
    }

    /// <summary>Runs <c>note_situation</c> for the person a turn is for.</summary>
    public static async Task<ToolOutput> NoteAsync(
        LlmToolCall call, string plugin, string subject, string conversationId,
        IPersonStore store, PersonKnowledge person, PersonOptions limits, CancellationToken cancellationToken)
    {
        var key = MemoryKey.Sanitize(call.Arg("key"));
        if (key is null)
            return ToolOutput.Failure("note_situation needs a 'key': a short name, like 'car-in-garage', so it can be changed or ended later.");

        var holding = await person.HoldingAsync(subject, cancellationToken);
        if (call.GetBool("ended") == true)
        {
            if (await person.EndAsync(subject, key, cancellationToken) is { } ended)
                return MemoryCard.Result(
                    $"Ended '{key}'; it is kept as a memory under 'situation-{key}'.", MemoryCard.Forgotten, key, ended.Text);
            return holding.Count == 0
                ? $"No situation holds, so there is no '{key}' to end."
                : $"There is no situation '{key}'. What holds: {string.Join(", ", holding.Select(s => $"'{s.Key}'"))}.";
        }

        var stood = holding.FirstOrDefault(s => s.Key == key);
        var text = string.Join(' ', (call.Arg("text") ?? stood?.Text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (text.Length == 0)
            return ToolOutput.Failure("note_situation needs 'text': what holds, in one line.");
        if (text.Length > limits.MaxSituationLength)
            return ToolOutput.Failure($"That text is {text.Length} characters and the limit is {limits.MaxSituationLength}.");

        var today = person.Today;
        if (!TryDay(call.Arg("ends"), out var ends) || !TryDay(call.Arg("check_back"), out var back))
            return ToolOutput.Failure("A day is yyyy-MM-dd.");
        ends ??= call.Arg("ends") is null ? stood?.Ends : null;
        back ??= call.Arg("check_back") is null ? stood?.CheckBack : null;
        if (ends is { } last && last < today)
            return ToolOutput.Failure($"{PersonKnowledge.Day(last)} has passed; a situation that no longer holds is ended with ended: true.");

        var situation = new SituationRecord(key, text, stood?.Since ?? person.Now, ends, back, conversationId, plugin);
        if (!await store.WriteSituationAsync(subject, situation, cancellationToken))
            return ToolOutput.Failure(
                $"The person already has {limits.MaxSituations} situations, which is the limit. End one that no longer holds, then note this one again.");

        var until = ends is { } e ? $" until {PersonKnowledge.Day(e)}" : " until it is ended";
        return MemoryCard.Result($"Noted under '{key}': {text}. Every turn shows it{until}.", MemoryCard.Remembered, key, text);
    }

    private static bool TryDay(string? raw, out DateOnly? day)
    {
        day = null;
        if (string.IsNullOrWhiteSpace(raw))
            return true;
        if (!DateOnly.TryParseExact(raw.Trim(), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var parsed))
            return false;
        day = parsed;
        return true;
    }
}
