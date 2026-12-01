using System.Text.Json;
using System.Text.Json.Serialization;

namespace TheKrystalShip.Harness.Assistant;

/// <summary>What the identity provider's <c>/token</c> answers a token exchange or a refresh with.</summary>
internal sealed record TokenAnswer
{
    [JsonPropertyName("access_token")]
    public string AccessToken { get; init; } = "";

    [JsonPropertyName("refresh_token")]
    public string? RefreshToken { get; init; }

    [JsonPropertyName("expires_in")]
    public long ExpiresIn { get; init; }
}

/// <summary>An OAuth error body (RFC 6749 §5.2).</summary>
internal sealed record OAuthErrorBody
{
    [JsonPropertyName("error")]
    public string Error { get; init; } = "";

    [JsonPropertyName("error_description")]
    public string? ErrorDescription { get; init; }
}

/// <summary>The body of the entitlement lookup.</summary>
internal sealed record EntitlementsRequest
{
    [JsonPropertyName("subject")]
    public string Subject { get; init; } = "";
}

/// <summary>An application whose agent the person may reach.</summary>
internal sealed record EntitledApplication
{
    [JsonPropertyName("id")]
    public string Id { get; init; } = "";

    [JsonPropertyName("name")]
    public string Name { get; init; } = "";

    [JsonPropertyName("audience")]
    public string Audience { get; init; } = "";

    [JsonPropertyName("action")]
    public string Action { get; init; } = "";
}

/// <summary>The answer of the entitlement lookup.</summary>
internal sealed record EntitlementsAnswer
{
    [JsonPropertyName("subject")]
    public string Subject { get; init; } = "";

    [JsonPropertyName("applications")]
    public EntitledApplication[] Applications { get; init; } = [];
}

/// <summary>The claims of an access token the harness reads without verifying: the provider already accepted it as a subject.</summary>
internal sealed record TokenClaims
{
    [JsonPropertyName("sub")]
    public string? Subject { get; init; }
}

/// <summary>
/// What a tool that asked the person a question keeps with its call (<c>ToolAsk.Resume</c>): the server's sealed request
/// state, the input request the question answers, and the fields of its form, so the person's answers go back as the
/// elicitation's content.
/// </summary>
internal sealed record QuestionResume
{
    public string? RequestState { get; init; }

    public string InputKey { get; init; } = "";

    public QuestionField[] Fields { get; init; } = [];
}

/// <summary>One property of a question's form, as the question card was drawn from it.</summary>
internal sealed record QuestionField
{
    /// <summary>The property's key in the elicitation's content.</summary>
    public string Key { get; init; } = "";

    /// <summary>The property's title, which is the question.</summary>
    public string Title { get; init; } = "";

    /// <summary><c>single</c>, <c>multiple</c> or <c>text</c>.</summary>
    public string Kind { get; init; } = "text";

    /// <summary>The options of a choice: the value the tool reads back and the title the person read.</summary>
    public QuestionChoice[] Options { get; init; } = [];
}

internal sealed record QuestionChoice
{
    public string Value { get; init; } = "";

    public string Title { get; init; } = "";
}

/// <summary>A grant as the store keeps it.</summary>
internal sealed record GrantRecord
{
    public string Subject { get; init; } = "";

    public string RefreshToken { get; init; } = "";

    public DateTimeOffset StartedAt { get; init; }

    public DateTimeOffset UsedAt { get; init; }

    public DateTimeOffset? EndedAt { get; init; }

    public string? EndedBecause { get; init; }
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(TokenAnswer))]
[JsonSerializable(typeof(OAuthErrorBody))]
[JsonSerializable(typeof(EntitlementsRequest))]
[JsonSerializable(typeof(EntitlementsAnswer))]
[JsonSerializable(typeof(TokenClaims))]
[JsonSerializable(typeof(QuestionResume))]
[JsonSerializable(typeof(string[]))]
internal sealed partial class AssistantJsonContext : JsonSerializerContext;
