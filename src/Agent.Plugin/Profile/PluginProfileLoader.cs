using System.Text.Json;
using System.Text.Json.Serialization;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>Reads the JSON files of a plugin's directory; comments and trailing commas are allowed in them.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(List<ProfileTool>))]
[JsonSerializable(typeof(ProfileGuards))]
[JsonSerializable(typeof(ProfileSpeech))]
internal sealed partial class PluginFileJsonContext : JsonSerializerContext;

/// <summary>
/// Builds a <see cref="PluginProfile"/> from a plugin's directory:
/// <list type="bullet">
/// <item><c>prompt.md</c>: the prompt appendix, markdown.</item>
/// <item><c>tools.json</c>: the tool catalog, an array of tools in the profile's own shape
/// (<c>name</c>, <c>description</c>, <c>parameters</c> as a JSON Schema, <c>class</c>, <c>timeoutSeconds</c>, ...).</item>
/// <item><c>guards.json</c>: the reply-guard data, in the profile's <c>guards</c> shape.</item>
/// <item><c>speech.json</c>: the plugin's speech, in the profile's <c>speech</c> shape: the Kokoro
/// <c>voice</c> its replies are spoken in and the fixed <c>vocabulary</c> its people say.</item>
/// <item><c>skills/&lt;name&gt;/SKILL.md</c>: one Agent Skill per directory, with the files under its
/// <c>references/</c> directory as the skill's reference files.</item>
/// </list>
/// Every file is optional; a directory with none of them is a plugin with no appendix, tools or skills.
/// A plugin written with the framework keeps only <c>prompt.md</c> and <c>skills/</c> here; its tools,
/// guards and speech are declared in code.
/// </summary>
public static class PluginProfileLoader
{
    /// <summary>The directory beside the binary a plugin's profile is read from unless it is configured otherwise.</summary>
    public const string DefaultDirectory = "profile";

    public const string PromptFile = "prompt.md";
    public const string ToolsFile = "tools.json";
    public const string GuardsFile = "guards.json";
    public const string SpeechFile = "speech.json";
    public const string SkillsDirectory = "skills";
    public const string SkillFile = "SKILL.md";
    public const string ReferencesDirectory = "references";

    /// <summary>The profile of the plugin <paramref name="id"/> that <paramref name="directory"/> holds.</summary>
    /// <exception cref="DirectoryNotFoundException">There is no such directory.</exception>
    /// <exception cref="InvalidDataException">A file is not what its name says it is; the message names the file.</exception>
    public static PluginProfile Load(string directory, string id, string version = "")
    {
        if (!Directory.Exists(directory))
            throw new DirectoryNotFoundException($"The plugin directory '{directory}' does not exist.");

        return new PluginProfile
        {
            Id = id,
            Version = version,
            PromptAppendix = Read(directory, PromptFile)?.Trim() ?? "",
            Tools = Parse(directory, ToolsFile, PluginFileJsonContext.Default.ListProfileTool) ?? [],
            Guards = Parse(directory, GuardsFile, PluginFileJsonContext.Default.ProfileGuards) ?? new ProfileGuards(),
            Speech = Parse(directory, SpeechFile, PluginFileJsonContext.Default.ProfileSpeech),
            Skills = Skills(Path.Combine(directory, SkillsDirectory)),
        };
    }

    private static string? Read(string directory, string file)
    {
        var path = Path.Combine(directory, file);
        return File.Exists(path) ? File.ReadAllText(path) : null;
    }

    private static T? Parse<T>(string directory, string file, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type)
        where T : class
    {
        var text = Read(directory, file);
        if (text is null)
            return null;

        try
        {
            return JsonSerializer.Deserialize(text, type);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"{Path.Combine(directory, file)} is not valid: {ex.Message}", ex);
        }
    }

    private static List<ProfileSkill> Skills(string directory)
    {
        var skills = new List<ProfileSkill>();
        if (!Directory.Exists(directory))
            return skills;

        foreach (var skillDirectory in Directory.EnumerateDirectories(directory).Order(StringComparer.Ordinal))
        {
            var path = Path.Combine(skillDirectory, SkillFile);
            if (!File.Exists(path))
                continue;

            var skill = SkillMarkdown.Parse(File.ReadAllText(path), path);
            skill.References = References(skillDirectory);
            skills.Add(skill);
        }

        return skills;
    }

    private static Dictionary<string, string> References(string skillDirectory)
    {
        var references = new Dictionary<string, string>(StringComparer.Ordinal);
        var root = Path.Combine(skillDirectory, ReferencesDirectory);
        if (!Directory.Exists(root))
            return references;

        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
            references[Path.GetRelativePath(skillDirectory, file).Replace('\\', '/')] = File.ReadAllText(file);
        return references;
    }
}
