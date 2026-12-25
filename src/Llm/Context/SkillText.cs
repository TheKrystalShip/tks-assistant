using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Context;

/// <summary>
/// The words by which a request says where a skill's text is: loaded above, or given way to make room. The tool that loads a
/// skill and the fitter that takes one out read each other's words here.
/// </summary>
public static class SkillText
{
    /// <summary>What the answer to a second load says of a text the conversation holds.</summary>
    public const string AlreadyLoaded = "is already loaded above";

    /// <summary>
    /// The line that stands in place of a skill's instructions, or of its reference <paramref name="file"/>, once they gave way,
    /// with the call that brings them back whole.
    /// </summary>
    public static string NoLongerLoaded(string name, string? file = null) => string.IsNullOrEmpty(file)
        ? $"{Skill}{name}' is no longer loaded; if you need its instructions again, load it with {ModelContextProjection.SkillTool.Name}, name \"{name}\"]"
        : $"{File}{file}' of skill '{name}' is no longer loaded; if you need it again, load it with {ModelContextProjection.SkillTool.Name}, name \"{name}\", file \"{file}\"]";

    /// <summary>The line that stands in place of a skill's text that a later call loaded again.</summary>
    public static string LoadedBelow(string name, string? file = null) =>
        (string.IsNullOrEmpty(file) ? $"{Skill}{name}'" : $"{File}{file}' of skill '{name}'") + " is loaded again below]";

    private const string Skill = "[Skill '";

    private const string File = "[File '";

    /// <summary>
    /// Whether <paramref name="message"/> holds the text of a skill, as the answer of the <c>skill</c> tool or after the result of
    /// the call it was loaded with. The answer to a second load, a failure and the line of a text that gave way hold none.
    /// </summary>
    public static bool In(LlmMessage message) =>
        message.Role == LlmRole.Tool
        && (message.Skill is not null
            || message.ToolName == ModelContextProjection.SkillTool
               && !IsRepeat(message.Content)
               && !message.Content.StartsWith("Error:", StringComparison.Ordinal)
               && message.Content != ContextFitter.DuplicateOutput
               && !message.Content.StartsWith(Skill, StringComparison.Ordinal)
               && !message.Content.StartsWith(File, StringComparison.Ordinal));

    /// <summary>Whether <paramref name="content"/> is the answer to a second load.</summary>
    internal static bool IsRepeat(string content) =>
        (content.StartsWith("Skill '", StringComparison.Ordinal) || content.StartsWith("File '", StringComparison.Ordinal))
        && content.Contains(AlreadyLoaded, StringComparison.Ordinal);
}
