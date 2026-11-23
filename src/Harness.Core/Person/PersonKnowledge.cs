using System.Globalization;
using System.Text;

using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Person;

/// <summary>
/// What the assistant knows about a person beside its memories, as a plugin's turns read it: the profile's
/// fields the plugin reads, and the situations that hold today.
/// </summary>
/// <remarks>
/// A situation holds through its end date and stops holding the day after; the first read after that ends it,
/// as ending it by hand does. An ended situation becomes a memory, so it can still be recalled; when the person's
/// memory is full it is ended all the same.
/// </remarks>
public sealed class PersonKnowledge(
    IPersonStore store, IMemoryStore memories, IOptions<MemoryOptions> memoryLimits, TimeProvider clock)
{
    /// <summary>The time a situation is noted at, by the harness's clock, which its dates are read against.</summary>
    public DateTimeOffset Now => clock.GetUtcNow();

    /// <summary>The day it is where the harness runs, the day a situation's dates are read against.</summary>
    public DateOnly Today => DateOnly.FromDateTime(clock.GetLocalNow().DateTime);

    /// <summary>The fields of <paramref name="profile"/> that hold something for <paramref name="subject"/>, in the order they are shown.</summary>
    public async Task<IReadOnlyList<(ReadField Field, PersonFactRecord Fact)>> FactsAsync(
        PluginProfile profile, string subject, CancellationToken cancellationToken)
    {
        var stored = (await store.ListFactsAsync(subject, cancellationToken)).ToDictionary(f => f.Key, StringComparer.Ordinal);
        return [.. PersonFieldCatalog.For(profile)
            .Where(field => stored.ContainsKey(field.StoreKey))
            .Select(field => (field, stored[field.StoreKey]))];
    }

    /// <summary>The situations that hold today for <paramref name="subject"/>, the most recently noted first.</summary>
    public async Task<IReadOnlyList<SituationRecord>> HoldingAsync(string subject, CancellationToken cancellationToken)
    {
        var today = Today;
        var holding = new List<SituationRecord>();
        foreach (var situation in await store.ListSituationsAsync(subject, cancellationToken))
        {
            if (situation.Ends is { } ends && ends < today)
                await EndAsync(subject, situation.Key, cancellationToken);
            else
                holding.Add(situation);
        }

        return holding;
    }

    /// <summary>Ends a situation, keeping it as a memory; the situation as it stood, or null when none stood under the key.</summary>
    public async Task<SituationRecord?> EndAsync(string subject, string key, CancellationToken cancellationToken)
    {
        if (await store.EndSituationAsync(subject, key, cancellationToken) is not { } ended)
            return null;

        var limits = memoryLimits.Value;
        var span = $" ({Day(DayOf(ended.Since))} to {Day(ended.Ends is { } last && last < Today ? last : Today)})";
        var text = ended.Text.Length + span.Length > limits.MaxSummaryLength
            ? ended.Text[..Math.Max(0, limits.MaxSummaryLength - span.Length - 3)].TrimEnd() + "..."
            : ended.Text;
        var memoryKey = MemoryKey.Sanitize("situation-" + ended.Key)!;
        // A full memory refuses the write, and the situation is ended all the same.
        await memories.WriteAsync(
            subject,
            new MemoryRecord(memoryKey, text + span, "", Now, ended.Origin, ended.Plugin),
            cancellationToken);
        return ended;
    }

    /// <summary>What a plugin reads of the person: its fields, those that hold something, and the situations that hold.</summary>
    public async Task<PersonProfile> ReadAsync(PluginProfile profile, string subject, CancellationToken cancellationToken)
    {
        var facts = await FactsAsync(profile, subject, cancellationToken);
        var holding = await HoldingAsync(subject, cancellationToken);
        return new PersonProfile
        {
            Fields = [.. PersonFieldCatalog.For(profile).Select(f => f.Field)],
            Facts = [.. facts.Select(f => FactOf(f.Field, f.Fact))],
            Situations = [.. holding.Select(SituationOf)],
        };
    }

    /// <summary>
    /// The block a turn of <paramref name="profile"/> reads before its conversation: the fields that hold something,
    /// a line each, then the situations that hold, each with when it began and how it ends, and once its check-back
    /// day has come, to ask whether it still holds. Null when there is neither. The situations stand here and not in
    /// the reminder: beside the message, a small model read past them ("Where's my car?" answered that it did not
    /// know), and here it reads them as it reads the profile.
    /// </summary>
    public async Task<string?> PreambleAsync(PluginProfile profile, string subject, CancellationToken cancellationToken)
    {
        var facts = await FactsAsync(profile, subject, cancellationToken);
        var holding = await HoldingAsync(subject, cancellationToken);
        if (facts.Count == 0 && holding.Count == 0)
            return null;

        var block = new StringBuilder("<person>\n")
            .Append("What you know about the person you are talking with. ")
            .Append(Profiles.BaseTools.UpdateProfile).Append(" and ").Append(Profiles.BaseTools.NoteSituation).Append(" change it.\n");
        foreach (var (field, fact) in facts)
            block.Append("- ").Append(field.Field.Label).Append(": ").Append(PersonValues.Render(fact, field.Field.Type)).Append('\n');
        if (holding.Count > 0)
        {
            block.Append("True for now:\n");
            var today = Today;
            foreach (var situation in holding)
            {
                block.Append("- ").Append(situation.Key).Append(": ").Append(situation.Text)
                    .Append(" (since ").Append(PersonValues.Words(Day(DayOf(situation.Since))));
                if (situation.Ends is { } ends)
                    block.Append(", until ").Append(PersonValues.Words(Day(ends)));
                if (situation.CheckBack is { } back && back <= today)
                    block.Append("; ask whether it still holds");
                block.Append(")\n");
            }
        }

        return block.Append("</person>").ToString();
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

    /// <summary>A stored situation as the wire shows it.</summary>
    public static PersonSituation SituationOf(SituationRecord situation) => new()
    {
        Key = situation.Key,
        Text = situation.Text,
        Since = situation.Since,
        Ends = situation.Ends is { } ends ? Day(ends) : null,
        CheckBack = situation.CheckBack is { } back ? Day(back) : null,
        Plugin = situation.Plugin,
    };

    /// <summary>The day <paramref name="at"/> falls on where the harness runs.</summary>
    public DateOnly DayOf(DateTimeOffset at) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, clock.LocalTimeZone).DateTime);

    internal static string Day(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
