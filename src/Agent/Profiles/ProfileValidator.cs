using System.Text.RegularExpressions;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Agent.Profiles;

/// <summary>The bounds a profile is validated against.</summary>
public sealed record ProfileValidationOptions
{
    /// <summary>The default for <see cref="MaxSkillBodyChars"/>.</summary>
    public const int DefaultMaxSkillBodyChars = 16_000;

    /// <summary>The most characters one skill body, and one skill reference file, may hold.</summary>
    public int MaxSkillBodyChars { get; init; } = DefaultMaxSkillBodyChars;
}

/// <summary>
/// Checks a <see cref="PluginProfile"/> before the harness accepts it. Every problem found is
/// returned, each naming the tool or skill at fault, so a plugin fixes its profile in one pass.
/// </summary>
public static partial class ProfileValidator
{
    private const int MaxNameLength = 64;
    private const int MaxToolTimeoutSeconds = 3600;
    private const int MaxTitleLength = 120;
    private const int MaxReferencePathLength = 200;

    /// <summary>The problems with <paramref name="profile"/>; empty when it is acceptable.</summary>
    /// <param name="profile">The profile a plugin registered.</param>
    /// <param name="baseToolNames">The names of the harness's own tools, which a plugin tool may not take.</param>
    /// <param name="options">The bounds; the defaults apply when null.</param>
    public static IReadOnlyList<string> Validate(
        PluginProfile profile, IReadOnlySet<string> baseToolNames, ProfileValidationOptions? options = null)
    {
        options ??= new ProfileValidationOptions();
        var errors = new List<string>();

        if (!PluginId().IsMatch(profile.Id ?? "") || profile.Id!.Length > MaxNameLength)
            errors.Add($"profile: the id '{profile.Id}' must be lowercase letters, digits and single hyphens, "
                       + $"at most {MaxNameLength} characters");

        ValidateTools(profile.Tools ?? [], baseToolNames, errors);
        ValidateSkills(profile.Skills ?? [], profile.Tools ?? [], options, errors);

        if (profile.Steps is <= 0)
            errors.Add("profile: steps must be positive");
        if (profile.ToolTimeout is not null && profile.ToolTimeout is not (ToolTimeouts.Error or ToolTimeouts.Interrupt))
            errors.Add($"profile: toolTimeout must be {ToolTimeouts.Error} or {ToolTimeouts.Interrupt}");
        if (profile.BudgetWarningRatio is { } ratio && !(ratio > 0 && ratio < 1))
            errors.Add("profile: budgetWarningRatio must be strictly between 0 and 1");
        else if (profile.BudgetWarningRatio is not null && profile.Steps is null)
            errors.Add("profile: budgetWarningRatio needs steps, the limit it is a share of");
        ValidateRules("permissions", profile.Permissions, errors);
        ValidateRules("unattended", profile.Unattended, errors);
        return errors;
    }

    private static void ValidateRules(string field, IReadOnlyList<PermissionRule>? rules, List<string> errors)
    {
        if (rules is null)
            return;

        for (var i = 0; i < rules.Count; i++)
        {
            var rule = rules[i];
            if (string.IsNullOrWhiteSpace(rule.Permission))
                errors.Add($"profile: {field}[{i}].permission is required");
            if (string.IsNullOrEmpty(rule.Pattern))
                errors.Add($"profile: {field}[{i}].pattern is required");
            if (!PermissionActions.All.Contains(rule.Action))
                errors.Add($"profile: {field}[{i}].action is one of {string.Join(", ", PermissionActions.All)}");
        }
    }

    private static void ValidateTools(
        IReadOnlyList<ProfileTool> tools, IReadOnlySet<string> baseToolNames, List<string> errors)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < tools.Count; index++)
        {
            var tool = tools[index];
            var label = string.IsNullOrEmpty(tool.Name) ? $"tools[{index}]" : $"tool '{tool.Name}'";

            if (!ToolName().IsMatch(tool.Name ?? "") || tool.Name!.Length > MaxNameLength)
                errors.Add($"{label}: the name must be lowercase letters, digits and underscores, "
                           + $"1 to {MaxNameLength} characters");
            else if (!seen.Add(tool.Name))
                errors.Add($"{label}: the name is used by more than one tool");

            if (!string.IsNullOrEmpty(tool.Name) && baseToolNames.Contains(tool.Name))
                errors.Add($"{label}: the name is one of the harness's own tools");

            if (string.IsNullOrWhiteSpace(tool.Description))
                errors.Add($"{label}: the description is empty");

            foreach (var problem in ToolSchema.Problems(tool.Parameters))
                errors.Add($"{label}: {problem}");

            if (!ToolClasses.All.Contains(tool.Class))
                errors.Add($"{label}: the class '{tool.Class}' must be one of {string.Join(", ", ToolClasses.All)}");

            if (tool.ResultLimit is <= 0)
                errors.Add($"{label}: resultLimit must be positive");

            if (tool.TimeoutSeconds is <= 0 or > MaxToolTimeoutSeconds)
                errors.Add($"{label}: timeoutSeconds must be between 1 and {MaxToolTimeoutSeconds}");

            if (tool.Title is { } title)
            {
                if (string.IsNullOrWhiteSpace(title) || title.Length > MaxTitleLength)
                    errors.Add($"{label}: the title must be 1 to {MaxTitleLength} characters");
                var arguments = ToolSchema.ReadParameters(tool.Parameters).Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
                foreach (var name in ToolTitle.Names(title).Where(n => !arguments.Contains(n)))
                    errors.Add($"{label}: the title names '{name}', which is not one of the tool's arguments");
            }
        }
    }

    private static void ValidateSkills(
        IReadOnlyList<ProfileSkill> skills, IReadOnlyList<ProfileTool> tools, ProfileValidationOptions options, List<string> errors)
    {
        var toolNames = tools.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < skills.Count; index++)
        {
            var skill = skills[index];
            var label = string.IsNullOrEmpty(skill.Name) ? $"skills[{index}]" : $"skill '{skill.Name}'";

            if (!SkillName().IsMatch(skill.Name ?? "") || skill.Name!.Length > ProfileSkill.MaxNameLength)
                errors.Add($"{label}: the name must be lowercase letters, digits and single hyphens, not "
                           + $"starting or ending with a hyphen, at most {ProfileSkill.MaxNameLength} characters");
            else if (ReservedSkillNames.Contains(skill.Name))
                errors.Add($"{label}: the name is one the harness keeps for its own skill");
            else if (!seen.Add(skill.Name))
                errors.Add($"{label}: the name is used by more than one skill");

            if (string.IsNullOrWhiteSpace(skill.Description))
                errors.Add($"{label}: the description is empty");
            else if (skill.Description.Length > ProfileSkill.MaxDescriptionLength)
                errors.Add($"{label}: the description is {skill.Description.Length} characters; "
                           + $"the most is {ProfileSkill.MaxDescriptionLength}");

            if (string.IsNullOrWhiteSpace(skill.Body))
                errors.Add($"{label}: the body is empty");
            else if (skill.Body.Length > options.MaxSkillBodyChars)
                errors.Add($"{label}: the body is {skill.Body.Length} characters; "
                           + $"the most is {options.MaxSkillBodyChars}");

            foreach (var allowed in skill.AllowedTools ?? [])
                if (!toolNames.Contains(allowed) && allowed != ReservedToolNames.WriteKnowledge)
                    errors.Add($"{label}: allowed-tools names '{allowed}', which is not a tool of the profile");

            foreach (var (path, content) in skill.References ?? new Dictionary<string, string>())
            {
                if (!ReferencePathIsSound(path))
                    errors.Add($"{label}: the reference path '{path}' must be relative, within the skill, "
                               + $"and at most {MaxReferencePathLength} characters");
                if ((content ?? "").Length > options.MaxSkillBodyChars)
                    errors.Add($"{label}: the reference '{path}' is {content!.Length} characters; "
                               + $"the most is {options.MaxSkillBodyChars}");
            }
        }
    }

    private static bool ReferencePathIsSound(string path) =>
        !string.IsNullOrWhiteSpace(path)
        && path.Length <= MaxReferencePathLength
        && !path.StartsWith('/')
        && !path.Contains('\\')
        && !path.Split('/').Any(segment => segment.Length == 0 || segment is "." or "..");

    [GeneratedRegex("^[a-z0-9]+(-[a-z0-9]+)*$")]
    private static partial Regex PluginId();

    [GeneratedRegex("^[a-z0-9_]+$")]
    private static partial Regex ToolName();

    [GeneratedRegex("^[a-z0-9]+(-[a-z0-9]+)*$")]
    private static partial Regex SkillName();
}
