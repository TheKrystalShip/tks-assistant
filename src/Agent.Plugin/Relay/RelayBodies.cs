using System.Text.Json;
using System.Text.Json.Serialization;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Plugin;

// The bodies the plugin's own routes take and answer, and the few frames only the plugin writes. A turn's
// frames and a person's events are the harness's own (docs/harness-protocol.md), relayed as they are.

/// <summary>A frame the plugin itself writes to a stream: one the harness has no frame for.</summary>
internal abstract record PluginFrame
{
    /// <summary>The frame's name: the SSE <c>event:</c> and the in-band <c>type</c>.</summary>
    public abstract string Type { get; }
}

/// <summary>
/// <c>confirmation.running</c> on the person's event stream: the undo of a change has started to run. Only the
/// plugin knows it, since the harness learns of a change's end, not of its running.
/// </summary>
internal sealed record ConfirmationRunningFrame : PluginFrame
{
    public override string Type => "confirmation.running";
    public string ConversationId { get; set; } = "";
    public string Handle { get; set; } = "";
}

/// <summary>The body of <c>POST /turns/{turnId}/permissions/{requestId}</c>.</summary>
internal sealed record PermissionReplyBody
{
    public string? Reply { get; set; }
    public string? Message { get; set; }
}

/// <summary>A step of a confirmed action that is running.</summary>
internal sealed record ConfirmProgressFrame : PluginFrame
{
    public override string Type => "progress";
    public string Label { get; set; } = "";
    public string Status { get; set; } = "active";
}

/// <summary>What a confirmation came to: the buffered answer, and the terminal <c>result</c> frame of the streamed one.</summary>
internal sealed record ConfirmResultFrame : PluginFrame
{
    public override string Type => "result";
    public string Handle { get; set; } = "";
    public string Decision { get; set; } = "";
    public string Status { get; set; } = "";
    public bool Success { get; set; }
    public string Text { get; set; } = "";
    public JsonElement? Card { get; set; }
}

/// <summary>The body of <c>POST /confirm</c>.</summary>
internal sealed record ConfirmBody
{
    public string? Handle { get; set; }
    public string? Decision { get; set; }

    /// <summary>The conversation a change or edit belongs to, so one the plugin no longer holds is found again.</summary>
    public string? ConversationId { get; set; }
}

/// <summary>The answer of a turn asked for without <c>Accept: text/event-stream</c>.</summary>
internal sealed record TurnAnswerWire
{
    public string Text { get; set; } = "";
    public DateTimeOffset CompletedAt { get; set; }
    public TurnUsage? Usage { get; set; }
    public long TurnId { get; set; }
}

/// <summary>
/// The body of a refusal: a sentence a person can read, and the code a client acts on. <see cref="Home"/> names the
/// harness a conversation runs on, with <c>conversation-elsewhere</c>.
/// </summary>
internal sealed record RefusalWire(string Error, string Code, string? Home = null);

/// <summary>The body of <c>POST /turn</c>.</summary>
internal sealed record TurnBody
{
    /// <summary>The message. Optional when <see cref="Answers"/> or <see cref="Attachments"/> is given, and absent on a <see cref="Resume"/>.</summary>
    public string? Prompt { get; set; }

    /// <summary>
    /// Continues the conversation's unfinished turn from its steps instead of starting one (<see cref="TurnRequest.Resume"/>).
    /// The body then carries no prompt, answers or attachments: the turn has its own.
    /// </summary>
    public bool? Resume { get; set; }

    /// <summary>
    /// Continues the conversation's last turn with a turn of its own, which carries no prompt (<see cref="TurnRequest.Continue"/>).
    /// The body then carries no prompt, answers or attachments.
    /// </summary>
    public bool? Continue { get; set; }

    /// <summary>The person's answers to the questions the previous turn asked, in the shape of <see cref="QuestionAnswer"/>.</summary>
    public IReadOnlyList<QuestionAnswer>? Answers { get; set; }

    /// <summary>The ids of the person's uploads the message carries (<c>POST /attachments</c>), in order.</summary>
    public IReadOnlyList<string>? Attachments { get; set; }
    public string? ConversationId { get; set; }
    public string? MessageId { get; set; }
    public string? Style { get; set; }

    /// <summary>
    /// <c>steer</c> (the default) or <c>queue</c>: how the message reaches a conversation a turn runs on
    /// (<see cref="TurnRequest.Delivery"/>).
    /// </summary>
    public string? Delivery { get; set; }

    /// <summary>Whether the reply is read aloud as it is written, as <c>audio.delta</c> frames.</summary>
    public bool? Speak { get; set; }

    /// <summary><c>wav</c> (the default) or <c>pcm</c> (24 kHz mono 16-bit, for a voice channel).</summary>
    public string? SpeechFormat { get; set; }

    /// <summary>
    /// The hash of a profile the caller registered (<c>PUT /profiles</c>), which the turn runs under and whose
    /// tools the caller runs. Absent runs the plugin's own profile.
    /// </summary>
    public string? ProfileHash { get; set; }

    /// <summary>
    /// Live state this turn carries after the plugin's own blocks, as the harness's <c>context</c>. Taken only
    /// with <see cref="ProfileHash"/>, and bounded by <see cref="AssistantPluginOptions.MaxClientContextBlocks"/>
    /// and <see cref="AssistantPluginOptions.MaxClientContextChars"/>.
    /// </summary>
    public IReadOnlyList<ContextBlock>? Context { get; set; }

    /// <summary>
    /// Permission rules that narrow this turn, as the harness's <c>rules</c>. Taken only with
    /// <see cref="ProfileHash"/>, and only <c>deny</c> rules: a client never loosens what the profile or the
    /// person decides.
    /// </summary>
    public IReadOnlyList<PermissionRule>? Rules { get; set; }

    /// <summary>The turn's switches, as the harness's <c>switches</c>. Taken only with <see cref="ProfileHash"/>.</summary>
    public TurnSwitches? Switches { get; set; }
}

/// <summary>The body of <c>POST /conversations/{id}/compact</c>; the body is optional.</summary>
internal sealed record CompactBody
{
    /// <summary>The hash of a profile the caller registered, which the compaction runs under. Absent compacts under the plugin's own profile.</summary>
    public string? ProfileHash { get; set; }
}

/// <summary>The body of <c>POST /commands/{name}</c>.</summary>
internal sealed record CommandBody
{
    public string? ConversationId { get; set; }
    public string? Argument { get; set; }
}

/// <summary>A parameter of a tool, as <c>GET /tools</c> lists it.</summary>
internal sealed record ToolParameterView
{
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public bool Required { get; set; }
    public string Type { get; set; } = "string";
    public IReadOnlyList<string>? AllowedValues { get; set; }
}

/// <summary>A tool of the plugin's catalog, as <c>GET /tools</c> lists it.</summary>
internal sealed record ToolView
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string Class { get; set; } = "";
    public bool? Deferred { get; set; }
    public IReadOnlyList<ToolParameterView> Parameters { get; set; } = [];
}

/// <summary>The answer to <c>GET /tools</c>.</summary>
internal sealed record ToolList
{
    public IReadOnlyList<ToolView> Tools { get; set; } = [];
}

/// <summary>A skill of the plugin's profile, as <c>GET /skills</c> lists it: what it is called and what it does.</summary>
internal sealed record SkillView
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
}

/// <summary>The answer to <c>GET /skills</c>.</summary>
internal sealed record SkillList
{
    public IReadOnlyList<SkillView> Skills { get; set; } = [];
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ConfirmationRunningFrame))]
[JsonSerializable(typeof(PermissionReplyBody))]
[JsonSerializable(typeof(ConfirmProgressFrame))]
[JsonSerializable(typeof(ConfirmResultFrame))]
[JsonSerializable(typeof(ConfirmBody))]
[JsonSerializable(typeof(TurnAnswerWire))]
[JsonSerializable(typeof(RefusalWire))]
[JsonSerializable(typeof(TurnBody))]
[JsonSerializable(typeof(CommandBody))]
[JsonSerializable(typeof(CompactBody))]
[JsonSerializable(typeof(ToolList))]
[JsonSerializable(typeof(SkillList))]
internal sealed partial class RelayJsonContext : JsonSerializerContext;
