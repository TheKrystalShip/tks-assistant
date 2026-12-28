using System.Text.Json;
using System.Text.Json.Serialization;

namespace TheKrystalShip.Harness.Outside.Vendors;

/// <summary>The request that opens or takes up a session, as the protocol has it. What is a vendor's own stands in <c>_meta</c>.</summary>
internal sealed record SessionRequest<TMeta>(long Id, string Method, SessionSetup<TMeta> Params)
{
    public string Jsonrpc => "2.0";

    /// <param name="instructions">How our instructions are handed over; null for a vendor that takes them in <paramref name="meta"/>.</param>
    /// <param name="server">The name its tools carry to the model.</param>
    /// <param name="options">Whether the settings go along: version 1 has none here.</param>
    public static SessionRequest<TMeta> Of(long id, SessionWish wish, string server, SystemPrompt? instructions, TMeta? meta, bool options = true) => new(
        id, wish.Session is null ? "session/new" : "session/resume", new SessionSetup<TMeta>(
            wish.Session, wish.Folder, instructions,
            [new ServerEntry(server, wish.Door.Url, [new ServerHeader("Authorization", "Bearer " + wish.Door.Secret)])],
            options ? wish.Options : null, meta));
}

internal sealed record SessionSetup<TMeta>(
    string? SessionId, string Cwd, SystemPrompt? SystemPrompt, IReadOnlyList<ServerEntry> McpServers, IReadOnlyList<OptionSet>? ConfigOptions, [property: JsonPropertyName("_meta")] TMeta? Meta);

/// <param name="Mode"><c>override</c> in place of the vendor's own, <c>append</c> after them.</param>
internal sealed record SystemPrompt(string Mode, IReadOnlyList<SystemText> Content)
{
    public static SystemPrompt Of(string mode, string text) => new(mode, [new SystemText(text)]);
}

internal sealed record SystemText(string Text)
{
    public string Type => "text";
}

internal sealed record ServerEntry(string Name, string Url, IReadOnlyList<ServerHeader> Headers)
{
    public string Type => "http";
}

internal sealed record ServerHeader(string Name, string Value);

internal sealed record NoMeta;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(SessionRequest<ClaudeMeta>))]
[JsonSerializable(typeof(SessionRequest<NoMeta>))]
[JsonSerializable(typeof(SessionRequest<AntigravityMeta>))]
[JsonSerializable(typeof(CodexConfig))]
[JsonSerializable(typeof(AntigravitySettings))]
[JsonSerializable(typeof(OpenCodeConfig))]
internal sealed partial class VendorsJson : JsonSerializerContext;
