using System.Text.Json;
using System.Text.Json.Serialization;

namespace TheKrystalShip.Assistant.Front.Identity;

/// <summary>What <c>/token</c> answers a token exchange with (RFC 8693 §2.2.1), with the provider's extension <c>subject_audience</c>.</summary>
internal sealed record ExchangeAnswer
{
    [JsonPropertyName("access_token")] public string AccessToken { get; set; } = "";

    [JsonPropertyName("expires_in")] public long ExpiresIn { get; set; }

    /// <summary>The audience the subject token carried, as the provider that verified it says.</summary>
    [JsonPropertyName("subject_audience")] public string? SubjectAudience { get; set; }
}

/// <summary>What <c>/token</c> answers a grant's start, renewal or exchange with.</summary>
internal sealed record GrantTokenAnswer
{
    [JsonPropertyName("access_token")] public string AccessToken { get; set; } = "";

    [JsonPropertyName("refresh_token")] public string? RefreshToken { get; set; }

    [JsonPropertyName("expires_in")] public long ExpiresIn { get; set; }
}

/// <summary>An OAuth error body.</summary>
internal sealed record OAuthErrorBody
{
    [JsonPropertyName("error")] public string Error { get; set; } = "";

    [JsonPropertyName("error_description")] public string? ErrorDescription { get; set; }
}

/// <summary>
/// The claims the front reads off an access token's payload. The identity provider has verified the token in the same
/// exchange that returned it, so the payload is read, never trusted on its own.
/// </summary>
internal sealed record TokenClaims
{
    [JsonPropertyName("sub")] public string? Sub { get; set; }

    [JsonPropertyName("exp")] public long? Exp { get; set; }

    [JsonPropertyName("name")] public string? Name { get; set; }

    [JsonPropertyName("preferred_username")] public string? PreferredUsername { get; set; }

    [JsonPropertyName("tks_actions")]
    [JsonConverter(typeof(StringOrArrayConverter))]
    public string[]? Actions { get; set; }
}

/// <summary>Reads a claim that is one string or an array of strings, without reflection.</summary>
internal sealed class StringOrArrayConverter : JsonConverter<string[]>
{
    public override string[]? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
            return [reader.GetString()!];
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            reader.Skip();
            return null;
        }

        var values = new List<string>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType == JsonTokenType.String)
                values.Add(reader.GetString()!);
            else
                reader.Skip();
        }

        return [.. values];
    }

    public override void Write(Utf8JsonWriter writer, string[] value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (var item in value)
            writer.WriteStringValue(item);
        writer.WriteEndArray();
    }
}

[JsonSerializable(typeof(ExchangeAnswer))]
[JsonSerializable(typeof(GrantTokenAnswer))]
[JsonSerializable(typeof(OAuthErrorBody))]
[JsonSerializable(typeof(TokenClaims))]
internal sealed partial class AuthJsonContext : JsonSerializerContext;
