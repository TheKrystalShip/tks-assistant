namespace TheKrystalShip.Agent.Contracts;

/// <summary>
/// One field of what the assistant knows about a person: a fixed, typed fact such as their name, their home
/// or the people close to them. The harness ships the base fields; a plugin's profile adds its own
/// (<see cref="PluginProfile.PersonFields"/>). Code knows the types and no field, so a new field is data.
/// </summary>
public sealed record PersonField
{
    /// <summary>The longest a field key may be.</summary>
    public const int MaxKeyLength = 40;

    /// <summary>Lowercase letters, digits and single hyphens; the name the model writes the field by.</summary>
    public string Key { get; set; } = "";

    /// <summary>What the field is called where it is shown, to the model and to the person.</summary>
    public string Label { get; set; } = "";

    /// <summary>One of <see cref="PersonFieldTypes"/>.</summary>
    public string Type { get; set; } = PersonFieldTypes.Text;

    /// <summary>
    /// The group a base field belongs to; a plugin reads the <see cref="PersonGroups.Core"/> group and the
    /// groups its profile names. A plugin's own field needs none.
    /// </summary>
    public string Group { get; set; } = "";

    /// <summary>How the assistant asks for the field, as one question.</summary>
    public string Question { get; set; } = "";

    /// <summary>The values a <see cref="PersonFieldTypes.Choice"/> field takes; null for every other type.</summary>
    public IReadOnlyList<string>? Options { get; set; }

    /// <summary>Whether the field stays on the device that holds it whenever a profile is shared; null or false shares it.</summary>
    public bool? DeviceOnly { get; set; }
}

/// <summary>The types a <see cref="PersonField"/> holds.</summary>
public static class PersonFieldTypes
{
    /// <summary>Free text.</summary>
    public const string Text = "text";

    /// <summary>One of the field's <see cref="PersonField.Options"/>.</summary>
    public const string Choice = "choice";

    /// <summary>A date, <c>yyyy-MM-dd</c>.</summary>
    public const string Date = "date";

    /// <summary>A time of day, <c>HH:mm</c>.</summary>
    public const string Time = "time";

    /// <summary>A span of the day, <c>HH:mm-HH:mm</c>, which may run past midnight.</summary>
    public const string Hours = "hours";

    /// <summary>An address, written as the person would give it to a map.</summary>
    public const string Place = "place";

    /// <summary>A list of people, each a name, how they are related to the person, and a birthday.</summary>
    public const string People = "people";

    /// <summary>A list of places, each a name and an address.</summary>
    public const string Places = "places";

    /// <summary>A list of pets, each a name and a kind.</summary>
    public const string Pets = "pets";

    /// <summary>Every type.</summary>
    public static IReadOnlyList<string> All { get; } = [Text, Choice, Date, Time, Hours, Place, People, Places, Pets];

    /// <summary>Whether a field of <paramref name="type"/> holds a list of entries rather than one value.</summary>
    public static bool IsList(string type) => type is People or Places or Pets;
}

/// <summary>
/// A plugin's <c>person.json</c>: the groups of base fields it reads and its own fields, as its profile directory
/// holds them (<see cref="PluginProfile.PersonGroups"/>, <see cref="PluginProfile.PersonFields"/>).
/// </summary>
public sealed record ProfilePerson
{
    public IReadOnlyList<string>? Groups { get; set; }

    public IReadOnlyList<PersonField>? Fields { get; set; }
}

/// <summary>The groups of the base fields that are not a plugin's to choose.</summary>
public static class PersonGroups
{
    /// <summary>The fields every plugin reads: what to call the person, their languages, time zone and how they want answers.</summary>
    public const string Core = "core";
}

/// <summary>One entry of a list field: a person, a place or a pet.</summary>
public sealed record PersonEntry
{
    /// <summary>The entry's name, which identifies it within its list.</summary>
    public string Name { get; set; } = "";

    /// <summary>A person's relation to the person the profile is about ("sister", "boss").</summary>
    public string? Relation { get; set; }

    /// <summary>A pet's kind ("dog").</summary>
    public string? Kind { get; set; }

    /// <summary>A place's address.</summary>
    public string? Address { get; set; }

    /// <summary>A person's birthday, <c>yyyy-MM-dd</c>, or <c>MM-dd</c> when the year is not known.</summary>
    public string? Birthday { get; set; }
}

/// <summary>A field of a person's profile that holds something.</summary>
public sealed record PersonFact
{
    /// <summary>The field's key.</summary>
    public string Key { get; set; } = "";

    /// <summary>The value of a field that holds one value; null for a list.</summary>
    public string? Value { get; set; }

    /// <summary>The entries of a list field; null for a field that holds one value.</summary>
    public IReadOnlyList<PersonEntry>? Entries { get; set; }

    public DateTimeOffset WrittenAt { get; set; }

    /// <summary>The plugin that wrote it.</summary>
    public string Plugin { get; set; } = "";
}

/// <summary>
/// Something true of a person for now: the car in the garage, a holiday, an injury. It holds until its end
/// date, or until it is ended; a check-back date is when the assistant asks whether it still holds.
/// </summary>
public sealed record PersonSituation
{
    /// <summary>The slug it is filed under: lowercase letters, digits and single hyphens.</summary>
    public string Key { get; set; } = "";

    /// <summary>What holds, in one line.</summary>
    public string Text { get; set; } = "";

    /// <summary>When it was noted.</summary>
    public DateTimeOffset Since { get; set; }

    /// <summary>The last day it holds, <c>yyyy-MM-dd</c>; null when it holds until it is ended.</summary>
    public string? Ends { get; set; }

    /// <summary>The day to ask whether it still holds, <c>yyyy-MM-dd</c>; null when nobody asks.</summary>
    public string? CheckBack { get; set; }

    /// <summary>The plugin that noted it.</summary>
    public string Plugin { get; set; } = "";
}

/// <summary>
/// What the assistant knows about a person, as one plugin reads it: the fields the plugin reads, the ones that
/// hold something among them, and the situations that hold today.
/// </summary>
public sealed record PersonProfile
{
    /// <summary>Every field the plugin reads, in the order they are shown: the base fields of its groups, then its own.</summary>
    public IReadOnlyList<PersonField> Fields { get; set; } = [];

    /// <summary>The fields that hold something, in the order of <see cref="Fields"/>.</summary>
    public IReadOnlyList<PersonFact> Facts { get; set; } = [];

    /// <summary>The situations that hold today, the most recently noted first.</summary>
    public IReadOnlyList<PersonSituation> Situations { get; set; } = [];
}

/// <summary>The body of the request that sets one field. The key is the route's.</summary>
public sealed record PersonFactWrite
{
    /// <summary>The value of a field that holds one value.</summary>
    public string? Value { get; set; }

    /// <summary>Every entry of a list field, replacing the list.</summary>
    public IReadOnlyList<PersonEntry>? Entries { get; set; }
}

/// <summary>The body of the request that notes a situation. The key is the route's.</summary>
public sealed record PersonSituationWrite
{
    /// <summary>Required: what holds, in one line.</summary>
    public string? Text { get; set; }

    /// <summary>The last day it holds, <c>yyyy-MM-dd</c>.</summary>
    public string? Ends { get; set; }

    /// <summary>The day to ask whether it still holds, <c>yyyy-MM-dd</c>.</summary>
    public string? CheckBack { get; set; }
}
