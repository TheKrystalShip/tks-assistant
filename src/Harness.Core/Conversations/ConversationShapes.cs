using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Turns;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Conversations;

/// <summary>
/// The contract's form of what the conversation store records: a conversation, its history, a recorded
/// change and a recorded ask. Every transport answers with these.
/// </summary>
internal static class ConversationShapes
{
    /// <summary>What a hook answered, as a surface reads it.</summary>
    internal static HistoryHook HookOf(HookRun run) => new()
    {
        Hook = run.Hook, Title = run.Title, Point = run.Point, Answer = run.Answer, Tool = run.Tool, CallId = run.CallId, After = run.After, At = run.At,
    };

    internal static CompactionResult ResultOf(CompactionOutcome outcome) => new()
    {
        Compacted = outcome.Compacted,
        MessagesCompacted = outcome.MessagesCompacted,
        Summary = outcome.Summary,
    };

    internal static ConversationInfo InfoOf(ConversationSummary row, string subject, bool thinkDefault) => new()
    {
        Id = ConversationKeys.IdOf(subject, row.ConversationId),
        Title = row.Title,
        CreatedAt = row.CreatedAt,
        LastActivityAt = row.LastActivityAt,
        TurnCount = row.TurnCount,
        Think = row.Preferences.Think ?? thinkDefault,
        BranchedFrom = row.BranchedFrom is { } origin ? OriginOf(origin, subject) : null,
        Hidden = row.Deleted,
    };

    // The parent of a branch as the wire gives it. A deleted parent is named by nothing: its id and title are
    // empty, so a surface cannot link to it, and Deleted says why.
    internal static Agent.Contracts.BranchOrigin OriginOf(Llm.Models.BranchSource origin, string subject) => new()
    {
        ConversationId = origin.ParentDeleted ? "" : ConversationKeys.IdOf(subject, origin.ParentConversationId),
        Title = origin.ParentDeleted ? "" : origin.ParentTitle,
        Deleted = origin.ParentDeleted,
        ThroughRecordId = origin.ThroughRecordId,
    };

    /// <param name="past">Answers the past turns a turn was recorded with as their conversations stand now; null shows none.</param>
    internal static HistoryEntry EntryOf(
        ConversationEntry entry, DateTimeOffset now, string subject, Func<IReadOnlyList<PastTurnRecord>?, IReadOnlyList<PastTurn>>? past = null) =>
        entry.Kind == ConversationEntryKind.Checkpoint
            ? new HistoryEntry
            {
                Kind = "checkpoint",
                CreatedAt = entry.CreatedAt,
                CheckpointSummary = entry.CheckpointSummary,
                ConversationId = entry.HomeConversationId is { } cp ? ConversationKeys.IdOf(subject, cp) : null,
            }
            : new HistoryEntry
            {
                Kind = "turn",
                ConversationId = entry.HomeConversationId is { } home ? ConversationKeys.IdOf(subject, home) : null,
                CreatedAt = entry.CreatedAt,
                StartedAt = entry.Turn!.StartedAt,
                // A turn that has not ended has no record to rate or branch from.
                RecordId = entry.Turn.Outcome == TurnOutcome.Unfinished ? 0 : entry.Id,
                Turn = TurnOf(entry.Turn, now) with { PastFound = past?.Invoke(entry.Turn.PastFound) ?? [], Past = past?.Invoke(entry.Turn.Past) ?? [] },
                Edited = entry.Edited ? true : null,
                Feedback = entry.Feedback is { } f
                    ? new HistoryFeedback { Rating = f.Rating.ToString().ToLowerInvariant(), Note = f.Note, At = f.At }
                    : null,
            };

    private static HistoryTurn TurnOf(ConversationTurnRecord turn, DateTimeOffset now) => new()
    {
        Prompt = turn.UserPrompt,
        Attachments = turn.Attachments is { } attached ? [.. attached.Select(AttachmentInfoOf)] : [],
        Final = turn.Final,
        Think = turn.Think,
        Thinking = turn.Thinking,
        Tools =
        [
            .. turn.Tools.Select(call => new HistoryTool
            {
                Hook = turn.Hooks?.FirstOrDefault(h => h.CallId is not null && h.CallId == call.CallId && h.Answer is (HookAnswers.Held or HookAnswers.Refused)) is { } stopped
                    ? HookOf(stopped) : null,
                Tool = call.Name.Name,
                CallId = call.CallId,
                Arguments = call.Arguments,
                Title = call.Title,
                Class = call.Kind,
                Summary = call.Summary,
                Outcome = call.Outcome,
                Card = call.Card,
                IsError = call.IsError,
                Refused = call.Refused,
                DurationMs = call.DurationMs,
                Confirmation = ConfirmationOf(call.Pending),
                Permission = PermissionOf(call.Permission),
                Questions = call.Question is { Asks: true, Questions: { } asked }
                    ? [.. asked.Select(q => new AskedQuestion
                    {
                        Question = q.Question,
                        Header = q.Header,
                        Options = [.. q.Options.Select(o => new QuestionOption { Label = o.Label, Description = o.Description })],
                        Multiple = q.Multiple,
                        Custom = q.Custom,
                    })]
                    : null,
            }),
        ],
        Memories = turn.Memories is { } memories ? [.. memories.Select(MemoryUseOf)] : [],
        Usage = TurnManager.UsageOf(turn.Usage),
        Steers = turn.Steers is { } steered
            ? [.. steered.Select(s => new HistorySteer { Text = s.Text, MessageId = s.MessageId, At = s.At, After = s.After, ReplyAt = s.ReplyAt })]
            : [],
        Gates = turn.Gates is { } gates
            ? [.. gates.Select(g => new HistoryGate { Gate = g.Gate, Open = g.Open, After = g.After, At = g.At })]
            : [],
        Hooks = turn.Hooks is { } hooks
            ? [.. hooks.Select(HookOf)]
            : [],
        Resumes = turn.Resumes is { } resumes
            ? [.. resumes.Select(r => new HistoryResume { After = r.After, At = r.At })]
            : [],
        Unattended = turn.Unattended,
        Silent = turn.Unattended == true && SilentReply.Is(turn.Final) ? true : null,
        Source = turn.Source is { } source ? SourceShapes.Of(source, turn.UserPrompt) : null,
        Outcome = turn.Outcome switch
        {
            TurnOutcome.CapHit => "capHit",
            var other => other.ToString().ToLowerInvariant(),
        },
        Continues = turn.Continues,
        MessageId = turn.MessageId,
    };

    /// <summary>The wire form of a saved entry put beside a message.</summary>
    internal static MemoryUse MemoryUseOf(Llm.Models.MemoryUseRecord use) =>
        new() { Key = use.Key, Summary = use.Summary, Match = use.Match, Knowledge = use.Knowledge ? true : null };

    /// <summary>The wire form of a recorded change, with how it ended when it has.</summary>
    internal static Agent.Contracts.PendingConfirmation? ConfirmationOf(
        Llm.Models.PendingConfirmation? pending, bool includePayload = false) =>
        pending is null
            ? null
            : new Agent.Contracts.PendingConfirmation
            {
                Handle = pending.Handle,
                Kind = pending.Kind,
                Edits = pending.Edits is { Count: > 0 } edits
                    ? [.. edits.Select(e => new Agent.Contracts.ChangeEdit { Path = e.Path, Before = e.Before, After = e.After, StartLine = e.StartLine })]
                    : null,
                Verb = pending.Verb,
                Subject = pending.Subject,
                Target = pending.Target,
                Summary = pending.Summary,
                ExpiresAt = pending.ExpiresAt,
                Payload = includePayload ? pending.Payload : null,
                Resolution = pending.Resolution is { } r
                    ? new Agent.Contracts.ConfirmationResolution { Status = r.Status, Result = r.Result, At = r.At }
                    : null,
            };

    /// <summary>The wire form of what a recorded call asked the person and how they answered.</summary>
    internal static PermissionOutcome? PermissionOf(Llm.Models.ToolPermission? asked) =>
        asked is null
            ? null
            : new PermissionOutcome
            {
                Request = new PermissionRequest
                {
                    RequestId = asked.RequestId,
                    Permission = asked.Permission,
                    Patterns = asked.Patterns,
                    Title = asked.Title,
                    Summary = asked.Summary,
                    Edits = asked.Edits is { Count: > 0 } edits
                        ? [.. edits.Select(e => new Agent.Contracts.ChangeEdit { Path = e.Path, Before = e.Before, After = e.After, StartLine = e.StartLine })]
                        : null,
                },
                Reply = asked.Reply,
                Message = asked.Message,
                Source = asked.Source,
                RepliedAt = asked.RepliedAt,
            };

    internal static AttachmentInfo AttachmentInfoOf(TurnAttachment attachment) => new()
    {
        Id = attachment.Id,
        Kind = attachment.Kind,
        Name = attachment.Name,
        MimeType = attachment.MimeType,
        Size = attachment.Size,
    };

    /// <summary>A memory line's source as the wire tells it; null when the line names none.</summary>
    internal static MemorySourceInfo? SourceOf(MemorySource? source) => source is null
        ? null
        : new MemorySourceInfo
        {
            Kind = source.Kind,
            At = source.At,
            RecordId = source.RecordId,
            MessageId = source.MessageId,
            Title = source.Title,
        };

    internal static ReviewedLine LineOf(ReviewedMemory line) => new() { Key = line.Key, Text = line.Text, From = SourceOf(line.Source) };
}
