using System.Text.Json;
using System.Text.Json.Serialization;

using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Conversation;

/// <summary>
/// Writes an enum as its camelCase name — the spelling the stores' SQL compares against
/// (<c>'capHit'</c>, <c>'down'</c>) and the one the wire contract uses.
/// </summary>
internal sealed class CamelCaseEnumConverter<TEnum>() : JsonStringEnumConverter<TEnum>(JsonNamingPolicy.CamelCase)
    where TEnum : struct, Enum;

/// <summary>
/// Source-generated serialization for everything the stores keep as JSON: the turn record and the
/// payloads of the bookkeeping entries.
/// </summary>
/// <remarks>
/// Web defaults (camelCase, case-insensitive reads) with enums as camelCase strings, so a card stored
/// here is the same bytes the live turn stream carried. A type the generator cannot see cannot be
/// stored from a trimmed or ahead-of-time-compiled host, and no reflective fallback is left to catch
/// one: a new stored type is registered here.
/// </remarks>
[JsonSourceGenerationOptions(
    JsonSerializerDefaults.Web,
    Converters = [typeof(CamelCaseEnumConverter<TurnOutcome>), typeof(CamelCaseEnumConverter<TurnFeedbackRating>)])]
[JsonSerializable(typeof(ConversationTurnRecord))]
[JsonSerializable(typeof(TurnStep))]
[JsonSerializable(typeof(TurnResult))]
[JsonSerializable(typeof(KeyedPayload))]
[JsonSerializable(typeof(FeedbackPayload))]
[JsonSerializable(typeof(ConfirmationPayload))]
[JsonSerializable(typeof(PreferencePayload))]
[JsonSerializable(typeof(RulePayload))]
[JsonSerializable(typeof(ScheduleSpec))]
[JsonSerializable(typeof(ScheduleRun))]
[JsonSerializable(typeof(ScheduleRemovedPayload))]
[JsonSerializable(typeof(MemoryPayload))]
[JsonSerializable(typeof(PersonFactPayload))]
[JsonSerializable(typeof(BranchPayload))]
[JsonSerializable(typeof(MovedPayload))]
[JsonSerializable(typeof(SyncFeedbackPayload))]
[JsonSerializable(typeof(SyncBranchPayload))]
[JsonSerializable(typeof(AttachmentsPayload))]
internal sealed partial class StoreJsonContext : JsonSerializerContext;

/// <summary>
/// The stored shape of a feedback entry. A null <see cref="Rating"/> is a cleared verdict, which is
/// why the property is nullable rather than the record being absent.
/// </summary>
internal sealed record FeedbackPayload(long TurnId, TurnFeedbackRating? Rating, string? Note);

/// <summary>
/// The stored shape of a confirmation entry: how the change named by <see cref="Handle"/> ended. It is
/// matched to the recorded call that made it by handle when the history is read.
/// </summary>
internal sealed record ConfirmationPayload(string Handle, string Status, string? Result);

/// <summary>
/// The stored shape of a preference entry: a DELTA, so a null field is "this append said nothing about
/// that switch" rather than "unset it". Resolution takes the newest non-null value per field, which is
/// what lets the two switches be set independently without either one having to read the other first.
/// </summary>
internal sealed record PreferencePayload(bool? Think);

/// <summary>
/// The stored shape of a change to one of a conversation's own rules: the permission allowed or taken back, with the
/// title it was offered under. Resolution takes the newest entry per permission.
/// </summary>
internal sealed record RulePayload(string Permission, string Title, bool Allowed);

/// <summary>The stored shape of a schedule's removal: which schedule, and who removed it (<c>person</c> or <c>assistant</c>).</summary>
internal sealed record ScheduleRemovedPayload(string ScheduleId, string By);

/// <summary>The stored shape of a memory write. A tombstone carries an empty payload — its kind and
/// position are all that matter.</summary>
internal sealed record MemoryPayload(string Summary, string Body, string? Origin);

/// <summary>The stored shape of a profile field's write: one value or a list's entries. A clearing entry carries an empty payload.</summary>
internal sealed record PersonFactPayload(string? Value, IReadOnlyList<PersonEntryRecord>? Entries, string? Origin);

/// <summary>The stored shape of a situation's write, its days as <c>yyyy-MM-dd</c>. An ending carries an empty payload.</summary>

/// <summary>
/// The stored shape of a branch's first entry: the conversation it was made from and the last turn it
/// keeps, absent when it keeps none.
/// </summary>
internal sealed record BranchPayload(string Parent, long? ThroughRecordId);

/// <summary>The stored shape of a move: the harness the conversation now runs on.</summary>
internal sealed record MovedPayload(string Home);

/// <summary>Reads only the turn key of a step, a result or a turn's record.</summary>
internal sealed record KeyedPayload(string? TurnKey);

/// <summary>Reads only the attachments a turn's record names.</summary>
internal sealed record AttachmentsPayload(IReadOnlyList<TurnAttachment>? Attachments);

/// <summary>A feedback entry as the sync names it: the turn it judges by that turn's hash rather than its row id.</summary>
internal sealed record SyncFeedbackPayload(string Turn, TurnFeedbackRating? Rating, string? Note);

/// <summary>
/// A branch's first entry as the sync names it: the parent by its plugin id, without the person's scope, and the
/// last turn it keeps by that turn's hash.
/// </summary>
internal sealed record SyncBranchPayload(string Parent, string? Through);
