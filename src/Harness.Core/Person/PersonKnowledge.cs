using System.Globalization;
using System.Text;

using Microsoft.Extensions.Options;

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
    IPersonStore store, IMemoryStore memories, ILlmContextWindow window, IOptions<HarnessOptions> options)
{
    /// <summary>The characters per token the memory's budget assumes.</summary>
    private const double CharsPerToken = 3.5;

    /// <summary>The window assumed before the server has told the harness one.</summary>
    private const int FallbackWindow = 4096;

    /// <summary>The person's memory, which every plugin shares.</summary>
    public IMemoryStore Memories => memories;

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
    /// person set, a line each; and <c>memory</c>, the saved lines newest first within a share of the window, each with
    /// the day it was saved in <paramref name="zone"/> (and the product that saved it, when another did), those past the share counted. Null when
    /// there is neither. They stand before the conversation, where a small model reads them.
    /// </summary>
    public async Task<string?> PreambleAsync(PluginProfile profile, string plugin, string subject, TimeZoneInfo zone, CancellationToken cancellationToken)
    {
        var facts = await FactsAsync(profile, subject, cancellationToken);
        var lines = await memories.ListAsync(subject, cancellationToken);
        if (facts.Count == 0 && lines.Count == 0)
            return null;

        var block = new StringBuilder();
        // The memory first and the person last: what is always true sits nearest the request.
        if (lines.Count > 0)
        {
            block.Append("<memory>\n")
                .Append("Saved from earlier conversations with ").Append(Profiles.BaseTools.Remember)
                .Append(", newest first. Use the lines that bear on the request; some may be outdated")
                .Append(facts.Count > 0 ? ", and where one disagrees with <person>, <person> is right. " : ". ")
                .Append(Profiles.BaseTools.Forget).Append(" removes a line that is wrong:\n");
            var known = await window.GetAsync(cancellationToken);
            var budget = (int)((known > 0 ? known : FallbackWindow) * options.Value.MemoryIndexShare * CharsPerToken);
            var listed = 0;
            var used = 0;
            foreach (var line in lines)
            {
                var via = string.Equals(line.Plugin, plugin, StringComparison.Ordinal) ? "" : $", via {line.Plugin}";
                var text = $"- {line.Summary} (saved {Day(line.WrittenAt, zone)}{via})\n";
                if (listed > 0 && used + text.Length > budget)
                    break;
                block.Append(text);
                used += text.Length;
                listed++;
            }

            if (listed < lines.Count)
                block.Append("- ").Append(lines.Count - listed).Append(" older lines are not shown.\n");
            block.Append("</memory>");
        }

        if (facts.Count > 0)
        {
            if (block.Length > 0)
                block.Append('\n');
            block.Append("<person>\n")
                .Append("What the person you are talking with set about themselves. It is true, and it wins over <memory>: ")
                .Append("where a line there disagrees, this is right. Answer from it, never ask for what is here, and where it ")
                .Append("says how they want your replies (how long, the units, the clock), follow it.\n");
            foreach (var (field, fact) in facts)
                block.Append("- ").Append(field.Key).Append(": ").Append(PersonValues.Render(fact, field.Field.Type)).Append('\n');
            block.Append("</person>");
        }

        return block.ToString();
    }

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
    private static string Day(DateTimeOffset at, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(at, zone);
        return local.ToString("dddd yyyy-MM-dd", CultureInfo.InvariantCulture);
    }
}
