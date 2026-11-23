using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>
/// Builds the prompt and the skills of a <see cref="PluginProfile"/> from a plugin's directory:
/// <list type="bullet">
/// <item><c>prompt.md</c>: the prompt appendix, markdown.</item>
/// <item><c>skills/&lt;name&gt;/SKILL.md</c>: one Agent Skill per directory, with the files under its
/// <c>references/</c> directory as the skill's reference files.</item>
/// <item><c>person.json</c>: the groups of the harness's base person fields the plugin reads, and its own person
/// fields (<see cref="ProfilePerson"/>).</item>
/// </list>
/// Each is optional; a directory with none is a plugin with no appendix, skills or person fields of its own. The tools, guards
/// and speech of a plugin are declared in code.
/// </summary>
public static class PluginProfileLoader
{
    /// <summary>The directory beside the binary a plugin's profile is read from unless it is configured otherwise.</summary>
    public const string DefaultDirectory = "profile";

    public const string PromptFile = "prompt.md";
    public const string SkillsDirectory = "skills";
    public const string SkillFile = "SKILL.md";
    public const string ReferencesDirectory = "references";
    public const string PersonFile = "person.json";

    /// <summary>The prompt and skills of the plugin <paramref name="id"/> that <paramref name="directory"/> holds.</summary>
    /// <exception cref="DirectoryNotFoundException">There is no such directory.</exception>
    /// <exception cref="InvalidDataException">A skill file is not what its name says it is; the message names the file.</exception>
    public static PluginProfile Load(string directory, string id, string version = "")
    {
        if (!Directory.Exists(directory))
            throw new DirectoryNotFoundException($"The plugin directory '{directory}' does not exist.");

        var prompt = Path.Combine(directory, PromptFile);
        var person = Person(Path.Combine(directory, PersonFile));
        return new PluginProfile
        {
            Id = id,
            Version = version,
            PromptAppendix = File.Exists(prompt) ? File.ReadAllText(prompt).Trim() : "",
            Skills = Skills(Path.Combine(directory, SkillsDirectory)),
            PersonGroups = person?.Groups is { Count: > 0 } groups ? groups : null,
            PersonFields = person?.Fields is { Count: > 0 } fields ? fields : null,
        };
    }

    private static ProfilePerson? Person(string path)
    {
        if (!File.Exists(path))
            return null;
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize(File.ReadAllText(path), AgentContractsJsonContext.Default.ProfilePerson);
        }
        catch (System.Text.Json.JsonException ex)
        {
            throw new InvalidDataException($"{path} is not a person declaration: {ex.Message}", ex);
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
