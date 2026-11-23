using System.Globalization;
using System.Text.RegularExpressions;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Person;

/// <summary>
/// The forms each type of person field takes, checked and written alike whether the model or the person wrote
/// the value: a refusal says what form the value takes, so the writer corrects it in one more try.
/// </summary>
public static partial class PersonValues
{
    /// <summary>A value of a field that holds one, in its stored form; a refusal says why not.</summary>
    public static Result<string> Value(PersonField field, string? raw, PersonOptions limits)
    {
        if (PersonFieldTypes.IsList(field.Type))
            return Result<string>.Failure($"'{field.Key}' is a list: give an entry's name and its details, not a value.");

        var text = Line(raw);
        if (text.Length == 0)
            return Result<string>.Failure($"'{field.Key}' needs a value.");
        if (text.Length > limits.MaxValueLength)
            return Result<string>.Failure($"That value is {text.Length} characters and the limit is {limits.MaxValueLength}.");

        switch (field.Type)
        {
            case PersonFieldTypes.Choice:
                var options = field.Options ?? [];
                return options.FirstOrDefault(o => string.Equals(o, text, StringComparison.OrdinalIgnoreCase)) is { } option
                    ? Result<string>.Success(option)
                    : Result<string>.Failure($"'{field.Key}' is one of: {string.Join(", ", options)}.");

            case PersonFieldTypes.Date:
                return Day(text) is { } day
                    ? Result<string>.Success(day)
                    : Result<string>.Failure($"'{field.Key}' is a date: yyyy-MM-dd, or MM-dd when the year is not known.");

            case PersonFieldTypes.Time:
                return Clock(text) is { } time
                    ? Result<string>.Success(time)
                    : Result<string>.Failure($"'{field.Key}' is a time of day: HH:mm, on a 24-hour clock.");

            case PersonFieldTypes.Hours:
                var span = SpanPattern().Match(text);
                return span.Success && Clock(span.Groups[1].Value) is { } from && Clock(span.Groups[2].Value) is { } to
                    ? Result<string>.Success($"{from}-{to}")
                    : Result<string>.Failure($"'{field.Key}' is a span of the day: HH:mm-HH:mm, on a 24-hour clock.");

            default:
                return Result<string>.Success(text);
        }
    }

    /// <summary>One entry of a list field, in its stored form; a refusal says why not.</summary>
    public static Result<PersonEntryRecord> Entry(PersonField field, PersonEntry entry, PersonOptions limits)
    {
        if (!PersonFieldTypes.IsList(field.Type))
            return Result<PersonEntryRecord>.Failure($"'{field.Key}' holds one value, not entries.");

        var name = Line(entry.Name);
        if (name.Length == 0)
            return Result<PersonEntryRecord>.Failure($"An entry of '{field.Key}' needs a name.");

        string? Attribute(string? raw) => Line(raw) is { Length: > 0 } text ? text : null;
        var relation = field.Type == PersonFieldTypes.People ? Attribute(entry.Relation) : null;
        var kind = field.Type == PersonFieldTypes.Pets ? Attribute(entry.Kind) : null;
        var address = field.Type == PersonFieldTypes.Places ? Attribute(entry.Address) : null;
        var birthday = field.Type == PersonFieldTypes.People ? Attribute(entry.Birthday) : null;

        if (new[] { name, relation, kind, address, birthday }.Any(a => a is { Length: var n } && n > limits.MaxValueLength))
            return Result<PersonEntryRecord>.Failure($"Each detail of an entry is at most {limits.MaxValueLength} characters.");
        if (birthday is not null)
        {
            if (Day(birthday) is not { } day)
                return Result<PersonEntryRecord>.Failure("A birthday is a date: yyyy-MM-dd, or MM-dd when the year is not known.");
            birthday = day;
        }

        return Result<PersonEntryRecord>.Success(new PersonEntryRecord(name, relation, kind, address, birthday));
    }

    /// <summary>Every entry of a list field, replacing the list; a refusal names the first entry at fault.</summary>
    public static Result<IReadOnlyList<PersonEntryRecord>> Entries(PersonField field, IReadOnlyList<PersonEntry> entries, PersonOptions limits)
    {
        if (entries.Count > limits.MaxEntries)
            return Result<IReadOnlyList<PersonEntryRecord>>.Failure($"'{field.Key}' holds at most {limits.MaxEntries} entries.");

        var written = new List<PersonEntryRecord>();
        foreach (var entry in entries)
        {
            var one = Entry(field, entry, limits);
            if (one.IsFailure)
                return Result<IReadOnlyList<PersonEntryRecord>>.Failure(one.Error!);
            if (written.Any(e => string.Equals(e.Name, one.Value!.Name, StringComparison.OrdinalIgnoreCase)))
                return Result<IReadOnlyList<PersonEntryRecord>>.Failure($"'{field.Key}' names '{one.Value!.Name}' twice.");
            written.Add(one.Value!);
        }

        return Result<IReadOnlyList<PersonEntryRecord>>.Success(written);
    }

    /// <summary>
    /// What a field holds, as one line: the value, or each entry with its details. A date is written in words
    /// ("2 May", "2 May 1990"): a small model read <c>05-02</c> as the fifth of February.
    /// </summary>
    public static string Render(PersonFactRecord fact, string? type = null)
    {
        if (fact.Entries is not { } entries)
            return type == PersonFieldTypes.Date && fact.Value is { } date ? Words(date) : fact.Value ?? "";

        return string.Join("; ", entries.Select(e =>
        {
            var details = new[] { e.Relation, e.Kind, e.Address, e.Birthday is { } b ? $"birthday {Words(b)}" : null }
                .Where(d => !string.IsNullOrEmpty(d)).ToList();
            return details.Count == 0 ? e.Name : $"{e.Name} ({string.Join(", ", details)})";
        }));
    }

    /// <summary>A stored date in words: "2 May" for <c>MM-dd</c>, "2 May 1990" for <c>yyyy-MM-dd</c>; anything else as it is.</summary>
    public static string Words(string date)
    {
        if (DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var full))
            return full.ToString("d MMMM yyyy", CultureInfo.InvariantCulture);
        return DateOnly.TryParseExact("2000-" + date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var partial)
            ? partial.ToString("d MMMM", CultureInfo.InvariantCulture)
            : date;
    }

    /// <summary>A date, <c>yyyy-MM-dd</c> or <c>MM-dd</c>, in that form; null when <paramref name="text"/> is neither.</summary>
    public static string? Day(string text)
    {
        if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var full))
            return full.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        // A leap year reads a 29 February that has no year.
        return DateOnly.TryParseExact("2000-" + text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var partial)
            ? partial.ToString("MM-dd", CultureInfo.InvariantCulture)
            : null;
    }

    private static string? Clock(string text) =>
        TimeOnly.TryParseExact(text.Trim(), ["H:mm", "HH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            ? time.ToString("HH:mm", CultureInfo.InvariantCulture)
            : null;

    private static string Line(string? raw) => string.Join(' ', (raw ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    [GeneratedRegex(@"^\s*(\d{1,2}:\d{2})\s*(?:-|–|to)\s*(\d{1,2}:\d{2})\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex SpanPattern();
}
