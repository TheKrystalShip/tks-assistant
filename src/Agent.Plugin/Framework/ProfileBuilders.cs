using System.ComponentModel;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>
/// What a plugin declares in code for its profile: the tools the generator wrote, the reply-guard data
/// and the speech settings. The profile the harness is sent is these plus <c>prompt.md</c> and the skills.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class ProfileDeclarations
{
    /// <summary>The tools declared by <c>AddGeneratedTools()</c>, in catalog order.</summary>
    public List<ProfileTool> Tools { get; } = [];

    public ProfileGuards? Guards { get; set; }

    public ProfileSpeech? Speech { get; set; }

    public int? Steps { get; set; }

    public double? BudgetWarningRatio { get; set; }

    /// <summary>Whether the plugin registered a <see cref="ITurnVerifier"/>.</summary>
    public bool Verifies { get; set; }

    /// <summary>The profile's default permission rules, in the order declared.</summary>
    public List<PermissionRule> Permissions { get; } = [];

    /// <summary>The rules a turn no person is attached to runs under, in the order declared.</summary>
    public List<PermissionRule> Unattended { get; } = [];
}

/// <summary>Declares the reply-guard data of the profile: the claims a reply must back and the words an act is claimed in.</summary>
public sealed class GuardBuilder
{
    private readonly ProfileGuards _guards = new();
    private readonly List<ClaimPattern> _claims = [];
    private readonly Dictionary<string, int> _limits = new(StringComparer.Ordinal);

    /// <summary>Whether a reply is held to the figures the turn was given (on unless turned off here).</summary>
    public GuardBuilder FabricatedFigures(bool on = true)
    {
        _guards.FabricatedFigures = on;
        return this;
    }

    /// <summary>
    /// A shape of claim a reply makes that has to be backed. Every capture of <paramref name="pattern"/>
    /// (its <paramref name="group"/>, or the whole match) must appear in what <paramref name="against"/>
    /// names, compared without regard to case, spacing, punctuation or accents.
    /// </summary>
    /// <param name="name">Names the pattern in the harness's log: lowercase letters, digits and hyphens.</param>
    /// <param name="pattern">A .NET regular expression.</param>
    /// <param name="group">The capture that is the claim: a group name or number; empty is the whole match.</param>
    /// <param name="against">One of <see cref="ClaimSources"/>; empty is the tool results.</param>
    /// <param name="ignoreCase">Whether the pattern ignores case.</param>
    /// <param name="advice">The sentence that ends the note sent back to the model, in the plugin's words; empty uses the harness's.</param>
    public GuardBuilder Claims(
        string name, string pattern, string group = "", string against = "", bool ignoreCase = false, string advice = "")
    {
        _claims.Add(new ClaimPattern
        {
            Name = name,
            Pattern = pattern,
            Group = group,
            Against = against,
            CaseInsensitive = ignoreCase,
            Advice = advice,
        });
        return this;
    }

    /// <summary>Checks a reply that says the assistant did something against the turns that ran it; <paramref name="completedVerbs"/> are the first-person past-tense verbs it claims in.</summary>
    public GuardBuilder ActionClaims(params string[] completedVerbs) =>
        ActionClaims(claims => claims.Completed(completedVerbs));

    /// <summary>Checks a reply that says the assistant did something against the turns that ran it.</summary>
    public GuardBuilder ActionClaims(Action<ActionClaimBuilder> configure)
    {
        var builder = new ActionClaimBuilder();
        configure(builder);
        _guards.ActionClaims = builder.Build();
        return this;
    }

    /// <summary>The most calls of a tool class one user message may make; a class not limited here is unlimited.</summary>
    public GuardBuilder PerMessageLimit(ToolClass toolClass, int calls)
    {
        _limits[ToolClassNames.Of(toolClass)] = calls;
        return this;
    }

    internal ProfileGuards Build()
    {
        _guards.Claims = _claims.Count == 0 ? null : [.. _claims];
        _guards.PerMessageLimits = new Dictionary<string, int>(_limits, StringComparer.Ordinal);
        return _guards;
    }
}

/// <summary>The domain words of the unbacked-action check.</summary>
public sealed class ActionClaimBuilder
{
    private readonly ActionClaimGuard _guard = new();

    /// <summary>First-person verbs, past tense, that assert a completed act: <c>stopped</c>, <c>backed up</c>.</summary>
    public ActionClaimBuilder Completed(params string[] verbs)
    {
        _guard.CompletedVerbs = verbs;
        return this;
    }

    /// <summary>The bare verbs an offer is made with: <c>stop</c>, <c>back up</c>. "I can stop that" is an offer and never a claim.</summary>
    public ActionClaimBuilder Offered(params string[] verbs)
    {
        _guard.OfferedVerbs = verbs;
        return this;
    }

    /// <summary>Phrases that assert an action happened or is waiting, whoever the subject: <c>waiting for your approval</c>.</summary>
    public ActionClaimBuilder Phrases(params string[] phrases)
    {
        _guard.ClaimPhrases = phrases;
        return this;
    }

    /// <summary>Appended to a reply whose claim nothing backs.</summary>
    public ActionClaimBuilder Correction(string text)
    {
        _guard.Correction = text;
        return this;
    }

    /// <summary>Shown in place of the correction when the turn is given a second attempt.</summary>
    public ActionClaimBuilder RetryNotice(string text)
    {
        _guard.RetryNotice = text;
        return this;
    }

    internal ActionClaimGuard Build() => _guard;
}

/// <summary>Declares the speech of the profile: the voice replies are spoken in and the words its people say.</summary>
public sealed class SpeechBuilder
{
    private readonly ProfileSpeech _speech = new();

    /// <summary>The Kokoro voice the plugin's replies and lines are spoken in.</summary>
    public SpeechBuilder Voice(string voice)
    {
        _speech.Voice = voice;
        return this;
    }

    /// <summary>Terms the plugin's people say that a recogniser would otherwise spell as ordinary words.</summary>
    public SpeechBuilder Vocabulary(params string[] terms)
    {
        _speech.Vocabulary = terms;
        return this;
    }

    internal ProfileSpeech Build() => _speech;
}

internal static class ToolClassNames
{
    public static string Of(ToolClass toolClass) => toolClass switch
    {
        ToolClass.Read => ToolClasses.Read,
        ToolClass.Search => ToolClasses.Search,
        ToolClass.Fetch => ToolClasses.Fetch,
        ToolClass.Write => ToolClasses.Write,
        ToolClass.Reversible => ToolClasses.Reversible,
        _ => throw new ArgumentOutOfRangeException(nameof(toolClass)),
    };
}
