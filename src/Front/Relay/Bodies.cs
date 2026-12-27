using System.Text.Json;
using System.Text.Json.Serialization;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Assistant.Front.Relay;

// The bodies the front's own routes take and answer, and the few frames only the front writes. A turn's frames and a person's
// events are the harness's own, relayed as they are.

/// <summary>A frame the front itself writes to a stream: one the harness has no frame for.</summary>
internal abstract record FrontFrame
{
    /// <summary>The frame's name: the SSE <c>event:</c> and the in-band <c>type</c>.</summary>
    public abstract string Type { get; }
}

/// <summary><c>confirmation.running</c> on the person's event stream: the undo of a change has started to run.</summary>
internal sealed record ConfirmationRunningFrame : FrontFrame
{
    public override string Type => "confirmation.running";
    public string ConversationId { get; set; } = "";
    public string Handle { get; set; } = "";
}

/// <summary>What a confirmation came to: the buffered answer, and the terminal <c>result</c> frame of the streamed one.</summary>
internal sealed record ConfirmResultFrame : FrontFrame
{
    public override string Type => "result";
    public string Handle { get; set; } = "";
    public string Decision { get; set; } = "";
    public string Status { get; set; } = "";
    public bool Success { get; set; }
    public string Text { get; set; } = "";
}

/// <summary>The body of <c>POST /confirm</c>.</summary>
internal sealed record ConfirmBody
{
    public string? Handle { get; set; }
    public string? Decision { get; set; }

    /// <summary>The conversation the change belongs to.</summary>
    public string? ConversationId { get; set; }
}

/// <summary>The body of <c>POST /turns/{turnId}/permissions/{requestId}</c>.</summary>
internal sealed record PermissionReplyBody
{
    public string? Reply { get; set; }
    public string? Message { get; set; }
}

/// <summary>The answer of a turn asked for without <c>Accept: text/event-stream</c>.</summary>
internal sealed record TurnAnswerBody
{
    public string Text { get; set; } = "";
    public DateTimeOffset CompletedAt { get; set; }
    public TurnUsage? Usage { get; set; }
    public long TurnId { get; set; }
}

/// <summary>The body of a refusal: a sentence a person can read, and the code a client acts on.</summary>
internal sealed record RefusalBody(string Error, string Code);

/// <summary>The body of <c>POST /turn</c>.</summary>
internal sealed record TurnBody
{
    /// <summary>The message. Optional when <see cref="Answers"/> or <see cref="Attachments"/> is given, and absent on a resume or a continuation.</summary>
    public string? Prompt { get; set; }

    /// <summary>Continues the conversation's unfinished turn from its steps instead of starting one.</summary>
    public bool? Resume { get; set; }

    /// <summary>Continues the conversation's last turn with a turn of its own, which carries no prompt.</summary>
    public bool? Continue { get; set; }

    /// <summary>The person's answers to the questions the previous turn asked.</summary>
    public IReadOnlyList<QuestionAnswer>? Answers { get; set; }

    /// <summary>The ids of the person's uploads the message carries, in order.</summary>
    public IReadOnlyList<string>? Attachments { get; set; }

    public string? ConversationId { get; set; }
    public string? MessageId { get; set; }

    /// <summary><c>voice</c> for a reply about to be read aloud.</summary>
    public string? Style { get; set; }

    /// <summary><c>queue</c> (the default) or <c>steer</c>.</summary>
    public string? Delivery { get; set; }

    /// <summary>The <c>recordId</c> of the last turn the conversation keeps, <c>0</c> for none: the turn rewinds the conversation first.</summary>
    public long? RewindThrough { get; set; }

    /// <summary>Whether the reply is read aloud as it is written, as <c>audio.delta</c> frames.</summary>
    public bool? Speak { get; set; }

    /// <summary><c>wav</c> (the default) or <c>pcm</c>.</summary>
    public string? SpeechFormat { get; set; }
}

/// <summary>The body of <c>POST /commands/{name}</c>.</summary>
internal sealed record CommandBody
{
    public string? ConversationId { get; set; }
    public string? Argument { get; set; }
}

/// <summary>The answer of <c>GET /health</c>.</summary>
internal sealed record HealthBody(string Status, bool Registered, IReadOnlyDictionary<string, string?> Agents);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ConfirmationRunningFrame))]
[JsonSerializable(typeof(ConfirmResultFrame))]
[JsonSerializable(typeof(AcpOpenBody))]
[JsonSerializable(typeof(AcpOpened))]
[JsonSerializable(typeof(ConfirmBody))]
[JsonSerializable(typeof(PermissionReplyBody))]
[JsonSerializable(typeof(TurnAnswerBody))]
[JsonSerializable(typeof(RefusalBody))]
[JsonSerializable(typeof(TurnBody))]
[JsonSerializable(typeof(CommandBody))]
[JsonSerializable(typeof(HealthBody))]
[JsonSerializable(typeof(TheKrystalShip.Assistant.Front.Identity.ActionManifest))]
internal sealed partial class FrontJsonContext : JsonSerializerContext;
