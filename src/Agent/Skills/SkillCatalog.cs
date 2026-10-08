using System.Text;
using System.Text.RegularExpressions;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Skills;

/// <summary>
/// The skills section of the system prompt: each skill's name and description and nothing more, so a
/// skill costs the cached prefix one line until the model loads it.
/// </summary>
public static class SkillCatalog
{
    /// <summary>The line that tells the model what the catalog is for.</summary>
    public const string LeadIn = "Use the use_skill tool to load a skill when a task matches its description.";

    /// <summary>
    /// The catalog block for <paramref name="skills"/>, sorted by name so the same set renders the
    /// same bytes whatever order a plugin lists it in. Empty when there are no skills.
    /// </summary>
    public static string Render(IReadOnlyList<ProfileSkill> skills)
    {
        if (skills.Count == 0)
            return string.Empty;

        var catalog = new StringBuilder(LeadIn).Append('\n').Append("<available_skills>\n");
        foreach (var skill in skills.OrderBy(s => s.Name, StringComparer.Ordinal))
            catalog
                .Append("<skill><name>").Append(Escape(skill.Name)).Append("</name><description>")
                .Append(Escape(skill.Description)).Append("</description></skill>\n");

        return catalog.Append("</available_skills>").ToString();
    }

    private static string Escape(string text) =>
        text.Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal);
}
