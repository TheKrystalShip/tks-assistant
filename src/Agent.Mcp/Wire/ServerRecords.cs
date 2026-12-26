using System.Text.Json.Serialization;

namespace TheKrystalShip.Agent.Mcp;

/// <summary>The body of a protected resource's metadata document (RFC 9728), as far as the harness reads it.</summary>
public sealed record ProtectedResourceDocument
{
    [JsonPropertyName("resource")]
    public string Resource { get; init; } = "";

    [JsonPropertyName("authorization_servers")]
    public string[] AuthorizationServers { get; init; } = [];

    [JsonPropertyName("bearer_methods_supported")]
    public string[] BearerMethodsSupported { get; init; } = ["header"];
}
