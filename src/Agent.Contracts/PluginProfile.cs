using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TheKrystalShip.Agent.Contracts;

// The members of these types have public setters rather than init accessors. The source generator
// seats an init-only member through an object initializer that passes the type's default for every
// member the JSON leaves out, so a field's declared default would never apply to a profile read from
// text, which is the case the compatibility rule exists for.

/// <summary>
/// An agent's profile: the prompt text it adds to the base assistant, the tools it runs, the skills it offers and
/// the data the harness's reply guards need. The harness builds it from the agent's MCP definition, or an app that
/// embeds the harness registers one in process. A profile is static between turns; the harness keys it by agent id
/// and <see cref="ContentHash"/>.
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

    /// <summary>
    /// The event types the agent offers, which the model watches with <c>monitor</c>; null offers none, and a
    /// profile without it hashes as before.
    /// </summary>
    public IReadOnlyList<ProfileEvent>? Events { get; set; }

    /// <summary>
    /// Where the agent's own files stand in the file space the model reads with <c>read</c>, <c>grep</c> and <c>glob</c>,
    /// and changes with <c>write</c> and <c>edit</c> when it is writable; null mounts none, and a profile without it hashes
    /// as before.
    /// </summary>
    public AgentMount? Mount { get; set; }

    /// <summary>
    /// What the person may say beside requests in a voice session, matched by the harness with no model. Never read by the
    /// model, so it is no part of <see cref="ContentHash"/>: changing it does not move the agent to a new prompt family.
    /// </summary>
    public IReadOnlyList<VoiceCommand>? VoiceCommands { get; set; }

    /// <summary>
    /// How the agent's knowledge is placed beside a message: the most documents, each whole or as its best passage, the
    /// links of what is placed followed, a budget, and floors of the agent's own (<see cref="ProfileKnowledge"/>). Null
    /// places the best passages over the deployment's floor. It changes nothing before the conversation, so it is no part
    /// of <see cref="ContentHash"/>: a cut measured again holds from the next turn without moving the agent to a new
    /// prompt family.
    /// </summary>
    public ProfileKnowledge? Knowledge { get; set; }

    /// <summary>
    /// Whether the agent has the person's memory: false takes away <c>remember</c> and <c>forget</c>, the memory's wording
    /// of the base prompt, the <c>&lt;memory&gt;</c> block, the memory's search beside a message and the memory review, and
    /// <c>recall</c> searches the agent's knowledge alone. Null and true have it; the harness registers true as null, so
    /// saying the default hashes as leaving it out.
    /// </summary>
    public bool? Memory { get; set; }

    /// <summary>
    /// The hidden tool whose text stands beside a person's message, called with no arguments before each turn a message of
    /// theirs starts; null has none. The model never reads the name, so it is no part of <see cref="ContentHash"/>. Only an
    /// agent whose tools the harness runs itself is asked.
    /// </summary>
    public string? Beside { get; set; }

    /// <summary>
    /// From how many calls that change something on a turn is worth learning from: whoever answered is then asked, once the answer
    /// is given, for the shortest way to what the person wanted, which is saved as a line of their memory. Null asks for none. The model reads nothing of it
    /// before the conversation, so it is no part of <see cref="ContentHash"/>.
    /// </summary>
    public int? LearnsAfter { get; set; }

    /// <summary>
    /// The modes a conversation with the agent may be set to (<see cref="ConversationModes"/>), the first of them the one it
    /// begins in; null offers none. The model reads the mode beside a message, never before the conversation, so it is no
    /// part of <see cref="ContentHash"/>.
    /// </summary>
    public IReadOnlyList<string>? Modes { get; set; }

    /// <summary>The data the harness's reply guards are driven by.</summary>
    public ProfileGuards Guards { get; set; } = new();

    /// <summary>
    /// The sub-agents of a kind of their own a tool's result may start: each has its instructions and tools, and none of the agent's.
    /// The agent's model reads nothing of them, so they are no part of <see cref="ContentHash"/>. Absent: none.
    /// </summary>
    public IReadOnlyList<ProfileHelper>? Helpers { get; set; }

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
    /// What a tool call that does not answer in time does to its turn: <see cref="ToolTimeouts.Error"/> (the default when
    /// absent) tells the model the tool did not answer and the turn goes on; <see cref="ToolTimeouts.Interrupt"/> ends the
    /// turn as interrupted, with the call recorded as cut off, so the model does not go on without the call's answer.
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
        var element = JsonSerializer.SerializeToElement(this with { VoiceCommands = null, Knowledge = null, Beside = null, LearnsAfter = null, Modes = null, Helpers = null }, AgentContractsJsonContext.Default.PluginProfile);
        return Convert.ToHexStringLower(TheKrystalShip.Hashing.Sha256.HashData(Encoding.UTF8.GetBytes(CanonicalJson.Write(element))));
    }

    /// <summary>The profile as camelCase JSON text.</summary>
    public string ToJson() => JsonSerializer.Serialize(this, AgentContractsJsonContext.Default.PluginProfile);

    /// <summary>A profile from its JSON text; null when the text is the JSON value <c>null</c>.</summary>
    /// <exception cref="JsonException">The text is not JSON of the profile's shape.</exception>
    public static PluginProfile? FromJson(string json) =>
        JsonSerializer.Deserialize(json, AgentContractsJsonContext.Default.PluginProfile);
}

/// <summary>
/// A sub-agent of a kind of its own (<see cref="PluginProfile.Helpers"/>): one job, with instructions and tools for that job alone.
/// </summary>
public sealed record ProfileHelper
{
    /// <summary>What a result names it by.</summary>
    public string Name { get; set; } = "";

    /// <summary>Its instructions, in the place the agent's have in the agent's own prompt.</summary>
    public string Instructions { get; set; } = "";

    /// <summary>The agent's tools it is offered.</summary>
    public IReadOnlyList<ProfileTool> Tools { get; set; } = [];

    /// <summary>The harness's own tools it is offered, by name.</summary>
    public IReadOnlyList<string> BaseTools { get; set; } = [];

    /// <summary>The most model requests of one turn; absent: unlimited.</summary>
    public int? Steps { get; set; }

    /// <summary>Whether it reasons before it answers; absent: the harness's default.</summary>
    public bool? Think { get; set; }

    /// <summary>The tool a call of which has to have succeeded before it may end its turn; absent: it ends when it stops.</summary>
    public string? Until { get; set; }

    /// <summary>What it reads when it stops before that.</summary>
    public string? UntilNote { get; set; }
}

/// <summary>The values of a profile's <see cref="PluginProfile.ToolTimeout"/>.</summary>
public static class ToolTimeouts
{
    /// <summary>A call that does not answer in time is an error result; the turn goes on.</summary>
    public const string Error = "error";

    /// <summary>A call that does not answer in time ends the turn as interrupted.</summary>
    public const string Interrupt = "interrupt";
}

/// <summary>The modes an agent may offer for a conversation: what it may do there, as the person set it.</summary>
public static class ConversationModes
{
    /// <summary>Each change is asked about, as the agent's rules have it.</summary>
    public const string Ask = "ask";

    /// <summary>A change of the agent's files is made without asking, and everything else asks as in <see cref="Ask"/>.</summary>
    public const string Edits = "edits";

    /// <summary>
    /// Nothing is changed: a change of the agent's files and a tool of the agent's that changes something are refused, and
    /// every command of the shell asks, whatever was allowed before. The answer is a plan.
    /// </summary>
    public const string Plan = "plan";

    /// <summary>Every mode.</summary>
    public static IReadOnlyList<string> All { get; } = [Ask, Edits, Plan];
}

/// <summary>The classes a tool is declared as.</summary>
public static class ToolClasses
{
    /// <summary>Reads state and changes nothing.</summary>
    public const string Read = "read";

    /// <summary>Looks something up in a corpus or on the web.</summary>
    public const string Search = "search";

    /// <summary>Fetches a document by address.</summary>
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

    /// <summary>Whether the tool is reached through a skill that lists it: its first call before it is brought in loads the skill, and one that changes something runs when it is made again.</summary>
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
    /// as <c>tool_search</c> would, and makes them callable. Null names none, and a skill without it
    /// hashes as before.
    /// </summary>
    public IReadOnlyList<string>? AllowedTools { get; set; }
}

/// <summary>
/// How an agent's knowledge is placed beside a message (<see cref="PluginProfile.Knowledge"/>). <see cref="Problems"/> holds
/// its rules: the agent's server refuses to start on a fault, and the harness leaves a faulty one out whole.
/// </summary>
public sealed record ProfileKnowledge
{
    /// <summary>The fewest documents <see cref="Documents"/> may name.</summary>
    public const int MinDocuments = 1;

    /// <summary>The most documents <see cref="Documents"/> may name.</summary>
    public const int MaxDocuments = 20;

    /// <summary>The fewest characters <see cref="Budget"/> may name.</summary>
    public const int MinBudget = 1_000;

    /// <summary>The most characters <see cref="Budget"/> may name.</summary>
    public const int MaxBudget = 100_000;

    /// <summary>The most documents found by meaning, each once at its best passage's similarity; required.</summary>
    public int? Documents { get; set; }

    /// <summary>Whether a found document is placed whole rather than its best passage; absent: false.</summary>
    public bool? Whole { get; set; }

    /// <summary>
    /// Whether the links of the text placed for each found document (the whole document's, or its passage's) are followed
    /// one step, placing each linked document's first passage; absent: false.
    /// </summary>
    public bool? Links { get; set; }

    /// <summary>The most characters placed beside one message; absent: no budget.</summary>
    public int? Budget { get; set; }

    /// <summary>Floors of the agent's own, one per collection; absent: the deployment's floor for every collection.</summary>
    public IReadOnlyList<ProfileKnowledgeFloor>? Floors { get; set; }

    /// <summary>Each fault of <paramref name="knowledge"/>, naming its field; empty when it has none or is null.</summary>
    public static IReadOnlyList<string> Problems(ProfileKnowledge? knowledge)
    {
        if (knowledge is null)
            return [];
        var problems = new List<string>();
        if (knowledge.Documents is not { } documents)
            problems.Add("knowledge.documents is required");
        else if (documents is < MinDocuments or > MaxDocuments)
            problems.Add($"knowledge.documents is {documents}; it is {MinDocuments} to {MaxDocuments}");
        if (knowledge.Budget is { } budget && budget is < MinBudget or > MaxBudget)
            problems.Add($"knowledge.budget is {budget}; it is {MinBudget} to {MaxBudget}");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var floors = knowledge.Floors ?? [];
        for (var i = 0; i < floors.Count; i++)
        {
            var at = $"knowledge.floors[{i}]";
            if (floors[i] is not { } floor)
            {
                problems.Add($"{at} is empty");
                continue;
            }

            if (string.IsNullOrWhiteSpace(floor.Collection))
                problems.Add($"{at}.collection is required");
            else if (!seen.Add(floor.Collection))
                problems.Add($"{at}.collection '{floor.Collection}' has a floor already");
            if (floor.Floor is not { } value)
                problems.Add($"{at}.floor is required");
            else if (!(value > 0 && value < 1))
                problems.Add($"{at}.floor is {value.ToString(System.Globalization.CultureInfo.InvariantCulture)}; it is strictly between 0 and 1");
            if (string.IsNullOrWhiteSpace(floor.Model))
                problems.Add($"{at}.model is required");
            if (floor.Width is not { } width)
                problems.Add($"{at}.width is required");
            else if (width <= 0)
                problems.Add($"{at}.width is {width}; it is a positive number of dimensions");
        }

        return problems;
    }
}

/// <summary>A floor of an agent's own for one collection's passages, measured on one embedding model at one width.</summary>
public sealed record ProfileKnowledgeFloor
{
    /// <summary>The collection: the name an operator gave the directory, or <c>folder</c> for the agent's folder.</summary>
    public string Collection { get; set; } = "";

    /// <summary>The least similarity a passage needs, strictly between 0 and 1.</summary>
    public double? Floor { get; set; }

    /// <summary>The embedding model it was measured on, as the engine's vector id (<c>embeddinggemma-2/q8_0</c>).</summary>
    public string Model { get; set; } = "";

    /// <summary>The width of the vectors it was measured on.</summary>
    public int? Width { get; set; }
}

/// <summary>The checks the harness holds an agent's replies to, as data.</summary>
public sealed record ProfileGuards
{
    /// <summary>
    /// Whether a reply is held to the figures the turn was given: a run of four or more digits that appears
    /// nowhere in what the turn was given is sent back once and then corrected. Applies to a turn that called a tool.
    /// </summary>
    public bool FabricatedFigures { get; set; } = true;
}
