using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Assistant.Front.Harness;

namespace TheKrystalShip.Acp;

/// <summary>What goes with a person's messages and answers, which may change while they are connected.</summary>
/// <param name="TimeZone">The zone they are in.</param>
/// <param name="Source">Where an answer to an ask says it was given.</param>
/// <param name="MayDraw">Whether they may have pictures drawn.</param>
/// <param name="MayManageKnowledge">Whether they may change what the agent knows.</param>
internal sealed record PersonTerms(string? TimeZone, string? Source, bool MayDraw = false, bool MayManageKnowledge = false);

/// <summary>The harness, as one person of one agent.</summary>
internal sealed class PersonHarness(HarnessClient harness, string agent, string subject, string name)
{
    private static readonly AgentContractsJsonContext Contracts = AgentContractsJsonContext.Default;

    /// <summary>What goes with the person's next message or answer.</summary>
    public PersonTerms Terms { get; set; } = new(TimeZoneInfo.Local.Id, "an ACP client");

    /// <summary>The person's conversations: none that is hidden, and none of a sub-agent.</summary>
    public async Task<IReadOnlyList<ConversationInfo>> ConversationsAsync(CancellationToken cancellationToken) =>
        [.. (await ReadAsync(HttpMethod.Get, HarnessRoutes.Conversations(subject), Contracts.ConversationList, cancellationToken))
            .Conversations.Where(c => !c.Hidden && c.Subagent is null)];

    public Task<ConversationInfo> StartConversationAsync(CancellationToken cancellationToken) =>
        ReadAsync(HttpMethod.Post, HarnessRoutes.Conversations(subject), Contracts.ConversationInfo, cancellationToken);

    /// <summary>Deletes a conversation. One that is not there is left so.</summary>
    public async Task DeleteConversationAsync(string conversationId, CancellationToken cancellationToken)
    {
        var reply = await harness.ForwardAsync(agent, HttpMethod.Delete, HarnessRoutes.Conversation(subject, conversationId), null, "", cancellationToken);
        if (!reply.IsSuccess && reply.Status != 404)
            throw HarnessClient.Refusal(reply.Status, reply.Body);
    }

    /// <summary>Names a conversation.</summary>
    /// <returns>False when there is none.</returns>
    public Task<bool> NameConversationAsync(string conversationId, string title, CancellationToken cancellationToken) =>
        ChangeAsync(
            HttpMethod.Patch, HarnessRoutes.Conversation(subject, conversationId), cancellationToken,
            JsonSerializer.SerializeToUtf8Bytes(new ConversationPatch { Title = title }, Contracts.ConversationPatch));

    // ---- what runs beside a turn --------------------------------------------------------------

    public async Task<IReadOnlyList<ShellCommandInfo>> CommandsOfAsync(string conversationId, CancellationToken cancellationToken) =>
        (await ReadAsync(HttpMethod.Get, HarnessRoutes.ConversationShell(subject, conversationId), Contracts.ShellCommandList, cancellationToken)).Commands;

    /// <summary>What a command printed from a point on; null when nothing of it is kept.</summary>
    public async Task<ShellOutputPart?> OutputAsync(string conversationId, string commandId, long after, CancellationToken cancellationToken)
    {
        try
        {
            return await ReadAsync(
                HttpMethod.Get, $"{HarnessRoutes.ShellCommand(subject, conversationId, commandId)}?after={after}", Contracts.ShellOutputPart, cancellationToken);
        }
        catch (HarnessException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    /// <returns>False when it does not run.</returns>
    public Task<bool> StopCommandAsync(string conversationId, string commandId, CancellationToken cancellationToken) =>
        ChangeAsync(HttpMethod.Delete, HarnessRoutes.ShellCommand(subject, conversationId, commandId), cancellationToken);

    public async Task<IReadOnlyList<MonitorInfo>> MonitorsAsync(string conversationId, CancellationToken cancellationToken) =>
        (await ReadAsync(HttpMethod.Get, HarnessRoutes.Conversation(subject, conversationId) + "/monitors", Contracts.MonitorList, cancellationToken)).Monitors;

    /// <returns>False when it does not stand.</returns>
    public Task<bool> StopMonitorAsync(string monitorId, CancellationToken cancellationToken) =>
        ChangeAsync(HttpMethod.Delete, $"/people/{Uri.EscapeDataString(subject)}/monitors/{Uri.EscapeDataString(monitorId)}", cancellationToken);

    public async Task<IReadOnlyList<SubagentInfo>> SubagentsAsync(string conversationId, CancellationToken cancellationToken) =>
        (await ReadAsync(HttpMethod.Get, HarnessRoutes.Conversation(subject, conversationId), Contracts.ConversationHistory, cancellationToken)).Subagents;

    // Answers whether what it changes is there.
    private async Task<bool> ChangeAsync(HttpMethod method, string path, CancellationToken cancellationToken, byte[]? body = null)
    {
        var reply = await harness.ForwardAsync(agent, method, path, body, body is null ? "" : "application/json", cancellationToken);
        return reply.IsSuccess || (reply.Status == 404 ? false : throw HarnessClient.Refusal(reply.Status, reply.Body));
    }

    // ---- settings and commands ----------------------------------------------------------------

    /// <summary>How the next turn of a conversation is answered; what one begins with, when there is no such conversation.</summary>
    public Task<ConversationSettings> SettingsAsync(string conversationId, CancellationToken cancellationToken) =>
        ReadAsync(HttpMethod.Get, HarnessRoutes.ConversationSettings(subject, conversationId), Contracts.ConversationSettings, cancellationToken);

    public async Task<bool> ThinkAsync(string conversationId, bool on, CancellationToken cancellationToken) =>
        (await CommandAsync("think", conversationId, on ? "on" : "off", cancellationToken)).State ?? on;

    /// <summary>What a conversation may be allowed to do without asking, and what it is.</summary>
    public async Task<IReadOnlyList<ConversationRule>> RulesAsync(string conversationId, CancellationToken cancellationToken) =>
        (await ReadAsync(HttpMethod.Get, HarnessRoutes.ConversationRules(subject, conversationId), Contracts.ConversationRuleList, cancellationToken)).Rules;

    public async Task<IReadOnlyList<ConversationRule>> AllowAsync(string conversationId, string permission, bool allowed, CancellationToken cancellationToken) =>
        (await ReadAsync(
            HttpMethod.Post, HarnessRoutes.ConversationRules(subject, conversationId), Contracts.ConversationRuleList, cancellationToken,
            JsonSerializer.SerializeToUtf8Bytes(new ConversationRulePost { Permission = permission, Allowed = allowed }, Contracts.ConversationRulePost))).Rules;

    /// <summary>The commands the harness answers to.</summary>
    public async Task<IReadOnlyList<CommandInfo>> CommandsAsync(CancellationToken cancellationToken) =>
        (await ReadAsync(HttpMethod.Get, HarnessRoutes.Commands, Contracts.CommandList, cancellationToken)).Commands;

    public Task<CommandResult> CommandAsync(string command, string conversationId, string? argument, CancellationToken cancellationToken) =>
        ReadAsync(
            HttpMethod.Post, $"{HarnessRoutes.Commands}/{command}", Contracts.CommandResult, cancellationToken,
            JsonSerializer.SerializeToUtf8Bytes(
                new CommandRequest { Subject = subject, ConversationId = conversationId, ProfileHash = "", Argument = argument }, Contracts.CommandRequest));

    // ---- files --------------------------------------------------------------------------------

    /// <summary>Gives the harness a file for the next message, which names it by the id that is answered.</summary>
    public async Task<string> UploadAsync(string file, byte[] bytes, CancellationToken cancellationToken) =>
        (await ReadAsync(
            HttpMethod.Post, $"/people/{Uri.EscapeDataString(subject)}/attachments?name={Uri.EscapeDataString(file)}", Contracts.AttachmentInfo,
            cancellationToken, bytes, "application/octet-stream")).Id;

    /// <summary>What a file of a conversation holds; null when it is no longer there.</summary>
    public async Task<byte[]?> AttachmentAsync(string conversationId, string attachmentId, CancellationToken cancellationToken)
    {
        var reply = await harness.ForwardAsync(
            agent, HttpMethod.Get, $"{HarnessRoutes.Conversation(subject, conversationId)}/attachments/{Uri.EscapeDataString(attachmentId)}", null, "", cancellationToken);
        return reply.IsSuccess ? reply.Body : null;
    }

    /// <summary>The pictures the assistant drew in a conversation that are still there, oldest first.</summary>
    public async Task<IReadOnlyList<ConversationImage>> PicturesAsync(string conversationId, CancellationToken cancellationToken) =>
        [.. (await ReadAsync(HttpMethod.Get, HarnessRoutes.ConversationImages(subject, conversationId), Contracts.ImageList, cancellationToken))
            .Images.OrderBy(i => i.CreatedAt)];

    /// <summary>One of them; null when it is gone.</summary>
    public async Task<(byte[] Bytes, string MimeType)?> PictureAsync(string conversationId, string imageId, CancellationToken cancellationToken)
    {
        var reply = await harness.ForwardAsync(agent, HttpMethod.Get, HarnessRoutes.ConversationImage(subject, conversationId, imageId), null, "", cancellationToken);
        return reply.IsSuccess ? (reply.Body, reply.ContentType ?? "image/png") : null;
    }

    // ---- turns --------------------------------------------------------------------------------

    /// <summary>The turns of a conversation and when each was, oldest first.</summary>
    public async Task<IReadOnlyList<(HistoryTurn Turn, DateTimeOffset At)>> HistoryAsync(string conversationId, CancellationToken cancellationToken) =>
        [.. (await ReadAsync(HttpMethod.Get, HarnessRoutes.Conversation(subject, conversationId), Contracts.ConversationHistory, cancellationToken))
            .Entries.Where(e => e.Turn is not null).Select(e => (e.Turn!, e.StartedAt ?? e.CreatedAt))];

    /// <summary>The person's turns that run or wait to, oldest first, as the events that told of their start.</summary>
    public async Task<IReadOnlyList<TurnStartedEvent>> RunningAsync(CancellationToken cancellationToken) =>
        [.. (await ReadAsync(HttpMethod.Get, HarnessRoutes.PersonTurns(subject), Contracts.RunningTurns, cancellationToken))
            .Turns.OrderBy(t => t.StartedAt)
            .Select(t => new TurnStartedEvent { TurnId = t.TurnId, ConversationId = t.ConversationId, Prompt = t.Prompt, StartedAt = t.StartedAt })];

    /// <summary>Sends a message.</summary>
    /// <returns>The turn it opened, or null when it waits in the conversation's inbox.</returns>
    public async Task<string?> SendAsync(
        string conversationId, string messageId, string text, IReadOnlyList<string> attachments, IReadOnlyList<QuestionAnswer>? answers,
        CancellationToken cancellationToken)
    {
        return await SendAsync(
            new TurnRequest
            {
                MessageId = messageId,
                ConversationId = conversationId,
                Prompt = answers is null ? text : "",
                Attachments = attachments.Count == 0 ? null : attachments,
                Answers = answers,
            },
            cancellationToken);
    }

    /// <summary>Sends a message as it is asked for, as the person and with what they may do.</summary>
    /// <returns>The turn it opened, or null when it waits in the conversation's inbox.</returns>
    public async Task<string?> SendAsync(TurnRequest request, CancellationToken cancellationToken)
    {
        var turn = request with
        {
            Person = new TurnPerson { Subject = subject, DisplayName = name },
            TimeZone = Terms.TimeZone,
            MayDraw = Terms.MayDraw,
            MayManageKnowledge = Terms.MayManageKnowledge,
        };
        await using var stream = await harness.OpenTurnAsync(agent, turn, cancellationToken);
        await foreach (var frame in stream.ReadAsync(cancellationToken))
            if (frame is TurnAdmittedFrame admitted)
                return admitted.TurnId;
            else if (frame is InputHeldFrame)
                return null;

        throw new HarnessException(0, HarnessException.Unreachable, "the harness did not take the message");
    }

    /// <summary>Takes a waiting message out of its conversation's inbox. The person's events say whether it was still there.</summary>
    public async Task WithdrawAsync(string conversationId, string messageId, CancellationToken cancellationToken)
    {
        var inbox = await ReadAsync(HttpMethod.Get, HarnessRoutes.Inbox(subject, conversationId), Contracts.ConversationInbox, cancellationToken);
        if (inbox.Inputs.FirstOrDefault(i => i.MessageId == messageId) is { } input)
            await harness.ForwardAsync(
                agent, HttpMethod.Delete, HarnessRoutes.InboxInput(subject, conversationId, input.InputId), null, "", cancellationToken);
    }

    /// <summary>Stops a turn. One that has ended is left as it is.</summary>
    public async Task CancelTurnAsync(string turnId, CancellationToken cancellationToken)
    {
        try
        {
            await harness.CancelTurnAsync(agent, subject, turnId, cancellationToken);
        }
        catch (HarnessException ex) when (ex.Error == HarnessErrors.TurnUnknown)
        {
        }
    }

    public Task ReplyAsync(string turnId, string requestId, string reply, CancellationToken cancellationToken, string? words = null) =>
        harness.ReplyPermissionAsync(
            agent, subject, turnId, requestId, new PermissionReplyPost { Reply = reply, Message = words, Source = Terms.Source }, cancellationToken);

    /// <summary>The frames of a turn from its first to its last, whatever happens to the connection.</summary>
    /// <remarks>They end without a terminal frame when the harness holds the turn no longer.</remarks>
    public async IAsyncEnumerable<HarnessFrame> FollowTurnAsync(string turnId, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var frame in FollowAsync((after, ct) => harness.FollowTurnAsync(agent, subject, turnId, after, ct), null, cancellationToken))
        {
            yield return frame;
            if (frame is TurnFinalFrame or TurnErrorFrame)
                yield break;
        }
    }

    /// <summary>The person's events, for as long as the program runs. <paramref name="connected"/> is told of each connection.</summary>
    public IAsyncEnumerable<HarnessFrame> FollowPersonAsync(Action connected, CancellationToken cancellationToken) =>
        FollowAsync((after, ct) => harness.FollowPersonAsync(agent, subject, after, watch: false, ct), connected, cancellationToken);

    private static async IAsyncEnumerable<HarnessFrame> FollowAsync(
        Func<long, CancellationToken, Task<HarnessFrameStream>> open, Action? connected, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        long after = 0;
        var wait = TimeSpan.FromMilliseconds(250);
        while (true)
        {
            HarnessFrameStream? stream = null;
            try
            {
                stream = await open(after, cancellationToken);
                wait = TimeSpan.FromMilliseconds(250);
                connected?.Invoke();
            }
            catch (HarnessException ex) when (ex.Status == 404 && connected is null)
            {
                yield break;
            }
            catch (HarnessException ex)
            {
                Log.Write($"The harness is not followed: {ex.Message}");
            }

            if (stream is not null)
                await using (stream)
                await using (var frames = stream.ReadAsync(cancellationToken).GetAsyncEnumerator(cancellationToken))
                    while (await NextAsync(frames))
                    {
                        after = Math.Max(after, frames.Current.Seq);
                        yield return frames.Current;
                    }

            await Task.Delay(wait, cancellationToken);
            wait = TimeSpan.FromSeconds(Math.Min(30, wait.TotalSeconds * 2));
        }
    }

    // A connection that breaks ends the frames, and the next one goes on after the last of them.
    private static async Task<bool> NextAsync(IAsyncEnumerator<HarnessFrame> frames)
    {
        try
        {
            return await frames.MoveNextAsync();
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException)
        {
            return false;
        }
    }

    /// <summary>A message as the answer to a question: one of its options, or words of the person's own.</summary>
    public static QuestionAnswer Answer(AskedQuestion asked, string text)
    {
        var option = asked.Options.FirstOrDefault(o => string.Equals(o.Label, text.Trim(), StringComparison.OrdinalIgnoreCase));
        return new QuestionAnswer
        {
            Question = asked.Question,
            Header = asked.Header,
            Labels = option is null ? [] : [option.Label],
            Text = option is null ? text : null,
        };
    }

    private async Task<T> ReadAsync<T>(HttpMethod method, string path, JsonTypeInfo<T> type, CancellationToken cancellationToken,
        byte[]? body = null, string contentType = "application/json")
    {
        var reply = await harness.ForwardAsync(agent, method, path, body, contentType, cancellationToken);
        if (!reply.IsSuccess)
            throw HarnessClient.Refusal(reply.Status, reply.Body);
        try
        {
            if (JsonSerializer.Deserialize(reply.Body, type) is { } read)
                return read;
        }
        catch (JsonException)
        {
        }

        throw new HarnessException(reply.Status, "bad-response", "The assistant gave an answer that cannot be read.");
    }
}
