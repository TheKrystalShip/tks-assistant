using System.Text.Json.Serialization;

namespace TheKrystalShip.Agent.Contracts;

/// <summary>
/// One thing that happened to a person at an agent, on whichever of their surfaces: what every client that follows them is told
/// (<see cref="AcpExtensions.Person"/>). Its name is its <c>type</c>. It carries no more than a reader needs to know what to read again.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(TurnStartedEvent), "turn.started")]
[JsonDerivedType(typeof(TurnEndedEvent), "turn.ended")]
[JsonDerivedType(typeof(PermissionAskedEvent), "permission.asked")]
[JsonDerivedType(typeof(PermissionRepliedEvent), "permission.replied")]
[JsonDerivedType(typeof(ConversationStartedEvent), "conversation.started")]
[JsonDerivedType(typeof(ConversationUpdatedEvent), "conversation.updated")]
[JsonDerivedType(typeof(ConversationDeletedEvent), "conversation.deleted")]
[JsonDerivedType(typeof(InboxUpdatedEvent), "inbox.updated")]
[JsonDerivedType(typeof(MonitorsUpdatedEvent), "monitors.updated")]
[JsonDerivedType(typeof(ShellUpdatedEvent), "shell.updated")]
[JsonDerivedType(typeof(SubagentsUpdatedEvent), "subagents.updated")]
[JsonDerivedType(typeof(ConfirmationPendingEvent), "confirmation.pending")]
[JsonDerivedType(typeof(ConfirmationRunningEvent), "confirmation.running")]
[JsonDerivedType(typeof(ConfirmationResolvedEvent), "confirmation.resolved")]
[JsonDerivedType(typeof(ImageQueuedEvent), "image.queued")]
[JsonDerivedType(typeof(ImageProgressEvent), "image.progress")]
[JsonDerivedType(typeof(ImageReadyEvent), "image.ready")]
[JsonDerivedType(typeof(ImageFailedEvent), "image.failed")]
[JsonDerivedType(typeof(ImageKeptEvent), "image.kept")]
[JsonDerivedType(typeof(ImageDiscardedEvent), "image.discarded")]
[JsonDerivedType(typeof(NoticeDueEvent), "notice.due")]
[JsonDerivedType(typeof(VoiceOpenedEvent), "voice.opened")]
[JsonDerivedType(typeof(VoiceHeardEvent), "voice.heard")]
[JsonDerivedType(typeof(VoiceClosedEvent), "voice.closed")]
public abstract record PersonEvent;
