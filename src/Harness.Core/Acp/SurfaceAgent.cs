using System.Collections.Concurrent;
using System.Reflection;
using System.Threading.Channels;

using Microsoft.Extensions.Logging;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Hosting;

namespace TheKrystalShip.Harness.Acp;

/// <summary>
/// The harness as an agent of the protocol for a surface of ours, which reads a conversation's history, its lists and its pages from the
/// harness's other routes. What crosses this connection is what happens in a conversation: messages, turns, asks, and stopping them. A session is a
/// conversation by the harness's own id, a sub-agent's included, and needs no beginning: its first message begins it.
/// </summary>
/// <param name="harness">The harness, as the person.</param>
/// <param name="client">The surface.</param>
/// <param name="agent">The product's agent.</param>
/// <param name="host">The program or library the harness runs in, which the surface is told of.</param>
internal sealed class SurfaceAgent(IPersonHarness harness, Connection client, string agent, AssemblyName host) : Agent(harness, client)
{
    private const string KeptFile = "tks-file:";

    private readonly ConcurrentDictionary<string, Conversation> _open = new();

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
    public override async Task FollowAsync()
    {
        await foreach (var frame in Person.FollowPersonAsync(Stopping))
            if (frame is TurnStartedEvent started && _open.TryGetValue(started.ConversationId, out var conversation) && started.StartedAt >= conversation.OpenedAt)
                conversation.Show(started.TurnId);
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
            await foreach (var turnId in conversation.Turns.ReadAllAsync(Stopping))
            {
                conversation.Current = turnId;
                await new SurfaceTurn(Person, Client, id, turnId, Stopping).ShowAsync();
                conversation.Current = null;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Client.Logger.LogError(ex, "A turn could not be shown; its surface begins anew");
            Client.End();
        }
    }

    protected override void Asked(RequestId id, string method, byte[] line)
    {
        switch (method)
        {
            case "session/resume":
                var resumed = Connection.Params(line, Json.IncomingSessionParams);
                Run(id, () => ResumeAsync(id, resumed));
                break;
            // Asked for no conversation, they are those one begins with.
            case "session/options":
                var of = Connection.Params(line, Json.IncomingSessionParams).SessionId ?? Guid.NewGuid().ToString("N");
                Run(id, async () => Client.Answer(id, new OptionsResult(await SettingsOf(of).ReadAsync(Stopping)), Json.AnswerOptionsResult));
                break;
            case "session/set_config_option":
                var set = Connection.Params(line, Json.IncomingSetConfigParams);
                Run(id, () => SetAsync(id, set));
                break;
            case "session/set_title":
                var named = Connection.Params(line, Json.IncomingTitleParams);
                Run(id, () => NameAsync(id, named));
                break;
            case "session/delete":
                var deleted = Named(Connection.Params(line, Json.IncomingSessionParams).SessionId);
                Run(id, async () =>
                {
                    if (await Person.ConversationAsync(deleted, Stopping) is null)
                        throw Unknown(deleted);
                    await DeleteAsync(id, deleted);
                });
                break;
            case "terminal/cancel":
                var terminal = Connection.Params(line, Json.IncomingCancelItemParams);
                Run(id, () => StopCommandAsync(id, Named(terminal.SessionId), terminal.TerminalId ?? ""));
                break;
            case "session/prompt":
                var prompt = Connection.Params(line, Json.IncomingPromptParams);
                Run(id, () => SendAsync(id, prompt));
                break;
            default:
                throw new RpcException(ErrorCodes.MethodNotFound, $"There is no method {method}.");
        }
    }

    protected override void Notified(string method, byte[] line)
    {
        if (method != "session/cancel")
            return;
        var stopped = Connection.Params(line, Json.IncomingSessionParams);
        Run(default, () => StopAsync(stopped));
    }

    protected override void Initialize(RequestId id, byte[] line)
    {
        if (Connection.Params(line, Json.IncomingVersionParams).ProtocolVersion is not >= Version)
            throw new RpcException(ErrorCodes.UnsupportedVersion, "Unsupported protocol version", new ErrorData(Supported: [Version]));
        Initialized = true;
        Client.Answer(
            id,
            new InitializeResult(
                Version, new Implementation(host.Name, agent, host.Version?.ToString(3)),
                new AgentCapabilities(new SessionCapabilities(new PromptCapabilities(null, null), Options: new Empty()))),
            Json.AnswerInitializeResult);
    }

    // The turn that the surface names is shown though it has ended: the harness keeps what it told for a while.
    private async Task ResumeAsync(RequestId id, SessionParams resumed)
    {
        var conversation = Open(Named(resumed.SessionId));
        if (resumed.Meta?.TurnId is { } named)
            conversation.Show(named);
        foreach (var turn in (await Person.RunningAsync(Stopping)).Where(t => t.ConversationId == resumed.SessionId))
            conversation.Show(turn.TurnId);
        Client.Answer(id, new ConfigResult(await SettingsOf(resumed.SessionId!).ReadAsync(Stopping)), Json.AnswerConfigResult);
    }

    // ---- settings -----------------------------------------------------------------------------

    private Settings SettingsOf(string conversationId) => new(Person, conversationId, "Thinking");

    // The person's events tell every surface of a change, this one included.
    private async Task SetAsync(RequestId id, SetConfigParams set)
    {
        var settings = SettingsOf(Named(set.SessionId));
        await settings.ReadAsync(Stopping);
        Client.Answer(id, new ConfigResult(await settings.SetAsync(set, Stopping) ?? throw Settings.Refused(set)), Json.AnswerConfigResult);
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
        var sent = await Person.SendAsync(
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
            Stopping);
        if (sent is { Held: false, TurnId: { } turnId })
            conversation.Show(turnId);
        Client.Answer(id, new PromptResult(messageId, new Meta { TurnId = sent.TurnId, Held = sent.Held ? true : null }), Json.AnswerPromptResult);
    }

    // One turn alone, as Stop is on a site. What waits in the inbox has its turn after it.
    private async Task StopAsync(SessionParams stopped)
    {
        var turnId = stopped.Meta?.TurnId ?? (_open.TryGetValue(stopped.SessionId ?? "", out var conversation) ? conversation.Current : null);
        if (turnId is not null)
            await Person.CancelTurnAsync(turnId, Stopping);
    }

    // As the front's routes answer it, which is how a surface knows what to say and to offer.
    protected override RpcError ErrorOf(HarnessError refusal)
    {
        var (status, sentence, code) = PersonRefusals.Of(refusal.Error, refusal.Message, refusal.Problems);
        return new RpcError(status == 400 ? ErrorCodes.InvalidParams : ErrorCodes.InternalError, sentence, new ErrorData { Status = status, Code = code });
    }

    protected override Exception Unknown(string? conversationId) =>
        new RefusedException(new HarnessError { Error = HarnessErrors.NotFound, Message = "There is no such conversation." });

    private static string Named(string? sessionId) => sessionId is { Length: > 0 } ? sessionId : throw RpcException.InvalidParams("sessionId names a conversation.");
}
