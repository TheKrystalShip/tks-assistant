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
[JsonSerializable(typeof(ProfileRegistered))]
[JsonSerializable(typeof(HarnessError))]
[JsonSerializable(typeof(TurnRequest))]
[JsonSerializable(typeof(TurnAdmittedFrame))]
[JsonSerializable(typeof(TextDeltaFrame))]
[JsonSerializable(typeof(ThinkingDeltaFrame))]
[JsonSerializable(typeof(CompactingFrame))]
[JsonSerializable(typeof(StepEndedFrame))]
[JsonSerializable(typeof(ToolCalledFrame))]
[JsonSerializable(typeof(ToolProgressFrame))]
[JsonSerializable(typeof(ToolSuccessFrame))]
[JsonSerializable(typeof(ToolFailedFrame))]
[JsonSerializable(typeof(ToolConfirmationFrame))]
[JsonSerializable(typeof(QuestionFrame))]
[JsonSerializable(typeof(ConversationStartedEvent))]
[JsonSerializable(typeof(ConversationUpdatedEvent))]
[JsonSerializable(typeof(ConversationDeletedEvent))]
[JsonSerializable(typeof(ConversationSwitchesEvent))]
[JsonSerializable(typeof(ConfirmationPendingEvent))]
[JsonSerializable(typeof(ConfirmationResolvedEvent))]
[JsonSerializable(typeof(ConfirmationOutcomePost))]
[JsonSerializable(typeof(PendingConfirmation))]
[JsonSerializable(typeof(TurnFinalFrame))]
[JsonSerializable(typeof(TurnErrorFrame))]
[JsonSerializable(typeof(HeartbeatFrame))]
[JsonSerializable(typeof(LogGapFrame))]
[JsonSerializable(typeof(ToolResultPost))]
[JsonSerializable(typeof(ToolProgressPost))]
[JsonSerializable(typeof(PendingToolCalls))]
[JsonSerializable(typeof(CompleteRequest))]
[JsonSerializable(typeof(CompleteResponse))]
[JsonSerializable(typeof(ConversationInfo))]
[JsonSerializable(typeof(ConversationList))]
[JsonSerializable(typeof(StartConversationRequest))]
[JsonSerializable(typeof(ConversationHistory))]
[JsonSerializable(typeof(FeedbackRequest))]
[JsonSerializable(typeof(CompactRequest))]
[JsonSerializable(typeof(CompactionResult))]
[JsonSerializable(typeof(MemoryEntry))]
[JsonSerializable(typeof(MemoryList))]
[JsonSerializable(typeof(MemoryWrite))]
[JsonSerializable(typeof(MemoryLimits))]
[JsonSerializable(typeof(CommandList))]
[JsonSerializable(typeof(CommandRequest))]
[JsonSerializable(typeof(CommandResult))]
[JsonSerializable(typeof(HarnessStatus))]
[JsonSerializable(typeof(AudioDeltaFrame))]
[JsonSerializable(typeof(SpeechCapabilities))]
[JsonSerializable(typeof(SpeechTranscript))]
[JsonSerializable(typeof(SpeechScanResult))]
[JsonSerializable(typeof(SpeechSayRequest))]
[JsonSerializable(typeof(string[]))]
public sealed partial class AgentContractsJsonContext : JsonSerializerContext;
