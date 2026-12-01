using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TheKrystalShip.Agent.Contracts;

// The members of these types have public setters rather than init accessors. The source generator
// seats an init-only member through an object initializer that passes the type's default for every
// member the JSON leaves out, so a field's declared default would never apply to a profile read from
// text, which is the case the compatibility rule exists for.

/// <summary>
/// What a plugin registers with the harness: the prompt text it adds to the base assistant, the tools
/// it runs, the skills it offers and the data the harness's reply guards need. A profile is static
/// between turns; the harness keys it by plugin id and <see cref="ContentHash"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Compatibility rule.</b> A reader ignores every JSON property it does not know, and every field
/// added to any type of this contract has a default that means "as before". A profile written against
/// an older contract therefore reads under a newer one, and a profile from a newer plugin reads under
/// an older harness with the new fields dropped.
/// </para>
/// <para>
/// The text of a profile is the camelCase JSON the generated <see cref="AgentContractsJsonContext"/>
/// reads and writes (<see cref="FromJson"/>, <see cref="ToJson"/>).
/// </para>
/// </remarks>
public sealed record PluginProfile
{
    /// <summary>The plugin's identifier: the key its conversations, tools and skills are namespaced by.</summary>
    public string Id { get; set; } = "";

    /// <summary>The plugin's own version string, informational; the hash identifies the content.</summary>
    public string Version { get; set; } = "";

    /// <summary>The plugin's domain instructions, appended to the base system prompt.</summary>
    public string PromptAppendix { get; set; } = "";

    /// <summary>The tools the plugin runs, in the order the model is offered them.</summary>
    public IReadOnlyList<ProfileTool> Tools { get; set; } = [];

    /// <summary>The skills the plugin offers, loaded on demand.</summary>
    public IReadOnlyList<ProfileSkill> Skills { get; set; } = [];

    /// <summary>
    /// The groups of the harness's base person fields the plugin's turns read beside <see cref="PersonGroups.Core"/>,
    /// which every plugin reads; null reads the core group alone, and a profile without it hashes as before.
    /// </summary>
    public IReadOnlyList<string>? PersonGroups { get; set; }

    /// <summary>
    /// The plugin's own person fields, read only by its turns; null declares none, and a profile without it
    /// hashes as before.
    /// </summary>
    public IReadOnlyList<PersonField>? PersonFields { get; set; }

    /// <summary>The data the harness's reply guards and per-message gate are driven by.</summary>
    public ProfileGuards Guards { get; set; } = new();

    /// <summary>The voice and the fixed vocabulary of the plugin's speech; absent leaves both to the harness's defaults.</summary>
    public ProfileSpeech? Speech { get; set; }

    /// <summary>
    /// The most model requests one turn makes, the last of them with tools disabled; absent leaves a turn
    /// unlimited, ended by the model or by the loop guard. An agent's <c>steps</c> in OpenCode.
    /// </summary>
    public int? Steps { get; set; }

    /// <summary>
    /// The share of <see cref="Steps"/> at which the turn's latest tool result tells the model how many it has
    /// used, once per turn, strictly between 0 and 1; absent, or with no <see cref="Steps"/>, no notice is given.
    /// Hermes Agent's <c>budget_warning_ratio</c>.
    /// </summary>
    public double? BudgetWarningRatio { get; set; }

    /// <summary>
    /// Whether the plugin answers <c>verify.called</c>, Hermes Agent's <c>pre_verify</c> hook: when the model stops
    /// on a turn that changed something, the harness asks the plugin whether the work needs verifying first.
    /// Absent or false asks nothing.
    /// </summary>
    public bool? Verifies { get; set; }

    /// <summary>
    /// What a tool call that does not answer in time does to its turn: <see cref="ToolTimeouts.Error"/> (the default when
    /// absent) tells the model the tool did not answer and the turn goes on; <see cref="ToolTimeouts.Interrupt"/> ends the
    /// turn as interrupted, with the call recorded as cut off, so the model does not go on without the call's answer.
    /// The client-registered profiles of a plugin's people are registered with the second; the plugin's own are not.
    /// </summary>
    public string? ToolTimeout { get; set; }

    /// <summary>
    /// The profile's default permission rules, OpenCode's agent permissions: what a tool's ask comes to when
    /// neither the plugin's rules for the person nor their saved approvals say otherwise. A permission with
    /// no rule asks. A rule that asks and has a <see cref="PermissionRule.Title"/> is offered among every conversation's
    /// own rules.
    /// </summary>
    public IReadOnlyList<PermissionRule>? Permissions { get; set; }

    /// <summary>
    /// The rules a turn nobody started runs under besides, OpenCode's unattended set, evaluated after the person's saved
    /// approvals and before the conversation's own rules: an ask they allow runs, a deny here holds against every rule a
    /// conversation allows, and what they leave to the person asks them.
    /// </summary>
    public IReadOnlyList<PermissionRule>? Unattended { get; set; }

    /// <summary>
    /// A SHA-256, in lowercase hex, of the profile's canonical form: the profile serialized with this
    /// contract, then written compact with every object's properties in ordinal order at every depth
    /// (<see cref="CanonicalJson"/>). The same profile hashes the same whatever order its properties
    /// were written in and however its JSON was spaced; a field left at its default hashes as one
    /// written out, and a property this contract does not know has no effect. Order that carries
    /// meaning, the order of the tools, the skills and each list, is part of the hash.
    /// </summary>
    public string ContentHash()
    {
        var element = JsonSerializer.SerializeToElement(this, AgentContractsJsonContext.Default.PluginProfile);
        return Convert.ToHexStringLower(TheKrystalShip.Hashing.Sha256.HashData(Encoding.UTF8.GetBytes(CanonicalJson.Write(element))));
    }

    /// <summary>The profile as camelCase JSON text.</summary>
    public string ToJson() => JsonSerializer.Serialize(this, AgentContractsJsonContext.Default.PluginProfile);

    /// <summary>A profile from its JSON text; null when the text is the JSON value <c>null</c>.</summary>
    /// <exception cref="JsonException">The text is not JSON of the profile's shape.</exception>
    public static PluginProfile? FromJson(string json) =>
        JsonSerializer.Deserialize(json, AgentContractsJsonContext.Default.PluginProfile);
}

/// <summary>The classes a tool is declared as; the gate counts and limits calls per class.</summary>
/// <summary>The values of a profile's <see cref="PluginProfile.ToolTimeout"/>.</summary>
public static class ToolTimeouts
{
    /// <summary>A call that does not answer in time is an error result; the turn goes on.</summary>
    public const string Error = "error";

    /// <summary>A call that does not answer in time ends the turn as interrupted.</summary>
    public const string Interrupt = "interrupt";
}

public static class ToolClasses
{
    /// <summary>Reads state and changes nothing. Not limited unless the profile limits it.</summary>
    public const string Read = "read";

    /// <summary>Looks something up in a corpus or on the web; a query repeated within a message is refused.</summary>
    public const string Search = "search";

    /// <summary>Fetches a document by address; an address repeated within a message is refused.</summary>
    public const string Fetch = "fetch";

    /// <summary>Changes something with no undo; an action that disturbs people asks first.</summary>
    public const string Write = "write";

    /// <summary>
    /// Makes a change that has a clean undo, and leaves the person the choice to undo it later (a change,
    /// <see cref="ConfirmationKinds.Change"/>).
    /// </summary>
    public const string Reversible = "reversible";

    /// <summary>Every class, in the order they are documented.</summary>
    public static IReadOnlyList<string> All { get; } = [Read, Search, Fetch, Write, Reversible];
}

/// <summary>One tool a plugin runs when the harness sends a call for it.</summary>
public sealed record ProfileTool
{
    private static readonly JsonElement NoParameters =
        JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement;

    /// <summary>What the model calls the tool: lowercase letters, digits and underscores.</summary>
    public string Name { get; set; } = "";

    /// <summary>What the tool does, as the model reads it.</summary>
    public string Description { get; set; } = "";

    /// <summary>The JSON Schema of the tool's arguments; an object schema. Absent reads as a tool that takes none.</summary>
    public JsonElement Parameters { get; set; } = NoParameters;

    /// <summary>One of <see cref="ToolClasses"/>.</summary>
    public string Class { get; set; } = ToolClasses.Read;

    /// <summary>
    /// How a person's surface titles one call of the tool, as a pattern filled from the call's arguments:
    /// <c>{name}</c> is an argument's value, and a part in square brackets is left out when an argument
    /// it names is absent (<c>Console of {server}[, run {run}]</c>). Never shown to the model. Null names
    /// the call by the tool.
    /// </summary>
    public string? Title { get; set; }

    /// <summary>Whether a call may run alongside other calls of the same round.</summary>
    public bool Parallel { get; set; } = true;

    /// <summary>
    /// Whether a call of this tool may run when the harness cannot say whether it is still pending, as
    /// after the plugin reconnects.
    /// </summary>
    public bool Replay { get; set; } = true;

    /// <summary>The most characters of a result the model is shown; the harness default applies when null.</summary>
    public int? ResultLimit { get; set; }

    /// <summary>The seconds a call may stay unanswered before the harness answers it with a failure; the harness default applies when null.</summary>
    public int? TimeoutSeconds { get; set; }

    /// <summary>Whether the tool is kept out of the catalog and reached through tool search.</summary>
    public bool Deferred { get; set; }

    /// <summary>
    /// Whether the tool is a poller, called again with the same arguments to watch something change: the
    /// loop guard does not count an unchanged answer to it as a loop.
    /// </summary>
    public bool Repeatable { get; set; }

    /// <summary>
    /// Whether the tool's failure is a finding rather than a fault (a check that reports a problem, a test that
    /// fails): failures of it with different arguments are never a reason for the loop guard to stop the turn.
    /// </summary>
    public bool FailureTolerant { get; set; }

    /// <summary>Whether a call of this tool may run unconfirmed as pending: <see cref="Replay"/>.</summary>
    [JsonIgnore]
    public bool MayReplay => Replay;
}

/// <summary>
/// A skill in the Agent Skills form (agentskills.io): a name, a description, markdown instructions
/// and reference files beside them. Only the name and description sit in the prompt; the body is
/// loaded when the model asks for it.
/// </summary>
public sealed record ProfileSkill
{
    /// <summary>The longest a skill name may be.</summary>
    public const int MaxNameLength = 64;

    /// <summary>The longest a skill description may be.</summary>
    public const int MaxDescriptionLength = 1024;

    /// <summary>Lowercase letters, digits and single hyphens, not starting or ending with a hyphen; at most <see cref="MaxNameLength"/> characters.</summary>
    public string Name { get; set; } = "";

    /// <summary>What the skill does and when to use it; at most <see cref="MaxDescriptionLength"/> characters.</summary>
    public string Description { get; set; } = "";

    /// <summary>The skill's instructions, markdown.</summary>
    public string Body { get; set; } = "";

    /// <summary>Reference files by relative path, each loadable on its own.</summary>
    public IReadOnlyDictionary<string, string> References { get; set; } = new Dictionary<string, string>();

    /// <summary>
    /// The tools the skill uses (the Agent Skills <c>allowed-tools</c> field), by name; each must be a tool
    /// of the profile. Loading the skill brings the description and schema of those that are deferred,
    /// as <c>tool_describe</c> would, and makes them callable. Null names none, and a skill without it
    /// hashes as before.
    /// </summary>
    public IReadOnlyList<string>? AllowedTools { get; set; }
}

/// <summary>
/// The data the harness's guards run on. It holds no code: the harness owns the checks and the
/// profile supplies the words and numbers they need.
/// </summary>
public sealed record ProfileGuards
{
    /// <summary>
    /// Whether a reply is held to the figures the turn was given. Applies to a turn that called a tool.
    /// </summary>
    public bool FabricatedFigures { get; set; } = true;

    /// <summary>The words the plugin's claims of acting are made in; null leaves claims unchecked.</summary>
    public ActionClaimGuard? ActionClaims { get; set; }

    /// <summary>
    /// Patterns for the claims a reply makes that must come from what the turn was given: the titles of
    /// films, the names of servers. Null leaves none checked, and a profile without it hashes as before.
    /// </summary>
    public IReadOnlyList<ClaimPattern>? Claims { get; set; }

    /// <summary>
    /// The most calls of a tool class one user message may make, by class name (<see cref="ToolClasses"/>).
    /// A class absent here is unlimited.
    /// </summary>
    public IReadOnlyDictionary<string, int> PerMessageLimits { get; set; } = new Dictionary<string, int>();
}

/// <summary>What a <see cref="ClaimPattern"/>'s claims are held to (<see cref="ClaimPattern.Against"/>).</summary>
public static class ClaimSources
{
    /// <summary>The results of the tools called this turn.</summary>
    public const string ToolResults = "toolResults";

    /// <summary>The results of the tools called this turn and the context blocks the plugin sent with it.</summary>
    public const string ToolResultsAndContext = "toolResultsAndContext";

    public static IReadOnlyList<string> All { get; } = [ToolResults, ToolResultsAndContext];
}

/// <summary>
/// A shape of claim a reply makes that has to be backed. The harness finds every capture of
/// <see cref="Pattern"/> in the reply; each must appear in what <see cref="Against"/> names, compared
/// without regard to case, spacing, punctuation or accents. A reply with a capture that does not is sent
/// back once, naming the unsupported claims, and corrected if the second attempt has the same fault.
/// What the person wrote, and what the conversation already said, also back a claim: repeating them is
/// not inventing.
/// </summary>
public sealed record ClaimPattern
{
    /// <summary>Names the pattern in the harness's log: lowercase letters, digits and hyphens.</summary>
    public string Name { get; set; } = "";

    /// <summary>
    /// A .NET regular expression, matched against the reply with a timeout. A pattern that does not
    /// compile, or that backtracks catastrophically on a probe, is refused at registration. The capture
    /// <see cref="Group"/> must be the claim and nothing around it: words captured with it have to be in
    /// the tool results too.
    /// </summary>
    public string Pattern { get; set; } = "";

    /// <summary>The capture that is the claim: a group name or number. Empty is the whole match.</summary>
    public string Group { get; set; } = "";

    /// <summary>One of <see cref="ClaimSources"/>; empty is <see cref="ClaimSources.ToolResults"/>.</summary>
    public string Against { get; set; } = "";

    /// <summary>Whether <see cref="Pattern"/> ignores case.</summary>
    public bool CaseInsensitive { get; set; }

    /// <summary>
    /// The sentence that ends the note sent back to the model, in the plugin's words ("Name only titles a
    /// tool returned, or say you could not find it."); empty uses the harness's.
    /// </summary>
    public string Advice { get; set; } = "";
}

/// <summary>
/// The domain words of the unbacked-action check: a reply that says the assistant did something, on a
/// turn that ran nothing, is sent back once and then corrected. The shapes of a claim are
/// the harness's; the verbs are the plugin's, because a game server is stopped and a film is paused.
/// </summary>
public sealed record ActionClaimGuard
{
    /// <summary>
    /// First-person verbs, past tense, that assert a completed act: <c>stopped</c>, <c>backed up</c>. A space in a phrase matches any run of spaces and hyphens.
    /// </summary>
    public IReadOnlyList<string> CompletedVerbs { get; set; } = [];

    /// <summary>
    /// The bare verbs an offer is made with: <c>stop</c>, <c>back up</c>. "I can stop that" is an offer and
    /// never a claim.
    /// </summary>
    public IReadOnlyList<string> OfferedVerbs { get; set; } = [];

    /// <summary>
    /// Phrases that assert an action happened or is waiting, whoever the subject and whatever the voice:
    /// <c>waiting for your approval</c>, <c>is queued</c>. They are matched anywhere in a reply, outside a
    /// sentence that offers or conditions the act ("I can have it queued", "once you approve, it is queued"). A space in a phrase matches any run of spaces and
    /// hyphens. Null names none, and a guard without it hashes as before.
    /// </summary>
    public IReadOnlyList<string>? ClaimPhrases { get; set; }

    /// <summary>Appended to a reply whose claim nothing backs; empty uses the harness's sentence.</summary>
    public string Correction { get; set; } = "";

    /// <summary>Shown in place of the correction when the turn is given a second attempt; empty uses the harness's sentence.</summary>
    public string RetryNotice { get; set; } = "";
}
