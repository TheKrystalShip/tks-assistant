using System.Text.Json;
using System.Text.Json.Serialization;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Assistant.Front.Relay;

// The bodies the front's own routes take and answer, and the few frames only the front writes. A person's events
// are the harness's own, relayed as they are.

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

/// <summary>The body of a refusal: a sentence a person can read, and the code a client acts on.</summary>
internal sealed record RefusalBody(string Error, string Code);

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
[JsonSerializable(typeof(RefusalBody))]
[JsonSerializable(typeof(CommandBody))]
[JsonSerializable(typeof(HealthBody))]
[JsonSerializable(typeof(TheKrystalShip.Assistant.Front.Identity.ActionManifest))]
internal sealed partial class FrontJsonContext : JsonSerializerContext;
