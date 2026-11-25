using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>
/// What a turn on a client-registered profile may add to the plugin's own turn: context blocks after the
/// plugin's, deny rules, and the thinking switch. Every other turn adds none of them. A client only narrows:
/// its rules are denials, so a tool the profile's or the person's rules allow or ask about stays as they decide.
/// </summary>
internal static class ClientTurnTerms
{
    private const int MaxNameLength = 64;
    private const int MaxRuleFieldLength = 200;

    /// <summary>Whether the body carries a field only a client-profile turn takes.</summary>
    public static string? FieldOnlyAClientTakes(TurnBody body) =>
        body.Context is { Count: > 0 } ? "context"
        : body.Rules is { Count: > 0 } ? "rules"
        : body.Switches is { Think: not null } ? "switches"
        : null;

    /// <summary>The problems of the client's context, rules and switches; empty when the turn may carry them.</summary>
    public static List<string> Problems(TurnBody body, AssistantPluginOptions options)
    {
        var problems = new List<string>();

        if (body.Context is { Count: > 0 } context)
        {
            if (context.Count > options.MaxClientContextBlocks)
                problems.Add($"context: at most {options.MaxClientContextBlocks} blocks");

            var chars = 0;
            foreach (var block in context)
            {
                if (block is null || string.IsNullOrWhiteSpace(block.Name) || block.Name.Length > MaxNameLength)
                    problems.Add($"context: each block needs a name of at most {MaxNameLength} characters");
                else if (block.Text is null)
                    problems.Add("context: each block needs a text");
                else
                    chars += block.Name.Length + block.Text.Length;
            }

            if (chars > options.MaxClientContextChars)
                problems.Add($"context: at most {options.MaxClientContextChars} characters in all");
        }

        if (body.Rules is { Count: > 0 } rules)
        {
            if (rules.Count > options.MaxClientRules)
                problems.Add($"rules: at most {options.MaxClientRules}");

            foreach (var rule in rules)
            {
                if (rule is null || string.IsNullOrWhiteSpace(rule.Permission) || rule.Permission.Length > MaxRuleFieldLength
                    || string.IsNullOrWhiteSpace(rule.Pattern) || rule.Pattern.Length > MaxRuleFieldLength)
                    problems.Add($"rules: each rule needs a permission and a pattern of at most {MaxRuleFieldLength} characters");
                else if (rule.Action != PermissionActions.Deny)
                    problems.Add($"rules: a client may only deny; '{rule.Action}' is refused");
            }
        }

        return problems;
    }
}
