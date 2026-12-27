using System.Text.Json;
using System.Text.Json.Serialization;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Assistant.Front.Relay;

// The bodies the front's own routes take and answer.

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
[JsonSerializable(typeof(AcpOpenBody))]
[JsonSerializable(typeof(AcpOpened))]
[JsonSerializable(typeof(RefusalBody))]
[JsonSerializable(typeof(CommandBody))]
[JsonSerializable(typeof(HealthBody))]
[JsonSerializable(typeof(TheKrystalShip.Assistant.Front.Identity.ActionManifest))]
internal sealed partial class FrontJsonContext : JsonSerializerContext;
