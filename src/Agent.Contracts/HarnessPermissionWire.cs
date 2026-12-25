using System.Text.Json.Serialization;

namespace TheKrystalShip.Agent.Contracts;

// Permission, after OpenCode: rules of a permission, a pattern and an action, evaluated by the harness when a
// tool asks from inside its call; an ask the person answers once, always or reject; the approvals an always
// saves. docs/harness-protocol.md is the prose (decisions 0110 and 0114).

/// <summary>What a rule does to a request it matches, as <see cref="PermissionRule.Action"/> names it.</summary>
public static class PermissionActions
{
    /// <summary>The call runs without asking.</summary>
    public const string Allow = "allow";

    /// <summary>The person is asked.</summary>
    public const string Ask = "ask";

    /// <summary>The call is refused without asking.</summary>
    public const string Deny = "deny";

    /// <summary>Every action a rule may carry.</summary>
    public static IReadOnlyList<string> All { get; } = [Allow, Ask, Deny];
}

/// <summary>How the person answered an ask, as <see cref="PermissionReplyPost.Reply"/> names it.</summary>
public static class PermissionReplies
{
    /// <summary>Runs this call.</summary>
    public const string Once = "once";

    /// <summary>Runs this call, and saves an allow rule for the ask's saved patterns.</summary>
    public const string Always = "always";

    /// <summary>Refuses this call, and every other ask the turn is waiting on.</summary>
    public const string Reject = "reject";

    /// <summary>Every reply.</summary>
    public static IReadOnlyList<string> All { get; } = [Once, Always, Reject];
}

/// <summary>
/// One rule, OpenCode's: a permission and a pattern, each a wildcard (<c>*</c> any run of characters,
/// <c>?</c> one), and what a request they both match comes to.
/// </summary>
public sealed record PermissionRule
{
    /// <summary>The permission a tool asks for; by convention the tool's own name.</summary>
    public string Permission { get; set; } = "";

    /// <summary>What the request acts on, as the tool names it: a server, a file, a film.</summary>
    public string Pattern { get; set; } = "*";

    /// <summary>One of <see cref="PermissionActions"/>.</summary>
    public string Action { get; set; } = PermissionActions.Ask;

    /// <summary>
    /// How a person reads the permission, on a profile's default rule: <c>Restart servers</c>. A default that asks
    /// and has a title is offered as a rule of a conversation (<see cref="ConversationRule"/>); absent elsewhere.
    /// </summary>
    public string? Title { get; set; }
}

/// <summary>
/// The body of <c>POST /turns/{turnId}/tools/{callId}/permission</c>: a running call asks whether it may go
/// on, as an OpenCode tool calls <c>ctx.ask</c>.
/// </summary>
public sealed record PermissionAskPost
{
    /// <summary>The permission asked for; the call's tool when absent.</summary>
    public string? Permission { get; set; }

    /// <summary>What the call acts on; each is evaluated, and one denied denies the call.</summary>
    public IReadOnlyList<string> Patterns { get; set; } = [];

    /// <summary>The patterns an <c>always</c> saves an allow rule for; <see cref="Patterns"/> when absent.</summary>
    public IReadOnlyList<string>? Always { get; set; }

    /// <summary>
    /// Whether the ask goes to the person every time, whatever the rules, approvals and conversation settings say. Its
    /// request carries an empty <see cref="PermissionRequest.Always"/>, so a surface offers Allow once and Reject.
    /// </summary>
    public bool EveryTime { get; set; }

    /// <summary>
    /// The rule of the harness's own a command met (<see cref="AlwaysAskRules"/>), on an ask of its shell. The harness alone
    /// sets it, so no host or server sends it.
    /// </summary>
    [JsonIgnore]
    public string? Rule { get; set; }

    /// <summary>The action as a person reads it, a short line: <c>Stop Valheim</c>.</summary>
    public string Title { get; set; } = "";

    /// <summary>A sentence the person decides on.</summary>
    public string? Summary { get; set; }

    /// <summary>What the call would edit, each text whole before and after, for a surface to show as a diff.</summary>
    public IReadOnlyList<ChangeEdit>? Edits { get; set; }

    /// <summary>
    /// Whether a push notification's buttons may answer it. A tool whose action runs only with a credential
    /// the person presents sets false, and the push it gets carries no buttons.
    /// </summary>
    public bool Notification { get; set; } = true;

    /// <summary>
    /// Whether the ask is put again because what the person was shown changed since they answered it. An MCP server sets it
    /// in <c>com.thekrystalship/permission</c> when it asks again; the harness copies it to <see cref="PermissionRequest.Reasked"/>.
    /// </summary>
    public bool Reasked { get; set; }
}

/// <summary>The answer to <see cref="PermissionAskPost"/>.</summary>
public sealed record PermissionDecision
{
    /// <summary>The ask's id, which its <c>permission.asked</c> and <c>permission.replied</c> frames carry.</summary>
    public string RequestId { get; set; } = "";

    /// <summary>
    /// <see cref="PermissionActions.Allow"/> (go on), <see cref="PermissionActions.Deny"/> (stop; the harness
    /// writes what the model reads), or <see cref="PermissionActions.Ask"/> (the person was asked; wait for
    /// <c>permission.replied</c> on the turn's stream).
    /// </summary>
    public string Effect { get; set; } = "";
}

/// <summary>An ask put to the person, as every frame and record carries it.</summary>
public sealed record PermissionRequest
{
    public string RequestId { get; set; } = "";

    /// <summary>The call that asked.</summary>
    public string CallId { get; set; } = "";

    /// <summary>The tool that asked.</summary>
    public string Tool { get; set; } = "";

    public string Permission { get; set; } = "";

    public IReadOnlyList<string> Patterns { get; set; } = [];

    public IReadOnlyList<string> Always { get; set; } = [];

    public string Title { get; set; } = "";

    public string? Summary { get; set; }

    public IReadOnlyList<ChangeEdit>? Edits { get; set; }

    /// <summary>Whether a push notification's buttons may answer it.</summary>
    public bool Notification { get; set; } = true;

    /// <summary>True when the ask is put again because what the person was shown changed since they answered it.</summary>
    public bool Reasked { get; set; }

    /// <summary>
    /// The rule a command met that always asks, one of <see cref="AlwaysAskRules"/>; absent on every other ask. No approval,
    /// rule or conversation setting answers such an ask, <see cref="Always"/> is empty, and <see cref="Summary"/> is the
    /// command, whole.
    /// </summary>
    public string? Rule { get; set; }
}

/// <summary>The commands of the harness's shell that ask the person every time, whatever was allowed before.</summary>
public static class AlwaysAskRules
{
    /// <summary>A push to a remote. The one the person may switch off, for one project (<see cref="AlwaysAsk.Folder"/>).</summary>
    public const string Push = "push";

    /// <summary>Running what this command or an earlier one of the conversation downloaded, or installing it as a package.</summary>
    public const string Download = "download";

    /// <summary>Adding a source the system installs packages from, or trusting the key of one.</summary>
    public const string Source = "source";

    /// <summary>Deleting a system folder, a home or the project's whole folder.</summary>
    public const string Delete = "delete";

    /// <summary>Writing to a disk device, or making a file system on one.</summary>
    public const string Disk = "disk";

    /// <summary>Publishing a package, or the project's own <c>publish</c>.</summary>
    public const string Publish = "publish";

    /// <summary>
    /// A command whose parts are only known when it runs, where they could be any of the others, or one that cannot be read to
    /// its end.
    /// </summary>
    public const string Unclear = "unclear";
}

/// <summary>One of <see cref="AlwaysAskRules"/> as the person's list of what the assistant asks about shows it.</summary>
public sealed record AlwaysAsk
{
    /// <summary>One of <see cref="AlwaysAskRules"/>.</summary>
    public string Rule { get; set; } = "";

    /// <summary>How a person reads it: <c>Push to a remote</c>.</summary>
    public string Title { get; set; } = "";

    /// <summary>
    /// The project's folder, on a rule the person may switch off there (<see cref="AlwaysAskPost"/>); absent on one that
    /// always holds.
    /// </summary>
    public string? Folder { get; set; }

    /// <summary>Whether it asks. False only on a rule the person switched off for <see cref="Folder"/>.</summary>
    public bool Asks { get; set; } = true;
}

/// <summary>
/// The body of <c>PUT /people/{subject}/permissions/always/{rule}</c>: whether a rule with an <see cref="AlwaysAsk.Folder"/> asks
/// in it.
/// </summary>
public sealed record AlwaysAskPost
{
    public bool Asks { get; set; } = true;
}

/// <summary>
/// How an ask ended, as a recorded call keeps it: answered by the person, or allowed by the conversation's own rules
/// without asking.
/// </summary>
public sealed record PermissionOutcome
{
    /// <summary>The reply of a call the conversation's own rules allowed, which nobody was asked about.</summary>
    public const string Here = "here";

    /// <summary>What was asked.</summary>
    public PermissionRequest Request { get; set; } = new();

    /// <summary>One of <see cref="PermissionReplies"/>, or <see cref="Here"/>.</summary>
    public string Reply { get; set; } = "";

    /// <summary>What the person wrote with a rejection; absent when they wrote nothing.</summary>
    public string? Message { get; set; }

    /// <summary>
    /// The surface the answer came from, as a person reads it (<see cref="AnswerSources"/>); absent on an answer that came
    /// from no surface, a call the conversation's own rules allowed, or one recorded before the field.
    /// </summary>
    public string? Source { get; set; }

    /// <summary>When the answer arrived; absent on a call the conversation's own rules allowed and on one recorded before the field.</summary>
    public DateTimeOffset? RepliedAt { get; set; }
}

/// <summary>The sources of an answer the front names itself; a site is named by its agent's display name.</summary>
public static class AnswerSources
{
    /// <summary>The answer came from a button of a push notification.</summary>
    public const string Notification = "a notification";

    /// <summary>The answer was spoken in a voice session and read as a yes or a no.</summary>
    public const string Voice = "voice";

    /// <summary>The longest source the harness records.</summary>
    public const int MaxLength = 64;
}

/// <summary>The body of <c>POST /people/{subject}/turns/{turnId}/permissions/{requestId}</c>: the person's answer.</summary>
public sealed record PermissionReplyPost
{
    /// <summary>One of <see cref="PermissionReplies"/>.</summary>
    public string Reply { get; set; } = "";

    /// <summary>Feedback with a rejection, which the model reads in place of the call's result.</summary>
    public string? Message { get; set; }

    /// <summary>
    /// The surface the answer is sent from, named as a person reads it: the site's application name, or
    /// <see cref="AnswerSources.Notification"/>. The sender names it and the harness records it with the answer; at most
    /// <see cref="AnswerSources.MaxLength"/> characters.
    /// </summary>
    public string? Source { get; set; }
}

/// <summary>
/// <c>permission.asked</c> — a call waits on the person's answer. On a person's event stream it also names the
/// conversation and the turn it waits in.
/// </summary>
public sealed record PermissionAskedFrame : HarnessFrame
{
    public override string Type => FrameTypes.PermissionAsked;

    public PermissionRequest Request { get; set; } = new();

    /// <summary>The conversation the ask waits in; on a person's event stream only.</summary>
    public string? ConversationId { get; set; }

    /// <summary>The turn the ask waits in; on a person's event stream only.</summary>
    public string? TurnId { get; set; }

    /// <summary>
    /// When a notification of the ask may be sent: the end of the person's quiet hours, for an ask of a turn nobody started
    /// that came inside them. Absent when it may be sent now.
    /// </summary>
    public DateTimeOffset? NotifyAfter { get; set; }
}

/// <summary>
/// <c>permission.replied</c> — an ask was answered, or ended with its turn. On the turn's stream it is what the
/// waiting call goes on from; on a person's event stream it also names the conversation and the turn.
/// </summary>
public sealed record PermissionRepliedFrame : HarnessFrame
{
    public override string Type => FrameTypes.PermissionReplied;

    public string RequestId { get; set; } = "";

    public string CallId { get; set; } = "";

    /// <summary>One of <see cref="PermissionReplies"/>.</summary>
    public string Reply { get; set; } = "";

    public string? Message { get; set; }

    /// <summary>The surface the answer came from (<see cref="PermissionReplyPost.Source"/>); absent when it named none.</summary>
    public string? Source { get; set; }

    /// <summary>When the answer arrived; absent when nobody answered.</summary>
    public DateTimeOffset? RepliedAt { get; set; }

    /// <summary>True when nobody answered: the ask ended with its turn, and <see cref="Reply"/> is a rejection. Absent otherwise.</summary>
    public bool? Lapsed { get; set; }

    /// <summary>The conversation the ask waited in; on a person's event stream only.</summary>
    public string? ConversationId { get; set; }

    /// <summary>The turn the ask waited in; on a person's event stream only.</summary>
    public string? TurnId { get; set; }
}

/// <summary>An allow rule an <c>always</c> saved for a person, under the plugin it was given in.</summary>
public sealed record SavedApproval
{
    public string Id { get; set; } = "";

    public string Permission { get; set; } = "";

    public string Pattern { get; set; } = "";

    /// <summary>The title of the ask it was saved from.</summary>
    public string Title { get; set; } = "";

    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>The answer of <c>GET /people/{subject}/permissions</c>: the rules a person's turns run under.</summary>
public sealed record PermissionList
{
    /// <summary>
    /// The profile's default rules, as declared, then the harness's own of its shell, on a host where each command asks.
    /// </summary>
    public IReadOnlyList<PermissionRule> Rules { get; set; } = [];

    /// <summary>The commands that ask every time, on a host with a shell that asks; absent elsewhere.</summary>
    public IReadOnlyList<AlwaysAsk>? Always { get; set; }

    /// <summary>The person's saved approvals under the plugin, newest first.</summary>
    public IReadOnlyList<SavedApproval> Approvals { get; set; } = [];
}

/// <summary>
/// A rule of one conversation: a permission the profile's defaults ask about, which the person allows in this
/// conversation alone, on every turn of it, attended or not. <see cref="ConversationRules.EveryAsk"/> as the permission
/// allows every ask of the conversation.
/// </summary>
public sealed record ConversationRule
{
    /// <summary>The permission, or <see cref="ConversationRules.EveryAsk"/>.</summary>
    public string Permission { get; set; } = "";

    /// <summary>How a person reads it, the profile's title; empty for <see cref="ConversationRules.EveryAsk"/>.</summary>
    public string Title { get; set; } = "";

    /// <summary>Whether the conversation allows it.</summary>
    public bool Allowed { get; set; }

    /// <summary>When it was last allowed or taken back; absent when it never was.</summary>
    public DateTimeOffset? ChangedAt { get; set; }
}

/// <summary>The rules a conversation offers and which of them it allows.</summary>
public static class ConversationRules
{
    /// <summary>The permission of the rule that allows every ask of the conversation.</summary>
    public const string EveryAsk = "*";
}

/// <summary>The answer of <c>GET /people/{subject}/conversations/{id}/rules</c>, and of a change to one.</summary>
public sealed record ConversationRuleList
{
    /// <summary>The offered rules in the profile's order, then <see cref="ConversationRules.EveryAsk"/>.</summary>
    public IReadOnlyList<ConversationRule> Rules { get; set; } = [];
}

/// <summary>The body of <c>POST /people/{subject}/conversations/{id}/rules</c>: allows a rule, or takes it back.</summary>
public sealed record ConversationRulePost
{
    /// <summary>An offered permission, or <see cref="ConversationRules.EveryAsk"/>.</summary>
    public string Permission { get; set; } = "";

    public bool Allowed { get; set; }
}

/// <summary>
/// <c>conversation.rules</c> — on a person's event stream: a conversation's own rules changed, on whichever surface.
/// </summary>
public sealed record ConversationRulesEvent : HarnessFrame
{
    public override string Type => FrameTypes.ConversationRules;

    public string ConversationId { get; set; } = "";

    /// <summary>The conversation's rules as they now stand.</summary>
    public IReadOnlyList<ConversationRule> Rules { get; set; } = [];
}
