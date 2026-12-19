using TheKrystalShip.Embedding;
using TheKrystalShip.Harness.Knowledge;
using System.Globalization;
using System.Text;

using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Person;

/// <summary>
/// What the assistant knows about a person, as a plugin's turns read it: the person's profile fields (those the plugin
/// reads, set by the person), and the memory, the lines the model saved in earlier conversations.
/// </summary>
public sealed class PersonKnowledge(
    IPersonStore store, IMemoryStore memories, MemorySearch search, ILlmContextWindow window, IOptions<HarnessOptions> options,
    EmbeddingEngine engine, AgentKnowledge knowledge)
{
    /// <summary>The characters per token the memory's budget assumes.</summary>
    private const double CharsPerToken = 3.5;

    /// <summary>The window assumed before the server has told the harness one.</summary>
    private const int FallbackWindow = 4096;

    /// <summary>The person's memory, an agent's own lines and entries.</summary>
    public IMemoryStore Memories => memories;

    /// <summary>The engine that holds the memory's index and the agents' knowledge.</summary>
    internal EmbeddingEngine Engine => engine;

    /// <summary>The agents' knowledge, whose documents <c>recall</c>, <c>read</c> and <c>grep</c> search.</summary>
    internal AgentKnowledge Knowledge => knowledge;

    /// <summary>The memory found by meaning, and the embedding of what waits for it.</summary>
    public MemorySearch Search => search;

    /// <summary>
    /// <c>recall</c> for a turn of <paramref name="plugin"/>'s for <paramref name="subject"/>, its days in <paramref name="zone"/>;
    /// <paramref name="open"/> asks the host to open a private entry, and is null where the host opens none.
    /// </summary>
    internal RecallTool Recall(
        string subject, string plugin, TimeZoneInfo zone, TimeProvider clock, PictureReading images,
        Func<string, MemoryRecord, CancellationToken, Task<MemoryOpening?>>? open = null, bool memory = true) =>
        new(subject, plugin, memories, search, engine, knowledge, window, options.Value, zone, clock, images, open, memory);

    /// <summary>The fields of <paramref name="profile"/> that hold something for <paramref name="subject"/>, in the order they are shown.</summary>
    public async Task<IReadOnlyList<(ReadField Field, PersonFactRecord Fact)>> FactsAsync(
        PluginProfile profile, string subject, CancellationToken cancellationToken)
    {
        var stored = (await store.ListFactsAsync(subject, cancellationToken)).ToDictionary(f => f.Key, StringComparer.Ordinal);
        return [.. PersonFieldCatalog.For(profile)
            .Where(field => stored.ContainsKey(field.StoreKey))
            .Select(field => (field, stored[field.StoreKey]))];
    }

    /// <summary>What a plugin reads of the person: its fields, and those that hold something.</summary>
    public async Task<PersonProfile> ReadAsync(PluginProfile profile, string subject, CancellationToken cancellationToken)
    {
        var facts = await FactsAsync(profile, subject, cancellationToken);
        return new PersonProfile
        {
            Fields = [.. PersonFieldCatalog.For(profile).Select(f => f.Field)],
            Facts = [.. facts.Select(f => FactOf(f.Field, f.Fact))],
        };
    }

    /// <summary>
    /// The blocks a turn of <paramref name="profile"/> reads before its conversation: <c>person</c>, the fields the
    /// person set, a line each; and <c>memory</c>, the entries every turn reads, newest first within a share of the window,
    /// each with the day it was saved in <paramref name="zone"/>; only the agent's own. An entry found only when needed, a
    /// private one, an expired one and one past the share are not listed with them: the titles of those found when needed
    /// that hold and are not private follow, newest first under a line saying <c>recall</c> reads them, as many as the
    /// share still takes, and a closing line counts the rest. Null when there is nothing to show. They stand before the conversation, where a small model reads
    /// them. A profile without memory reads <c>person</c> alone, with nothing said of a memory it does not have.
    /// </summary>
    public async Task<string?> PreambleAsync(
        PluginProfile profile, string plugin, string subject, TimeZoneInfo zone, CancellationToken cancellationToken,
        TimeProvider? clock = null)
    {
        var facts = await FactsAsync(profile, subject, cancellationToken);
        // An agent reads the lines its own id wrote, and no other agent's.
        var memory = profile.Memory != false;
        IReadOnlyList<MemoryRecord> entries = memory ? await memories.ListAsync(subject, plugin, cancellationToken) : [];
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime((clock ?? TimeProvider.System).GetUtcNow(), zone).DateTime);
        var lines = entries.Where(m => m.Always && !m.Private && !m.ExpiredOn(today)).ToList();
        if (facts.Count == 0 && entries.Count == 0)
            return null;

        var block = new StringBuilder();
        // The memory first and the person last: what is always true sits nearest the request.
        if (entries.Count > 0)
        {
            // Each part says what its lines are, where they came from and what to do with them: a small model reads it cold.
            block.Append("<memory>\n");
            if (lines.Count > 0)
                block.Append("Each line below is a memory of something important about the person, saved in an earlier conversation ")
                    .Append("with the '").Append(Profiles.BaseTools.Remember).Append("' tool. The date after a line is the day it was saved: ")
                    .Append("newer lines come first, and an older line may no longer hold. Use a line when it bears on the request. ")
                    .Append(facts.Count > 0 ? "If a line disagrees with the <person> block below, trust <person>. " : "")
                    .Append("If the person says a line is wrong, remove it with the '").Append(Profiles.BaseTools.Forget).Append("' tool.\n");
            var known = await window.GetAsync(cancellationToken);
            var budget = (int)((known > 0 ? known : FallbackWindow) * options.Value.MemoryIndexShare * CharsPerToken);
            var listed = 0;
            var used = 0;
            foreach (var line in lines)
            {
                var text = $"- {line.Summary} (saved {Day(line.WrittenAt, zone)})\n";
                if (listed > 0 && used + text.Length > budget)
                    break;
                block.Append(text);
                used += text.Length;
                listed++;
            }

            if (listed < entries.Count)
                block.Append(NotShown(entries.Except(lines.Take(listed)).ToList(), budget - used, today));
            block.Append("</memory>");
        }

        if (facts.Count > 0)
        {
            if (block.Length > 0)
                block.Append('\n');
            block.Append("<person>\n")
                .Append("Each line below is something the person added about themselves. It is true: answer from it and never ask ")
                .Append(memory ? "for what is here. If a line in <memory> disagrees, this block is right. Follow what it says about your " : "for what is here. Follow what it says about your ")
                .Append("replies (their length, the units, the clock).\n");
            foreach (var (field, fact) in facts)
                block.Append("- ").Append(field.Key).Append(": ").Append(PersonValues.Render(fact, field.Field.Type)).Append('\n');
            block.Append("</person>");
        }

        return block.ToString();
    }

    // What the block does not list: the titles of the entries found when needed that hold and are not private, newest
    // first, as many as the block's share still takes, under a line saying recall reads them, so a small model sees that
    // what the request needs is kept; then how many more there are.
    private static string NotShown(IReadOnlyList<MemoryRecord> rest, int room, DateOnly today)
    {
        var text = new StringBuilder(
            "Each title below is something the person kept, such as a screenshot, a document or a note. Only its title is "
            + $"shown here. Before saying you do not know something the person may have kept, read it with the '{Profiles.BaseTools.Recall}' tool.\n");
        var named = 0;
        foreach (var entry in rest.Where(m => !m.Always && !m.Private && !m.ExpiredOn(today)))
        {
            var line = $"- {Flat(entry.Summary)}\n";
            if (text.Length + line.Length > room)
                break;
            text.Append(line);
            named++;
        }

        if (named == 0)
            text.Clear();
        var more = rest.Count - named;
        if (more > 0)
            // What is left can be lines past the share as well as kept things, so the line names neither.
            text.Append("- ").Append(more).Append(" more are not listed here; the '").Append(Profiles.BaseTools.Recall)
                .Append("' tool searches them too.\n");
        return text.ToString();
    }

    private static string Flat(string text) =>
        string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>A stored fact as the wire shows it, under the field's own key.</summary>
    public static PersonFact FactOf(ReadField field, PersonFactRecord fact) => new()
    {
        Key = field.Key,
        Value = fact.Value,
        Entries = fact.Entries?.Select(e => new PersonEntry
        {
            Name = e.Name, Relation = e.Relation, Kind = e.Kind, Address = e.Address, Birthday = e.Birthday,
        }).ToList(),
        WrittenAt = fact.WrittenAt,
        Plugin = fact.Plugin,
    };

    // The day a line was saved in the turn's zone, as the reminder writes days: "Friday 2026-11-20".
    internal static string Day(DateTimeOffset at, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(at, zone);
        return local.ToString("dddd yyyy-MM-dd", CultureInfo.InvariantCulture);
    }
}
