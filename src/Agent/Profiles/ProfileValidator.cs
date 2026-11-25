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
    private const int MaxVerbLength = 40;
    private const int MaxVerbs = 64;
    private const int MaxPhraseLength = 80;
    private const int MaxReferencePathLength = 200;
    private const int MaxClaimPatterns = 8;
    private const int MaxClaimPatternLength = 400;

    // Each probe must finish well inside the time a reply may spend on the pattern.
    private static readonly TimeSpan ClaimProbeTimeout = TimeSpan.FromMilliseconds(500);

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
        ValidateGuards(profile.Guards ?? new ProfileGuards(), errors);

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
                if (!toolNames.Contains(allowed))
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

    private static void ValidateGuards(ProfileGuards guards, List<string> errors)
    {
        foreach (var (toolClass, limit) in guards.PerMessageLimits ?? new Dictionary<string, int>())
        {
            if (!ToolClasses.All.Contains(toolClass))
                errors.Add($"guards: perMessageLimits names the class '{toolClass}', which must be one of "
                           + string.Join(", ", ToolClasses.All));
            if (limit < 0)
                errors.Add($"guards: the perMessageLimits entry for '{toolClass}' must not be negative");
        }

        ValidateClaimPatterns(guards.Claims ?? [], errors);

        if (guards.ActionClaims is not { } claims)
            return;

        if (claims.CompletedVerbs is not { Count: > 0 } && claims.ClaimPhrases is not { Count: > 0 })
            errors.Add("guards: actionClaims needs at least one completed verb or claim phrase");

        CheckVerbs("completed", claims.CompletedVerbs ?? [], errors);
        CheckVerbs("offered", claims.OfferedVerbs ?? [], errors);
        CheckPhrases(claims.ClaimPhrases ?? [], errors);
    }

    private static void CheckPhrases(IReadOnlyList<string> phrases, List<string> errors)
    {
        if (phrases.Count > MaxVerbs)
            errors.Add($"guards: actionClaims lists {phrases.Count} claim phrases; the most is {MaxVerbs}");

        foreach (var phrase in phrases)
            if (string.IsNullOrWhiteSpace(phrase) || phrase.Length > MaxPhraseLength || !PhraseText().IsMatch(phrase))
                errors.Add($"guards: the claim phrase '{phrase}' must be letters, spaces, hyphens and apostrophes, "
                           + $"1 to {MaxPhraseLength} characters");
    }

    // Pathological inputs a backtracking pattern chokes on: a long run that nearly matches, and a long run of
    // short words. A legitimate pattern finishes each in a few milliseconds.
    private static readonly string[] BacktrackingProbes =
    [
        new string('a', 6000) + "!",
        string.Concat(Enumerable.Repeat("ab ", 3000)) + "!",
        string.Concat(Enumerable.Repeat("(", 2000)) + string.Concat(Enumerable.Repeat("a", 2000)),
    ];

    private static void ValidateClaimPatterns(IReadOnlyList<ClaimPattern> patterns, List<string> errors)
    {
        if (patterns.Count > MaxClaimPatterns)
            errors.Add($"guards: claims lists {patterns.Count} patterns; the most is {MaxClaimPatterns}");

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var claim in patterns)
        {
            var label = string.IsNullOrWhiteSpace(claim.Name) ? "a claim pattern" : $"the claim pattern '{claim.Name}'";
            if (string.IsNullOrWhiteSpace(claim.Name) || claim.Name.Length > MaxNameLength || !SkillName().IsMatch(claim.Name))
                errors.Add($"guards: a claim pattern name must be lowercase letters, digits and hyphens, 1 to {MaxNameLength} characters");
            else if (!names.Add(claim.Name))
                errors.Add($"guards: the claim pattern name '{claim.Name}' is used twice");

            if (!string.IsNullOrEmpty(claim.Against) && !ClaimSources.All.Contains(claim.Against))
                errors.Add($"guards: {label} is held against '{claim.Against}', which must be one of {string.Join(", ", ClaimSources.All)}");

            if (string.IsNullOrWhiteSpace(claim.Pattern) || claim.Pattern.Length > MaxClaimPatternLength)
            {
                errors.Add($"guards: {label} needs a pattern of 1 to {MaxClaimPatternLength} characters");
                continue;
            }

            Regex regex;
            try
            {
                regex = new Regex(
                    claim.Pattern,
                    RegexOptions.CultureInvariant | (claim.CaseInsensitive ? RegexOptions.IgnoreCase : 0),
                    ClaimProbeTimeout);
            }
            catch (ArgumentException ex)
            {
                errors.Add($"guards: {label} is not a regular expression: {ex.Message}");
                continue;
            }

            if (Replies.UnsupportedClaim.GroupOf(regex, claim.Group) is null)
                errors.Add($"guards: {label} names the group '{claim.Group}', which the pattern does not have");

            if (BacktracksOnProbe(regex))
                errors.Add($"guards: {label} backtracks catastrophically; rewrite it so it cannot take exponential time on a long reply");
        }
    }

    private static bool BacktracksOnProbe(Regex regex)
    {
        try
        {
            foreach (var probe in BacktrackingProbes)
                _ = regex.Matches(probe).Count;
            return false;
        }
        catch (RegexMatchTimeoutException)
        {
            return true;
        }
    }

    private static void CheckVerbs(string kind, IReadOnlyList<string> verbs, List<string> errors)
    {
        if (verbs.Count > MaxVerbs)
            errors.Add($"guards: actionClaims lists {verbs.Count} {kind} verbs; the most is {MaxVerbs}");

        foreach (var verb in verbs)
            if (string.IsNullOrWhiteSpace(verb) || verb.Length > MaxVerbLength || !VerbText().IsMatch(verb))
                errors.Add($"guards: the {kind} verb '{verb}' must be letters, spaces and hyphens, "
                           + $"1 to {MaxVerbLength} characters");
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

    [GeneratedRegex(@"^[\p{L}][\p{L} \-]*$")]
    private static partial Regex VerbText();

    [GeneratedRegex(@"^[\p{L}][\p{L} \-']*$")]
    private static partial Regex PhraseText();
}
