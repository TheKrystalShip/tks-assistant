using System.Text.Json;
using System.Text.RegularExpressions;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Agent.Profiles;

/// <summary>
/// The per-message gate of one turn, driven by a plugin's profile: it counts the calls a user message
/// makes per tool class and refuses the ones over the profile's limit with a reason the model reads.
/// </summary>
/// <remarks>
/// <para>
/// <b>Nothing here decides who may do what.</b> The plugin refuses a person's call at execution,
/// naming the action they lack. The gate bounds a model that is over-eager: a dozen staged actions, a
/// search loop, a fetch of every link on a page.
/// </para>
/// <para>
/// <b>A search or fetch made twice with the same arguments is refused without being counted.</b> The
/// second call returns what the first did and is no information, so charging it against the limit would
/// punish one mistake twice and leave less room to recover. Arguments compare as JSON with strings
/// trimmed, whitespace-collapsed and case-folded, and the tool is part of the comparison, so the same
/// words asked of two different search tools are two different questions.
/// </para>
/// <para>
/// <b>A third call of a tool with the same arguments is refused when the two before it failed.</b> A
/// failure repeated unchanged is no information either, and a small model retries it until the limit.
/// <see cref="Observe"/> records how each call ended; an identical call that succeeded, or left a
/// proposal waiting, clears the count. The comparison is the one above.
/// </para>
/// <para>
/// A call to a tool the profile does not declare, one of the harness's own, passes. Build one gate per
/// turn: it holds the counts.
/// </para>
/// </remarks>
public sealed partial class ProfileGate
{
    private readonly Dictionary<string, string> _classOf;
    private readonly IReadOnlyDictionary<string, int> _limits;
    private readonly Dictionary<string, int> _counts = new(StringComparer.Ordinal);
    private readonly HashSet<string> _made = new(StringComparer.Ordinal);
    private readonly object _lock = new();
    private readonly Dictionary<string, int> _failures = new(StringComparer.Ordinal);
    private bool _acted;

    private const int RepeatedFailures = 2;

    public ProfileGate(PluginProfile profile)
    {
        _classOf = (profile.Tools ?? [])
            .GroupBy(t => t.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Class, StringComparer.Ordinal);
        _limits = profile.Guards?.PerMessageLimits ?? new Dictionary<string, int>();
    }

    /// <summary>The gate as <see cref="AgentTurn.Gate"/> takes it.</summary>
    public Func<LlmToolCall, ToolGate> Gate => Evaluate;

    /// <summary>
    /// Whether a call of the turn acted: a staged, reversible or write tool that succeeded and left a
    /// proposal, an edit or a change waiting on the person, or a write tool that succeeded. Read by the
    /// unbacked-action check, which speaks only on a turn that acted on nothing. A call that failed, or that
    /// answered without proposing or changing anything, acted on nothing, and a reply claiming it did is
    /// the false claim the check exists for.
    /// </summary>
    public bool Acted
    {
        get { lock (_lock) return _acted; }
    }

    /// <summary>How many calls of <paramref name="toolClass"/> the gate has let through.</summary>
    public int Count(string toolClass)
    {
        lock (_lock)
            return _counts.GetValueOrDefault(toolClass);
    }

    /// <summary>The verdict on <paramref name="call"/>, recording it when it is let through.</summary>
    public ToolGate Evaluate(LlmToolCall call)
    {
        if (!_classOf.TryGetValue(call.Name.Name, out var toolClass))
            return ToolGate.Allow;

        lock (_lock)
        {
            if (_failures.GetValueOrDefault(Signature(call.Name.Name, call.Arguments)) >= RepeatedFailures)
                return ToolGate.Refuse(
                    $"Refused: you already made this exact {call.Name.Name} call {RepeatedFailures} times this message "
                    + "and it failed each time. Do not retry it unchanged. Change the arguments, ask the "
                    + "user, or say it could not be done.");

            string? signature = null;
            if (toolClass is ToolClasses.Search or ToolClasses.Fetch)
            {
                signature = Signature(call.Name.Name, call.Arguments);
                if (_made.Contains(signature))
                    return ToolGate.Refuse(
                        $"Refused: you already made this exact {Noun(toolClass).Singular} this message. "
                        + "Repeating it returns the same thing. Use what you have, change the arguments, "
                        + "ask the user, or say you couldn't find it.");
            }

            var count = _counts.GetValueOrDefault(toolClass);
            if (_limits.TryGetValue(toolClass, out var limit) && count >= limit)
                return ToolGate.Refuse(Over(toolClass, limit));

            _counts[toolClass] = count + 1;
            if (signature is not null)
                _made.Add(signature);
            return ToolGate.Allow;
        }
    }

    /// <summary>
    /// Records what a call came to, as its result is read: whether it failed, and whether it left a
    /// proposal, an edit or a change waiting on the person. <paramref name="arguments"/>, when given, are the
    /// ones the call was made with: a failure counts against the same call made again, and an answer that
    /// succeeded, or left something waiting, clears that count.
    /// </summary>
    public void Observe(string tool, bool isError, bool pending, JsonElement? arguments = null)
    {
        if (arguments is { } sent)
        {
            var signature = Signature(tool, sent);
            lock (_lock)
            {
                if (isError && !pending)
                    _failures[signature] = _failures.GetValueOrDefault(signature) + 1;
                else
                    _failures.Remove(signature);
            }
        }

        if (isError || !_classOf.TryGetValue(tool, out var toolClass))
            return;

        bool acted = toolClass switch
        {
            ToolClasses.Staged or ToolClasses.Reversible => pending,
            ToolClasses.Write => true,
            _ => false,
        };
        if (acted)
            lock (_lock)
                _acted = true;
    }

    private static string Signature(string tool, JsonElement arguments) =>
        $"{tool}\n{CanonicalJson.Write(arguments, Fold)}";

    private static string Over(string toolClass, int limit)
    {
        var noun = Noun(toolClass);
        return limit == 0
            ? $"Refused: {noun.Plural} are not available in this message. {noun.Way}"
            : $"Refused: at most {limit} {(limit == 1 ? noun.Singular : noun.Plural)} per message. {noun.Way}";
    }

    private static (string Singular, string Plural, string Way) Noun(string toolClass) => toolClass switch
    {
        ToolClasses.Staged => ("action proposal", "action proposals", "Ask the user to do the rest separately."),
        ToolClasses.Search => ("search", "searches",
            "Answer from what you already found, or tell the user you couldn't find it."),
        ToolClasses.Fetch => ("page fetch", "page fetches",
            "Answer from what you already fetched, or tell the user you couldn't fetch it."),
        ToolClasses.Write or ToolClasses.Reversible => ("change", "changes", "Ask the user to try the rest separately."),
        _ => ("lookup", "lookups", "Answer from what you already have."),
    };

    private static string Fold(string text) => Whitespace().Replace(text.Trim(), " ").ToLowerInvariant();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
