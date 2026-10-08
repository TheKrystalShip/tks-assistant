using System.Text.Json.Serialization;

namespace TheKrystalShip.Agent.Contracts;

/// <summary>
/// Source-generated serialization for the contract: camelCase names, case-insensitive reads, nulls
/// left out when written. Unknown properties are skipped on read, which is what makes a profile from a
/// newer plugin readable by an older harness.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(PluginProfile))]
public sealed partial class AgentContractsJsonContext : JsonSerializerContext;
