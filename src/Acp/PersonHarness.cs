using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Assistant.Front.Harness;

namespace TheKrystalShip.Acp;

/// <summary>The harness, as one person of one agent.</summary>
internal sealed class PersonHarness(HarnessClient harness, string agent, string subject, string name)
{
    private static readonly AgentContractsJsonContext Contracts = AgentContractsJsonContext.Default;
    private static readonly string TimeZone = TimeZoneInfo.Local.Id;

    /// <summary>What an answer to an ask says of where it was given.</summary>
    private const string Source = "an ACP client";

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

    // ---- settings and commands ----------------------------------------------------------------

    /// <summary>Whether the assistant thinks before it answers in a conversation.</summary>
    public async Task<bool> ThinksAsync(string conversationId, CancellationToken cancellationToken) =>
        (await ReadAsync(HttpMethod.Get, HarnessRoutes.Conversation(subject, conversationId), Contracts.ConversationHistory, cancellationToken)).Think;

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

    // ---- turns --------------------------------------------------------------------------------

    /// <summary>The turns of a conversation, oldest first.</summary>
    public async Task<IReadOnlyList<HistoryTurn>> HistoryAsync(string conversationId, CancellationToken cancellationToken) =>
        [.. (await ReadAsync(HttpMethod.Get, HarnessRoutes.Conversation(subject, conversationId), Contracts.ConversationHistory, cancellationToken))
            .Entries.Select(e => e.Turn).OfType<HistoryTurn>()];

    /// <summary>The person's turns that run or wait to, oldest first, as the events that told of their start.</summary>
    public async Task<IReadOnlyList<TurnStartedEvent>> RunningAsync(CancellationToken cancellationToken) =>
        [.. (await ReadAsync(HttpMethod.Get, HarnessRoutes.PersonTurns(subject), Contracts.RunningTurns, cancellationToken))
            .Turns.OrderBy(t => t.StartedAt)
            .Select(t => new TurnStartedEvent { TurnId = t.TurnId, ConversationId = t.ConversationId, Prompt = t.Prompt, StartedAt = t.StartedAt })];

    /// <summary>Sends a message.</summary>
    /// <returns>The turn it opened, or null when it waits in the conversation's inbox.</returns>
    public async Task<string?> SendAsync(
        string conversationId, string messageId, string text, IReadOnlyList<string> attachments, AskedQuestion? answers,
        CancellationToken cancellationToken)
    {
        var turn = new TurnRequest
        {
            MessageId = messageId,
            ConversationId = conversationId,
            Person = new TurnPerson { Subject = subject, DisplayName = name },
            Prompt = answers is null ? text : "",
            Attachments = attachments.Count == 0 ? null : attachments,
            Answers = answers is null ? null : [Answer(answers, text)],
            TimeZone = TimeZone,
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

    public Task ReplyAsync(string turnId, string requestId, string reply, CancellationToken cancellationToken) =>
        harness.ReplyPermissionAsync(
            agent, subject, turnId, requestId, new PermissionReplyPost { Reply = reply, Source = Source }, cancellationToken);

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

    // The person wrote an option, or an answer of their own.
    private static QuestionAnswer Answer(AskedQuestion asked, string text)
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
