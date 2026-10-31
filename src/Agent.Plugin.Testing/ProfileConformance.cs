using System.Text.Json;
using System.Text.Json.Serialization;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Plugin.Testing;

/// <summary>What <see cref="ProfileConformance"/> holds a profile to beyond its baseline.</summary>
public sealed class ProfileConformanceOptions
{
    /// <summary>Whether every tool must declare the title its surface shows beside a call.</summary>
    public bool RequireTitles { get; set; }
}

/// <summary>A profile that is not what it was signed off as, or is malformed. <see cref="Exception.Message"/> lists every fault.</summary>
public sealed class ProfileConformanceException(IReadOnlyList<string> faults)
    : Exception("The profile does not conform:\n- " + string.Join("\n- ", faults))
{
    public IReadOnlyList<string> Faults { get; } = faults;
}

/// <summary>
/// The test every plugin keeps of the profile it composes: that it is what was last signed off (a committed
/// baseline of the profile the harness first registered), that it is well formed, and that it takes no name the
/// harness keeps. A tool, a guard or a speech setting cannot change what the model reads without this
/// saying which part changed.
/// </summary>
/// <remarks>
/// Setting the environment variable <c>TKS_UPDATE_PROFILE_BASELINE=1</c> writes the profile to the baseline
/// path instead of comparing, for the run that signs a deliberate change off.
/// </remarks>
public static class ProfileConformance
{
    /// <summary>The environment variable that rewrites the baseline.</summary>
    public const string UpdateVariable = "TKS_UPDATE_PROFILE_BASELINE";

    private static readonly System.Text.RegularExpressions.Regex ToolName = new("^[a-z][a-z0-9_]*$");

    /// <summary>Holds <paramref name="profile"/> to its baseline at <paramref name="baselinePath"/> and to the shape every profile has.</summary>
    /// <exception cref="ProfileConformanceException">The profile differs from the baseline or is malformed.</exception>
    public static void Assert(PluginProfile profile, string baselinePath, ProfileConformanceOptions? options = null)
    {
        if (Environment.GetEnvironmentVariable(UpdateVariable) == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(baselinePath))!);
            File.WriteAllText(baselinePath, profile.ToJson());
            return;
        }

        var faults = new List<string>();
        Shape(profile, options ?? new ProfileConformanceOptions(), faults);
        Baseline(profile, baselinePath, faults);
        if (faults.Count > 0)
            throw new ProfileConformanceException(faults);
    }

    private static void Shape(PluginProfile profile, ProfileConformanceOptions options, List<string> faults)
    {
        if (PluginProfile.FromJson(profile.ToJson())?.ContentHash() != profile.ContentHash())
            faults.Add("the profile does not hash the same after a round trip through its JSON");

        foreach (var tool in profile.Tools)
        {
            if (!ToolName.IsMatch(tool.Name))
                faults.Add($"{tool.Name}: a tool name is lowercase letters, digits and underscores, starting with a letter");
            if (ReservedToolNames.Contains(tool.Name))
                faults.Add($"{tool.Name}: the harness keeps that name for itself");
            if (string.IsNullOrWhiteSpace(tool.Description))
                faults.Add($"{tool.Name}: no description");
            if (!ToolClasses.All.Contains(tool.Class))
                faults.Add($"{tool.Name}: class '{tool.Class}' is not one of {string.Join(", ", ToolClasses.All)}");
            if (options.RequireTitles && string.IsNullOrWhiteSpace(tool.Title))
                faults.Add($"{tool.Name}: no title");

            var schema = ReadSchema(tool);
            if (schema is null || schema.Type is not ["object"])
            {
                faults.Add($"{tool.Name}: the parameters are not an object schema");
                continue;
            }

            var declared = schema.Properties ?? [];
            foreach (var name in schema.Required ?? [])
                if (!declared.ContainsKey(name))
                    faults.Add($"{tool.Name}: required parameter '{name}' is not declared");

            foreach (var (name, parameter) in declared)
            {
                if (parameter.Type is not { Length: > 0 })
                    faults.Add($"{tool.Name}.{name}: no type");
                if (string.IsNullOrWhiteSpace(parameter.Description))
                    faults.Add($"{tool.Name}.{name}: no description");
            }
        }

        foreach (var duplicate in profile.Tools.GroupBy(t => t.Name, StringComparer.Ordinal).Where(g => g.Count() > 1))
            faults.Add($"{duplicate.Key}: declared more than once");
    }

    private static ToolSchemaView? ReadSchema(ProfileTool tool)
    {
        try
        {
            return tool.Parameters.ValueKind == JsonValueKind.Object
                ? JsonSerializer.Deserialize(tool.Parameters, ConformanceJson.Default.ToolSchemaView)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void Baseline(PluginProfile profile, string baselinePath, List<string> faults)
    {
        if (!File.Exists(baselinePath))
        {
            faults.Add($"there is no baseline at {baselinePath}; run once with {UpdateVariable}=1 to write it");
            return;
        }

        PluginProfile baseline;
        try
        {
            baseline = PluginProfile.FromJson(File.ReadAllText(baselinePath)) ?? new PluginProfile();
        }
        catch (JsonException ex)
        {
            faults.Add($"the baseline at {baselinePath} is not a profile: {ex.Message}");
            return;
        }

        // The version is the assembly's, so the baseline is compared at the version the plugin reports now.
        baseline.Version = profile.Version;

        if (baseline.Id != profile.Id)
            faults.Add($"id: was '{baseline.Id}', is '{profile.Id}'");
        if (baseline.PromptAppendix != profile.PromptAppendix)
            faults.Add("the prompt appendix differs from the baseline");
        if (Hash(new PluginProfile { Guards = baseline.Guards }) != Hash(new PluginProfile { Guards = profile.Guards }))
            faults.Add("the guard data differs from the baseline");
        if (Hash(new PluginProfile { Speech = baseline.Speech }) != Hash(new PluginProfile { Speech = profile.Speech }))
            faults.Add("the speech declaration differs from the baseline");

        Compare("skill", baseline.Skills.Select(s => (s.Name, Hash(new PluginProfile { Skills = [s] }))), profile.Skills.Select(s => (s.Name, Hash(new PluginProfile { Skills = [s] }))), faults);
        Compare("tool", baseline.Tools.Select(t => (t.Name, Hash(new PluginProfile { Tools = [t] }))), profile.Tools.Select(t => (t.Name, Hash(new PluginProfile { Tools = [t] }))), faults);

        if (faults.Count == 0 && baseline.ContentHash() != profile.ContentHash())
            faults.Add("the profile differs from the baseline in a way no part above names");
    }

    private static string Hash(PluginProfile part) => part.ContentHash();

    // Names present on one side only, parts that changed, and an order that moved.
    private static void Compare(string kind, IEnumerable<(string Name, string Hash)> was, IEnumerable<(string Name, string Hash)> now, List<string> faults)
    {
        var before = was.ToList();
        var after = now.ToList();
        foreach (var gone in before.Select(b => b.Name).Except(after.Select(a => a.Name)))
            faults.Add($"{kind} '{gone}' is in the baseline and no longer in the profile");
        foreach (var added in after.Select(a => a.Name).Except(before.Select(b => b.Name)))
            faults.Add($"{kind} '{added}' is in the profile and not in the baseline");
        foreach (var (name, hash) in after)
            if (before.FirstOrDefault(b => b.Name == name) is { Name: not null } same && same.Hash != hash)
                faults.Add($"{kind} '{name}' differs from the baseline");

        var common = before.Select(b => b.Name).Intersect(after.Select(a => a.Name)).ToList();
        if (!common.SequenceEqual(after.Select(a => a.Name).Where(common.Contains)))
            faults.Add($"the {kind}s are in a different order from the baseline");
    }
}

/// <summary>The part of a tool's JSON schema a conformance check reads.</summary>
internal sealed record ToolSchemaView(
    [property: JsonConverter(typeof(StringOrStringsConverter))] string[]? Type,
    Dictionary<string, ParameterView>? Properties,
    string[]? Required);

internal sealed record ParameterView(
    [property: JsonConverter(typeof(StringOrStringsConverter))] string[]? Type,
    string? Description);

/// <summary>A JSON Schema <c>type</c>: one name or a list of them.</summary>
internal sealed class StringOrStringsConverter : JsonConverter<string[]>
{
    public override string[]? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.String:
                return [reader.GetString()!];
            case JsonTokenType.StartArray:
                var names = new List<string>();
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    if (reader.TokenType == JsonTokenType.String)
                        names.Add(reader.GetString()!);
                    else
                        reader.Skip();
                }

                return [.. names];
            default:
                reader.Skip();
                return null;
        }
    }

    public override void Write(Utf8JsonWriter writer, string[] value, JsonSerializerOptions options) =>
        throw new NotSupportedException();
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(ToolSchemaView))]
internal sealed partial class ConformanceJson : JsonSerializerContext;
