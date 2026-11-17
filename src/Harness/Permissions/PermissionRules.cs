using System.Text;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Harness.Permissions;

/// <summary>What evaluating an ask against the rules came to.</summary>
/// <param name="Effect">One of <see cref="PermissionActions"/>.</param>
/// <param name="Denying">The deny rules that matched, for the model's words; empty unless denied.</param>
internal sealed record PermissionVerdict(string Effect, IReadOnlyList<PermissionRule> Denying);

/// <summary>
/// The rules of <c>0110</c>, after OpenCode's <c>evaluate</c>: each pattern of a request is judged against every
/// set; a deny rule that matches, in any set, denies first; otherwise the last matching rule of all the sets,
/// in the order given, decides; no match asks. One pattern denied denies the request, every pattern allowed
/// allows it, and anything else asks.
/// </summary>
internal static class PermissionRules
{
    /// <summary>What the model reads when the person rejected the call and wrote nothing, OpenCode's words.</summary>
    public const string Rejected = "The user rejected permission to use this specific tool call.";

    /// <summary>What the model reads when an ask of a turn nobody is attached to was not allowed by its unattended set.</summary>
    public const string Unattended =
        "This tool call needs the person's approval, and nobody is present to give it. Do not try it again in this run.";

    /// <summary>The rule a harness offers <c>generate_image</c> under: offered only when the turn's rules allow it.</summary>
    public const string GenerateImage = "generate_image";

    /// <summary>What the model reads when the person rejected the call with <paramref name="feedback"/>, OpenCode's words.</summary>
    public static string Corrected(string feedback) =>
        $"The user rejected permission to use this specific tool call with the following feedback: {feedback}";

    /// <summary>What the model reads when a rule denied the call, OpenCode's words with the rules that matched.</summary>
    public static string Denied(IReadOnlyList<PermissionRule> rules)
    {
        var text = new StringBuilder("The user has specified a rule which prevents you from using this specific tool call.");
        if (rules.Count > 0)
        {
            text.Append(" Here are some of the relevant rules:");
            foreach (var rule in rules)
                text.Append($" {rule.Action} {rule.Permission} on {rule.Pattern};");
            text.Length--;
            text.Append('.');
        }

        return text.ToString();
    }

    /// <summary>The verdict on <paramref name="permission"/> over <paramref name="patterns"/> against <paramref name="sets"/>, in order.</summary>
    public static PermissionVerdict Evaluate(
        string permission, IReadOnlyList<string> patterns, params IReadOnlyList<PermissionRule>?[] sets)
    {
        var all = sets.Where(s => s is not null).SelectMany(s => s!).ToList();
        IReadOnlyList<string> judged = patterns.Count > 0 ? patterns : ["*"];
        var denying = new List<PermissionRule>();
        var allowed = 0;
        foreach (var pattern in judged)
        {
            var matching = all.Where(r => Matches(r.Permission, permission) && Matches(r.Pattern, pattern)).ToList();
            var deny = matching.Where(r => r.Action == PermissionActions.Deny).ToList();
            if (deny.Count > 0)
            {
                denying.AddRange(deny.Where(d => !denying.Contains(d)));
                continue;
            }

            if (matching.Count > 0 && matching[^1].Action == PermissionActions.Allow)
                allowed++;
        }

        return denying.Count > 0 ? new PermissionVerdict(PermissionActions.Deny, denying)
            : allowed == judged.Count ? new PermissionVerdict(PermissionActions.Allow, [])
            : new PermissionVerdict(PermissionActions.Ask, []);
    }

    /// <summary>
    /// Whether <paramref name="value"/> matches <paramref name="wildcard"/>, OpenCode's wildcard: <c>*</c> any run
    /// of characters, <c>?</c> one, anything else itself, ordinal.
    /// </summary>
    public static bool Matches(string wildcard, string value)
    {
        int w = 0, v = 0, star = -1, mark = 0;
        while (v < value.Length)
        {
            if (w < wildcard.Length && (wildcard[w] == '?' || wildcard[w] == value[v]))
            {
                w++;
                v++;
            }
            else if (w < wildcard.Length && wildcard[w] == '*')
            {
                star = w++;
                mark = v;
            }
            else if (star >= 0)
            {
                w = star + 1;
                v = ++mark;
            }
            else
            {
                return false;
            }
        }

        while (w < wildcard.Length && wildcard[w] == '*')
            w++;
        return w == wildcard.Length;
    }

    /// <summary>The problems of rules a profile or a turn sends: an empty permission or pattern, or an unknown action.</summary>
    public static IEnumerable<string> Problems(string field, IReadOnlyList<PermissionRule>? rules)
    {
        if (rules is null)
            yield break;

        for (var i = 0; i < rules.Count; i++)
        {
            var rule = rules[i];
            if (string.IsNullOrWhiteSpace(rule.Permission) || rule.Permission.Length > 200)
                yield return $"{field}[{i}].permission is required and at most 200 characters";
            if (string.IsNullOrEmpty(rule.Pattern) || rule.Pattern.Length > 500)
                yield return $"{field}[{i}].pattern is required and at most 500 characters";
            if (!PermissionActions.All.Contains(rule.Action))
                yield return $"{field}[{i}].action is one of {string.Join(", ", PermissionActions.All)}";
        }
    }
}
