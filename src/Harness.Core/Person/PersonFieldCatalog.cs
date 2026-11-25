using System.Text.Json;
using System.Text.RegularExpressions;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Harness.Person;

/// <summary>A field a plugin's turns read, with the key the store files it under.</summary>
/// <param name="Field">The field as declared.</param>
/// <param name="StoreKey">
/// The key in the person's store: the field's own for a base field, the plugin's id and the key for the
/// plugin's own, so two plugins' fields of one name never meet.
/// </param>
public sealed record ReadField(PersonField Field, string StoreKey)
{
    public string Key => Field.Key;
}

/// <summary>
/// The person fields there are: the harness's base fields, read from the data it ships, and each plugin's own.
/// A plugin's turns read the base fields of <see cref="PersonGroups.Core"/> and of the groups its profile names,
/// then its own fields.
/// </summary>
public static partial class PersonFieldCatalog
{
    /// <summary>The most fields of its own a plugin may declare.</summary>
    public const int MaxPluginFields = 32;

    private const int MaxLabelLength = 60;
    private const int MaxQuestionLength = 200;
    private const int MaxOptions = 12;

    /// <summary>The base fields, in the order they are shown.</summary>
    public static IReadOnlyList<PersonField> Base { get; } = LoadBase();

    /// <summary>The groups of the base fields, in the order they first appear.</summary>
    public static IReadOnlyList<string> Groups { get; } = [.. Base.Select(f => f.Group).Distinct(StringComparer.Ordinal)];

    /// <summary>The fields a turn of <paramref name="profile"/> reads, in the order they are shown.</summary>
    public static IReadOnlyList<ReadField> For(PluginProfile profile)
    {
        var groups = new HashSet<string>(profile.PersonGroups ?? [], StringComparer.Ordinal) { PersonGroups.Core };
        var fields = Base.Where(f => groups.Contains(f.Group)).Select(f => new ReadField(f, f.Key)).ToList();
        fields.AddRange((profile.PersonFields ?? []).Select(f => new ReadField(f, $"{profile.Id}.{f.Key}")));
        return fields;
    }

    /// <summary>
    /// Whether the profile field filed under <paramref name="storeKey"/> travels to another harness of the person's
    /// as <paramref name="plugin"/>: a base field unless it stays on the device, and the plugin's own fields, never
    /// another plugin's.
    /// </summary>
    public static bool Syncs(string plugin, string storeKey) =>
        storeKey.StartsWith(plugin + ".", StringComparison.Ordinal)
        || Base.Any(f => f.Key == storeKey && f.DeviceOnly != true);

    /// <summary>The problems with the person fields and groups of <paramref name="profile"/>; empty when there are none.</summary>
    public static IReadOnlyList<string> Problems(PluginProfile profile)
    {
        var errors = new List<string>();
        foreach (var group in profile.PersonGroups ?? [])
            if (!Groups.Contains(group, StringComparer.Ordinal))
                errors.Add($"profile: personGroups names '{group}', which is not a group of the base fields ({string.Join(", ", Groups)})");

        var own = profile.PersonFields ?? [];
        if (own.Count > MaxPluginFields)
            errors.Add($"profile: personFields declares {own.Count} fields; at most {MaxPluginFields}");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < own.Count; i++)
        {
            var field = own[i];
            foreach (var problem in FieldProblems(field))
                errors.Add($"profile: personFields[{i}] {problem}");
            if (Base.Any(f => f.Key == field.Key))
                errors.Add($"profile: personFields[{i}] takes the key '{field.Key}' of a base field; the plugin reads it through personGroups");
            if (!seen.Add(field.Key))
                errors.Add($"profile: personFields[{i}] repeats the key '{field.Key}'");
        }

        return errors;
    }

    /// <summary>What is wrong with one field's declaration, as phrases to follow its position.</summary>
    public static IEnumerable<string> FieldProblems(PersonField field)
    {
        if (!FieldKey().IsMatch(field.Key ?? "") || field.Key!.Length > PersonField.MaxKeyLength)
            yield return $"key '{field.Key}' must be lowercase letters, digits and single hyphens, at most {PersonField.MaxKeyLength} characters";
        if (string.IsNullOrWhiteSpace(field.Label) || field.Label.Length > MaxLabelLength)
            yield return $"label is required, at most {MaxLabelLength} characters";
        if ((field.Question ?? "").Length > MaxQuestionLength)
            yield return $"question is at most {MaxQuestionLength} characters";
        if (!PersonFieldTypes.All.Contains(field.Type))
            yield return $"type '{field.Type}' is one of {string.Join(", ", PersonFieldTypes.All)}";
        else if (field.Type == PersonFieldTypes.Choice)
        {
            if (field.Options is not { Count: >= 2 } options || options.Count > MaxOptions)
                yield return $"a choice has 2 to {MaxOptions} options";
            else if (options.Any(string.IsNullOrWhiteSpace) || options.Distinct(StringComparer.OrdinalIgnoreCase).Count() != options.Count)
                yield return "a choice's options are distinct and not blank";
        }
        else if (field.Options is { Count: > 0 })
            yield return "only a choice has options";
    }

    private static IReadOnlyList<PersonField> LoadBase()
    {
        using var stream = typeof(PersonFieldCatalog).Assembly.GetManifestResourceStream("TheKrystalShip.Harness.Person.base-fields.json")
            ?? throw new InvalidOperationException("The base person fields are missing from the harness's assembly.");
        return JsonSerializer.Deserialize(stream, AgentContractsJsonContext.Default.IReadOnlyListPersonField)
            ?? throw new InvalidOperationException("The base person fields are not a list of fields.");
    }

    [GeneratedRegex("^[a-z0-9]+(-[a-z0-9]+)*$")]
    private static partial Regex FieldKey();
}
