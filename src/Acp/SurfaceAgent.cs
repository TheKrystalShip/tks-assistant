using System.Collections.Concurrent;
using System.Reflection;
using System.Threading.Channels;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Assistant.Front.Harness;

namespace TheKrystalShip.Acp;

/// <summary>
/// The harness as an agent of the protocol for a surface of ours, which reads a conversation's history, its lists and its pages from the
/// front's routes. What crosses this connection is what happens in a conversation: messages, turns, asks, and stopping them. A session is a
/// conversation by the harness's own id, a sub-agent's included, and needs no beginning: its first message begins it.
/// </summary>
/// <param name="harness">The harness, as the person.</param>
/// <param name="client">The surface.</param>
/// <param name="agent">The product's agent.</param>
/// <param name="refusal">A refusal of the harness's as the surface is told it.</param>
/// <param name="stopping">The end of the connection.</param>
internal sealed class SurfaceAgent(
    PersonHarness harness, Connection client, string agent, Func<HarnessException, RpcError> refusal, CancellationToken stopping) : IAgent
{
    private const string KeptFile = "tks-file:";

    private static readonly AcpJsonContext Json = AcpJsonContext.Default;
    private static readonly AssemblyName Program = typeof(SurfaceAgent).Assembly.GetName();

    private readonly ConcurrentDictionary<string, Conversation> _open = new();
    private bool _initialized;

    /// <summary>A conversation the surface follows: its turns, one after another in the order they began.</summary>
    private sealed class Conversation(DateTimeOffset openedAt)
    {
        private readonly HashSet<string> _seen = [];
        private readonly Channel<string> _turns = Channel.CreateUnbounded<string>();

        /// <summary>A turn begun before was found running, or had ended.</summary>
        public DateTimeOffset OpenedAt => openedAt;

        public ChannelReader<string> Turns => _turns.Reader;
        public string? Current { get; set; }

        public void Show(string turnId)
        {
            lock (_seen)
                if (_seen.Add(turnId))
                    _turns.Writer.TryWrite(turnId);
        }
    }

    /// <summary>Shows the turns that begin in the open conversations, until the connection ends.</summary>
    public async Task FollowAsync()
    {
        await foreach (var frame in harness.FollowPersonAsync(() => _ = FindRunningAsync(), stopping))
            if (frame is TurnStartedEvent started && _open.TryGetValue(started.ConversationId, out var conversation) && started.StartedAt >= conversation.OpenedAt)
                conversation.Show(started.TurnId);
    }

    // Events may be missed while the harness is not followed: the turns that run are asked for.
    private async Task FindRunningAsync()
    {
        if (_open.IsEmpty)
            return;
        try
        {
            foreach (var turn in await harness.RunningAsync(stopping))
                if (_open.TryGetValue(turn.ConversationId, out var conversation))
                    conversation.Show(turn.TurnId);
        }
        catch (Exception ex) when (ex is HarnessException or OperationCanceledException)
        {
        }
    }

    private Conversation Open(string id)
    {
        var made = new Conversation(DateTimeOffset.UtcNow);
        var conversation = _open.GetOrAdd(id, made);
        if (conversation == made)
            _ = ShowAsync(id, made);
        return conversation;
    }

    private async Task ShowAsync(string id, Conversation conversation)
    {
        try
        {
            await foreach (var turnId in conversation.Turns.ReadAllAsync(stopping))
            {
                conversation.Current = turnId;
                await new SurfaceTurn(harness, client, id, turnId, stopping).ShowAsync();
                conversation.Current = null;
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public void Take(Envelope message, byte[] line)
    {
        try
        {
            if (message.Id.Kind == RequestIdKind.Null)
                throw new RpcException(ErrorCodes.InvalidRequest, "A request id is a string or an integer.");
            if (message.Method != "initialize" && !_initialized)
                throw new RpcException(ErrorCodes.InvalidRequest, "The connection is not initialized.");

            switch (message.Method)
            {
                case "initialize": Initialize(message.Id, line); break;
                case "session/resume": Run(message.Id, ResumeAsync(message.Id, Connection.Params(line, Json.IncomingSessionParams))); break;
                case "session/options": Run(message.Id, TellSettingsAsync(message.Id, Connection.Params(line, Json.IncomingSessionParams).SessionId)); break;
                case "session/set_config_option": Run(message.Id, SetAsync(message.Id, Connection.Params(line, Json.IncomingSetConfigParams))); break;
                case "session/prompt": Run(message.Id, SendAsync(message.Id, Connection.Params(line, Json.IncomingPromptParams))); break;
                case "session/cancel": Run(message.Id, StopAsync(Connection.Params(line, Json.IncomingSessionParams))); break;
                case var other when message.Id.Kind != RequestIdKind.Absent:
                    throw new RpcException(ErrorCodes.MethodNotFound, $"There is no method {other}.");
            }
        }
        catch (RpcException ex)
        {
            if (message.Id.Kind != RequestIdKind.Absent)
                client.Fail(message.Id, ex.Error);
        }
    }

    private void Initialize(RequestId id, byte[] line)
    {
        if (Connection.Params(line, Json.IncomingVersionParams).ProtocolVersion is not >= AcpAgent.Version)
            throw new RpcException(ErrorCodes.UnsupportedVersion, "Unsupported protocol version", new ErrorData(Supported: [AcpAgent.Version]));
        _initialized = true;
        client.Answer(
            id,
            new InitializeResult(
                AcpAgent.Version, new Implementation(Program.Name!, agent, Program.Version!.ToString(3)),
                new AgentCapabilities(new SessionCapabilities(new PromptCapabilities(null, null), Options: new Empty()))),
            Json.AnswerInitializeResult);
    }

    // The turn that the surface names is shown though it has ended: the harness keeps what it told for a while.
    private async Task ResumeAsync(RequestId id, SessionParams resumed)
    {
        var conversation = Open(Named(resumed.SessionId));
        if (resumed.Meta?.TurnId is { } named)
            conversation.Show(named);
        foreach (var turn in (await harness.RunningAsync(stopping)).Where(t => t.ConversationId == resumed.SessionId))
            conversation.Show(turn.TurnId);
        client.Answer(id, new ConfigResult(await SettingsAsync(resumed.SessionId!)), Json.AnswerConfigResult);
    }

    // ---- settings -----------------------------------------------------------------------------

    // What a conversation may do without asking is no setting here: a surface has the front's routes for it.
    private async Task<IReadOnlyList<ConfigOption>> SettingsAsync(string conversationId)
    {
        var settings = await harness.SettingsAsync(conversationId, stopping);
        return [Settings.Thinking("Thinking", settings.Think), Settings.ModelOf(settings.Model)];
    }

    // Asked for no conversation, they are those one begins with.
    private async Task TellSettingsAsync(RequestId id, string? conversationId) =>
        client.Answer(id, new OptionsResult(await SettingsAsync(conversationId ?? Guid.NewGuid().ToString("N"))), Json.AnswerOptionsResult);

    // The person's events tell every surface of a change, this one included.
    private async Task SetAsync(RequestId id, SetConfigParams set)
    {
        var conversationId = Named(set.SessionId);
        if (set is { ConfigId: Settings.Think, Value.On: { } on })
            await harness.ThinkAsync(conversationId, on, stopping);
        // The model in use is the one there is: choosing it changes nothing.
        else if (set.ConfigId != Settings.Model || set.Value?.Choice is not { } model || model != (await harness.SettingsAsync(conversationId, stopping)).Model.Id)
            throw Settings.Refused(set);
        client.Answer(id, new ConfigResult(await SettingsAsync(conversationId)), Json.AnswerConfigResult);
    }

    // ---- messages -----------------------------------------------------------------------------

    private async Task SendAsync(RequestId id, PromptParams prompt)
    {
        var conversation = Open(Named(prompt.SessionId));
        var (texts, files) = (new List<string>(), new List<string>());
        foreach (var block in prompt.Prompt ?? [])
            switch (block)
            {
                case TextBlock { Text: { } text }: texts.Add(text); break;
                case LinkBlock { Uri: { } uri } when uri.StartsWith(KeptFile, StringComparison.Ordinal): files.Add(Uri.UnescapeDataString(uri[KeptFile.Length..])); break;
                default: throw RpcException.InvalidParams("A message holds words, and links to files the assistant keeps.");
            }

        var (words, terms) = (string.Join("\n\n", texts), prompt.Meta?.Message ?? new MessageFacts());
        var bare = terms.Resume == true || terms.Continue == true;
        var empty = string.IsNullOrWhiteSpace(words) && files.Count == 0 && terms.Answers is not { Count: > 0 };
        if (bare != empty || (bare && (terms.Delivery is not null || terms.RewindThrough is not null)) || terms is { Resume: true, Continue: true })
            throw RpcException.InvalidParams(bare ? "A turn that goes on carries nothing of its own." : "The message is empty.");
        if (terms.Delivery is { } delivery && !InputDeliveries.IsKnown(delivery))
            throw RpcException.InvalidParams("delivery is steer or queue.");

        var messageId = prompt.IdempotencyKey is { Length: > 0 and <= 255 } key ? key : Guid.NewGuid().ToString("N");
        var turnId = await harness.SendAsync(
            new TurnRequest
            {
                MessageId = messageId,
                ConversationId = prompt.SessionId!,
                Prompt = words,
                Attachments = files.Count == 0 ? null : files,
                Resume = terms.Resume == true,
                Continue = terms.Continue == true,
                Answers = terms.Answers,
                Delivery = terms.Delivery,
                RewindThrough = terms.RewindThrough,
                Speak = terms.Speak == true,
                SpeechFormat = SpeechFormats.IsKnown(terms.SpeechFormat) ? terms.SpeechFormat! : SpeechFormats.Wav,
                Switches = new TurnSwitches { VoiceStyle = terms.Style == "voice" ? true : null },
            },
            stopping);
        if (turnId is not null)
            conversation.Show(turnId);
        client.Answer(
            id, new PromptResult(messageId, turnId is null ? new Meta { Held = true } : new Meta { TurnId = turnId }), Json.AnswerPromptResult);
    }

    // One turn alone, as Stop is on a site. What waits in the inbox has its turn after it.
    private async Task StopAsync(SessionParams stopped)
    {
        var turnId = stopped.Meta?.TurnId ?? (_open.TryGetValue(stopped.SessionId ?? "", out var conversation) ? conversation.Current : null);
        if (turnId is not null)
            await harness.CancelTurnAsync(turnId, stopping);
    }

    private static string Named(string? sessionId) => sessionId is { Length: > 0 } ? sessionId : throw RpcException.InvalidParams("sessionId names a conversation.");

    private async void Run(RequestId id, Task work)
    {
        RpcError error;
        try
        {
            await work;
            return;
        }
        catch (RpcException ex)
        {
            error = ex.Error;
        }
        catch (HarnessException ex)
        {
            error = refusal(ex);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (id.Kind != RequestIdKind.Absent)
            client.Fail(id, error);
    }
}
