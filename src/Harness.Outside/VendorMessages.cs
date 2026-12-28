using System.Text.Json;
using System.Text.Json.Serialization;

using TheKrystalShip.Hosting;

namespace TheKrystalShip.Harness.Outside;

// The few messages of the Agent Client Protocol that are read of a vendor, each with the fields that are read of it. A kind of
// update that is not here is passed over: a vendor may tell more than this, and the protocol grows.

internal sealed record AnswerOf<T>(T? Result, VendorError? Error);

/// <param name="Code">The protocol's own code, by which a vendor is understood (<see cref="Vendors.IVendor.Read"/>).</param>
internal sealed record VendorError(int Code, string? Message);

internal sealed record AuthStatus(string? State, IReadOnlyList<AuthAccount>? Accounts = null);

internal sealed record AuthAccount(string? Label, string? Email, bool Active);

/// <summary>A session, with what it lets be set and what holds in it.</summary>
internal sealed record SessionOpened(string? SessionId, IReadOnlyList<SessionOption>? ConfigOptions = null);

/// <param name="Type"><c>select</c> or <c>boolean</c>. One of another type is left out.</param>
/// <param name="CurrentValue">The id of what is chosen, or a truth value.</param>
internal sealed record SessionOption(string? ConfigId, string? Type, string? Category, string? Name, [property: JsonConverter(typeof(OptionValue))] string? CurrentValue, IReadOnlyList<ChoiceValue>? Options);

internal sealed record ChoiceValue(string? Value, string? Name);

/// <summary>A setting a session is opened with.</summary>
internal sealed record OptionSet(string ConfigId, string Type, [property: JsonConverter(typeof(OptionValue))] string Value)
{
    public static OptionSet Of(string id, string value) => new(id, value is "true" or "false" ? "boolean" : "id", value);
}

/// <summary>The protocol writes a switch's value as a truth value and a choice's as a text; here both are a text.</summary>
internal sealed class OptionValue : JsonConverter<string>
{
    public override string? Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.String: return reader.GetString();
            case JsonTokenType.True: return "true";
            case JsonTokenType.False: return "false";
            default:
                reader.Skip();
                return null;
        }
    }

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
    {
        if (value is "true" or "false")
            writer.WriteBooleanValue(value == "true");
        else
            writer.WriteStringValue(value);
    }
}

/// <summary>What the account may use, the plan itself first.</summary>
internal sealed record QuotaStatus(IReadOnlyList<QuotaPool>? Pools);

internal sealed record QuotaPool(IReadOnlyList<QuotaMeter>? Meters);

/// <param name="Status"><c>exceeded</c> once nothing is left.</param>
internal sealed record QuotaMeter(double? UsedPercent, string? Window, DateTimeOffset? ResetsAt, string? Status);

internal sealed record AnyResult;

internal sealed record UpdateHead(string? SessionId, UpdateKind? Update);

internal sealed record UpdateKind(string? SessionUpdate);

internal sealed record UpdateOf<T>(T Update);

/// <summary>A piece of what it writes, or of what it thinks.</summary>
internal sealed record ChunkUpdate(string? MessageId, TextPart? Content);

/// <summary>A message of its as a whole, which stands in place of the pieces.</summary>
internal sealed record WholeUpdate(string? MessageId, IReadOnlyList<TextPart>? Content);

internal sealed record TextPart(string? Type, string? Text);

internal sealed record CallUpdate(string? ToolCallId, string? Status, string? Title);

internal sealed record RestUpdate(string? State, string? StopReason, VendorError? Error);

internal sealed record WindowUpdate(int Used, int Size);

internal sealed record PermissionWanted(IReadOnlyList<PermissionChoice>? Options);

internal sealed record PermissionChoice(string OptionId, string? Kind);

internal sealed record PermissionGiven(PermissionOutcome Outcome);

internal sealed record PermissionOutcome(string Outcome, string? OptionId = null);

internal sealed record PromptSent(string SessionId, IReadOnlyList<PromptPart> Prompt);

/// <summary>A part of a message to it: words, or a picture.</summary>
internal sealed record PromptPart(string Type, string? Text = null, string? MimeType = null, string? Data = null);

internal sealed record OfSession(string SessionId);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(AnswerOf<AuthStatus>))]
[JsonSerializable(typeof(AnswerOf<SessionOpened>))]
[JsonSerializable(typeof(AnswerOf<AnyResult>))]
[JsonSerializable(typeof(AnswerOf<QuotaStatus>))]
[JsonSerializable(typeof(AcpCall<UpdateHead>))]
[JsonSerializable(typeof(AcpCall<UpdateOf<ChunkUpdate>>))]
[JsonSerializable(typeof(AcpCall<UpdateOf<WholeUpdate>>))]
[JsonSerializable(typeof(AcpCall<UpdateOf<CallUpdate>>))]
[JsonSerializable(typeof(AcpCall<UpdateOf<RestUpdate>>))]
[JsonSerializable(typeof(AcpCall<UpdateOf<WindowUpdate>>))]
[JsonSerializable(typeof(AcpCall<PermissionWanted>))]
[JsonSerializable(typeof(AcpAnswer<PermissionGiven>))]
[JsonSerializable(typeof(AcpAnswer<AcpNothing>))]
[JsonSerializable(typeof(AcpCall<PromptSent>))]
[JsonSerializable(typeof(AcpCall<OfSession>))]
[JsonSerializable(typeof(AcpCall<AcpNothing>))]
internal sealed partial class VendorJson : JsonSerializerContext;
