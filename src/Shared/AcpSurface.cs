using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Hosting;

// A surface of ours over the harness's Agent Client Protocol, for the programs that hold a conversation with nobody at a screen: the
// suites, the trials and the tests. It reads what kgsm-docs/systems/assistant/acp.md says a surface is told, each shape with the
// fields that are read of it.

// ---- what is told ---------------------------------------------------------------------------------

/// <summary>JSON kept as it was written.</summary>
[JsonConverter(typeof(AcpRawConverter))]
internal sealed record AcpRaw(string Text);

internal sealed class AcpRawConverter : JsonConverter<AcpRaw>
{
    public override AcpRaw Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var copy = reader;
        reader.Skip();
        // Written again from its tokens: a reader over more than one part of a message has no text to cut from.
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            var depth = 0;
            do
            {
                switch (copy.TokenType)
                {
                    case JsonTokenType.StartObject: writer.WriteStartObject(); depth++; break;
                    case JsonTokenType.EndObject: writer.WriteEndObject(); depth--; break;
                    case JsonTokenType.StartArray: writer.WriteStartArray(); depth++; break;
                    case JsonTokenType.EndArray: writer.WriteEndArray(); depth--; break;
                    case JsonTokenType.PropertyName: writer.WritePropertyName(copy.GetString()!); break;
                    case JsonTokenType.String: writer.WriteStringValue(copy.GetString()); break;
                    case JsonTokenType.Number: writer.WriteRawValue(copy.ValueSpan); break;
                    case JsonTokenType.True: writer.WriteBooleanValue(true); break;
                    case JsonTokenType.False: writer.WriteBooleanValue(false); break;
                    default: writer.WriteNullValue(); break;
                }
            }
            while (depth > 0 && copy.Read());
        }

        return new AcpRaw(Encoding.UTF8.GetString(buffer.ToArray()));
    }

    public override void Write(Utf8JsonWriter writer, AcpRaw value, JsonSerializerOptions options) => writer.WriteRawValue(value.Text);
}

/// <summary>One block of content: words, or sound.</summary>
internal sealed record AcpBlock(string? Type, string? Text, string? Data, string? MimeType, AcpBlock? Content);

/// <summary>The content of a message: one block in a chunk, and a list of them in a whole.</summary>
[JsonConverter(typeof(AcpBlocksConverter))]
internal sealed record AcpBlocks(IReadOnlyList<AcpBlock> All)
{
    /// <summary>The words of it all.</summary>
    public string Text => string.Concat(All.Select(b => (b.Content ?? b).Text));
}

internal sealed class AcpBlocksConverter : JsonConverter<AcpBlocks>
{
    public override AcpBlocks Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var context = AcpSurfaceJsonContext.Default;
        return new AcpBlocks(reader.TokenType == JsonTokenType.StartArray
            ? JsonSerializer.Deserialize(ref reader, context.IReadOnlyListAcpBlock)!
            : [JsonSerializer.Deserialize(ref reader, context.AcpBlock)!]);
    }

    public override void Write(Utf8JsonWriter writer, AcpBlocks value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, value.All, AcpSurfaceJsonContext.Default.IReadOnlyListAcpBlock);
}

/// <summary>What came of a turn, beside the protocol's word of it.</summary>
internal sealed record AcpTurnFacts
{
    public bool? Unattended { get; init; }
    public InputSource? Source { get; init; }
    public IReadOnlyList<MemoryUse>? Memories { get; init; }
    public IReadOnlyList<PastTurn>? PastFound { get; init; }
    public AcpGate? Gate { get; init; }
    public int? Resumed { get; init; }
    public AcpPicture? Picture { get; init; }
    public long? RecordId { get; init; }
    public string? Outcome { get; init; }
    public string? Text { get; init; }
    public TurnUsage? Usage { get; init; }
    public IReadOnlyList<PastTurn>? Past { get; init; }
    public string? Code { get; init; }
    public HookBreak? Hook { get; init; }
}

internal sealed record AcpGate(string Gate, IReadOnlyList<string> Open);

internal sealed record AcpPicture(string State, string ImageId, int? Place, int? Step, int? Of, ConversationImage? Image, string? Reason, string? Message);

/// <summary>What came of a call, beside the protocol's word of it.</summary>
internal sealed record AcpCallFacts
{
    public string? CallId { get; init; }
    public string? Class { get; init; }
    public string? Progress { get; init; }
    public AcpRaw? Card { get; init; }
    public string? Outcome { get; init; }
    public bool? Refused { get; init; }
    public bool? AllowedHere { get; init; }
    public long? DurationMs { get; init; }
    public HistoryHook? Hook { get; init; }
    public PendingConfirmation? Confirmation { get; init; }
    public IReadOnlyList<AskedQuestion>? Questions { get; init; }
    public AcpAskReply? Reply { get; init; }
}

/// <summary>How an ask was answered.</summary>
internal sealed record AcpAskReply(string RequestId, string Reply, string? Message, string? Source, DateTimeOffset? RepliedAt);

internal sealed record AcpAsked(PermissionRequest Request);

/// <summary>What is said beside the protocol, in <c>_meta</c>.</summary>
internal sealed record AcpBeside
{
    [JsonPropertyName("thekrystalship.com/turnId")]
    public string? TurnId { get; init; }

    [JsonPropertyName("thekrystalship.com/held")]
    public bool? Held { get; init; }

    [JsonPropertyName("thekrystalship.com/inputId")]
    public string? InputId { get; init; }

    [JsonPropertyName("thekrystalship.com/message")]
    public AcpTerms? Message { get; init; }

    [JsonPropertyName("thekrystalship.com/turn")]
    public AcpTurnFacts? Turn { get; init; }

    [JsonPropertyName("thekrystalship.com/call")]
    public AcpCallFacts? Call { get; init; }

    [JsonPropertyName("thekrystalship.com/ask")]
    public AcpAsked? Ask { get; init; }

    [JsonPropertyName("thekrystalship.com/words")]
    public string? Words { get; init; }

    [JsonPropertyName("thekrystalship.com/hook")]
    public HistoryHook? Hook { get; init; }

    [JsonPropertyName("thekrystalship.com/stage")]
    public string? Stage { get; init; }
}

/// <summary>One update of a conversation, of whichever kind.</summary>
internal sealed record AcpUpdate(string SessionUpdate)
{
    public string? MessageId { get; init; }
    public AcpBlocks? Content { get; init; }
    public string? State { get; init; }
    public string? StopReason { get; init; }
    public AcpError? Error { get; init; }
    public string? ToolCallId { get; init; }
    public string? Name { get; init; }
    public string? Title { get; init; }
    public string? Status { get; init; }
    public AcpRaw? RawInput { get; init; }
    public int? Used { get; init; }
    public int? Size { get; init; }
    public string? CompactionId { get; init; }
    public IReadOnlyList<AcpOption>? ConfigOptions { get; init; }

    [JsonPropertyName("_meta")]
    public AcpBeside? Beside { get; init; }
}

internal sealed record AcpOption(string ConfigId, string? Name, AcpRaw? CurrentValue);

internal sealed record AcpUpdated(string SessionId, AcpUpdate Update);

internal sealed record AcpAsking(string SessionId, [property: JsonPropertyName("_meta")] AcpBeside Beside);

// ---- what is asked --------------------------------------------------------------------------------

/// <summary>How a message is to be taken.</summary>
internal sealed record AcpTerms
{
    public bool? Resume { get; init; }
    public bool? Continue { get; init; }
    public IReadOnlyList<QuestionAnswer>? Answers { get; init; }
    public string? Delivery { get; init; }
    public long? RewindThrough { get; init; }
    public bool? Speak { get; init; }
    public string? SpeechFormat { get; init; }
    public string? Style { get; init; }
}

internal sealed record AcpPart(string Type)
{
    public string? Text { get; init; }
    public string? Name { get; init; }
    public string? Uri { get; init; }
}

internal sealed record AcpPrompt(string SessionId, IReadOnlyList<AcpPart> Prompt, string IdempotencyKey)
{
    [JsonPropertyName("_meta")]
    public AcpBeside? Beside { get; init; }
}

internal sealed record AcpPrompted([property: JsonPropertyName("_meta")] AcpBeside? Beside);

internal sealed record AcpSession(string SessionId, string? Cwd = null, [property: JsonPropertyName("_meta")] AcpBeside? Beside = null)
{
    public string? Title { get; init; }
    public string? TerminalId { get; init; }
    public string? ConfigId { get; init; }
    public string? Type { get; init; }
    public AcpRaw? Value { get; init; }
}

internal sealed record AcpOptions(IReadOnlyList<AcpOption>? ConfigOptions);

internal sealed record AcpChosen(AcpChoice Outcome, [property: JsonPropertyName("_meta")] AcpBeside? Beside);

internal sealed record AcpChoice(string Outcome, string? OptionId);

internal sealed record AcpWithdrawn(long RequestId);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(IReadOnlyList<AcpBlock>))]
[JsonSerializable(typeof(AcpCall<AcpUpdated>))]
[JsonSerializable(typeof(AcpCall<AcpAsking>))]
[JsonSerializable(typeof(AcpCall<AcpWithdrawn>))]
[JsonSerializable(typeof(AcpCall<AcpPrompt>))]
[JsonSerializable(typeof(AcpCall<AcpSession>))]
[JsonSerializable(typeof(AcpCall<VoiceOpen>))]
[JsonSerializable(typeof(AcpCall<VoiceUtterance>))]
[JsonSerializable(typeof(AcpCall<ChangeDecision>))]
[JsonSerializable(typeof(AcpAnswer<AcpPrompted>))]
[JsonSerializable(typeof(AcpAnswer<AcpOptions>))]
[JsonSerializable(typeof(AcpAnswer<AcpChosen>))]
[JsonSerializable(typeof(AcpAnswer<VoiceSession>))]
[JsonSerializable(typeof(AcpAnswer<VoiceOutcome>))]
[JsonSerializable(typeof(AcpAnswer<ConfirmationResolution>))]
internal sealed partial class AcpSurfaceJsonContext : JsonSerializerContext;

// ---- a turn ---------------------------------------------------------------------------------------

/// <summary>A call of a turn, as it was told so far.</summary>
internal sealed class AcpToldCall(string id)
{
    /// <summary>The harness's id of it, unique in its turn.</summary>
    public string Id { get; } = id;
    public string Tool { get; set; } = "";
    public string? Title { get; set; }
    public string? Class { get; set; }

    /// <summary>The arguments the model sent, as JSON.</summary>
    public string Arguments { get; set; } = "{}";

    /// <summary><c>in_progress</c>, <c>completed</c> or <c>failed</c>.</summary>
    public string Status { get; set; } = "";
    public bool Ended => Status is "completed" or "failed";
    public bool Failed => Status == "failed";

    /// <summary>What the model was given.</summary>
    public string Text { get; set; } = "";
    public string? Card { get; set; }
    public string? Outcome { get; set; }
    public bool Refused { get; set; }
    public bool AllowedHere { get; set; }
    public long DurationMs { get; set; }
    public HistoryHook? Hook { get; set; }
    public PendingConfirmation? Change { get; set; }
    public List<string> Progress { get; } = [];

    /// <summary>How what it asked was answered, on whichever surface.</summary>
    public List<AcpAskReply> Replies { get; } = [];
}

/// <summary>An ask of a turn, waiting or answered.</summary>
internal sealed class AcpToldAsk(PermissionRequest request, long rpcId)
{
    public PermissionRequest Request { get; } = request;
    public long RpcId { get; } = rpcId;

    /// <summary>Whether the harness took it back: it was answered elsewhere, or its turn is over.</summary>
    public bool Withdrawn { get; set; }
}

/// <summary>
/// A turn as a surface is told it. It is written to as messages come and read at any time; <see cref="UntilAsync"/> waits for it to
/// hold something.
/// </summary>
internal sealed class AcpToldTurn(string id, string conversationId)
{
    private readonly Lock _gate = new();
    private readonly StringBuilder _reply = new();
    private readonly StringBuilder _thought = new();
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _lost;

    public string Id { get; } = id;
    public string ConversationId { get; } = conversationId;

    /// <summary>Everything told of it, in order.</summary>
    public List<AcpUpdate> Updates { get; } = [];

    /// <summary>The same as it was written, its asks among it, with when each came (<see cref="System.Diagnostics.Stopwatch.GetTimestamp"/>).</summary>
    public List<(AcpMessage Message, long At)> Messages { get; } = [];
    public List<AcpToldCall> Calls { get; } = [];
    public List<AcpToldAsk> Asks { get; } = [];

    /// <summary>What the turn asked the person, which ends it.</summary>
    public List<AskedQuestion> Questions { get; } = [];

    /// <summary>What sent the reply back, in order: a stop gate, or the check that took it back.</summary>
    public List<string> SentBack { get; } = [];
    public List<(string Mime, string Data)> Sound { get; } = [];
    public List<AcpPicture> Pictures { get; } = [];
    public List<(string InputId, string Text)> Steered { get; } = [];
    public IReadOnlyList<MemoryUse> Memories { get; private set; } = [];
    public IReadOnlyList<PastTurn> PastFound { get; private set; } = [];
    public bool Unattended { get; private set; }
    public InputSource? Source { get; private set; }

    /// <summary>How it ended; null while it has not.</summary>
    public string? StopReason { get; private set; }

    /// <summary>Why it failed, in words.</summary>
    public string? Failure { get; private set; }

    /// <summary>What was said of it as it ended.</summary>
    public AcpTurnFacts End { get; private set; } = new();

    /// <summary>What was written of the reply so far; once it ended, the reply as it is kept.</summary>
    public string Reply
    {
        get { lock (_gate) return End.Text ?? _reply.ToString(); }
    }

    public string Thought
    {
        get { lock (_gate) return _thought.ToString(); }
    }

    public AcpToldCall Call(string tool) => Calls.First(c => c.Tool == tool);

    /// <summary>Waits until <paramref name="holds"/> is true of the turn.</summary>
    /// <exception cref="InvalidOperationException">The turn ended, or its connection did, and it is not.</exception>
    public async Task<AcpToldTurn> UntilAsync(Func<AcpToldTurn, bool> holds, CancellationToken cancellationToken)
    {
        while (true)
        {
            Task changed;
            lock (_gate)
            {
                if (holds(this))
                    return this;
                if (StopReason is not null || _lost)
                    throw new InvalidOperationException($"The turn {(_lost ? "was lost" : $"ended ({StopReason}{(Failure is null ? "" : $": {Failure}")})")} without it. It told: {string.Join(", ", Updates.Select(Shown))}");
                changed = _changed.Task;
            }

            await changed.WaitAsync(cancellationToken);
        }
    }

    public Task<AcpToldTurn> EndedAsync(CancellationToken cancellationToken) => UntilAsync(t => t.StopReason is not null, cancellationToken);

    private static string Shown(AcpUpdate u) => string.Join(' ', new[] { u.SessionUpdate, u.State ?? u.Status, u.Name }.OfType<string>());

    public void Lose()
    {
        lock (_gate)
        {
            _lost = true;
            Wake();
        }
    }

    public void Asked(AcpToldAsk ask, AcpMessage message)
    {
        lock (_gate)
        {
            Messages.Add((message, System.Diagnostics.Stopwatch.GetTimestamp()));
            Asks.Add(ask);
            Wake();
        }
    }

    public bool Withdraw(long rpcId)
    {
        lock (_gate)
        {
            if (Asks.FirstOrDefault(a => a.RpcId == rpcId) is not { } ask)
                return false;
            ask.Withdrawn = true;
            Wake();
            return true;
        }
    }

    public void Take(AcpUpdate update, AcpMessage message)
    {
        lock (_gate)
        {
            Messages.Add((message, System.Diagnostics.Stopwatch.GetTimestamp()));
            Updates.Add(update);
            switch (update.SessionUpdate)
            {
                case "agent_message_chunk":
                    foreach (var block in update.Content?.All ?? [])
                        if (block.Type == "audio")
                            Sound.Add((block.MimeType ?? "", block.Data ?? ""));
                        else
                            _reply.Append(block.Text);
                    break;
                case "agent_message":
                    _reply.Clear();
                    _reply.Append(update.Content?.Text);
                    if (update.Beside?.Hook?.Hook is { } check)
                        SentBack.Add(check);
                    break;
                case "agent_thought_chunk":
                    _thought.Append(update.Content?.Text);
                    break;
                case "user_message" when update.Beside?.InputId is { } input:
                    Steered.Add((input, update.Content?.Text ?? ""));
                    break;
                case "tool_call_update":
                    TakeCall(update);
                    break;
                case "state_update":
                    TakeState(update);
                    break;
            }

            Wake();
        }
    }

    private void TakeCall(AcpUpdate update)
    {
        var facts = update.Beside?.Call ?? new AcpCallFacts();
        var id = facts.CallId ?? update.ToolCallId ?? "";
        // An id names a call that runs: a model may use it again once its call has ended.
        var call = Calls.LastOrDefault(c => c.Id == id);
        if (call is null || (call.Ended && update.Status == "in_progress"))
            Calls.Add(call = new AcpToldCall(id));

        call.Tool = update.Name ?? call.Tool;
        call.Title = update.Title ?? call.Title;
        call.Class = facts.Class ?? call.Class;
        call.Arguments = update.RawInput?.Text ?? call.Arguments;
        call.Status = update.Status ?? call.Status;
        if (update.Status is "completed" or "failed")
            call.Text = update.Content?.Text ?? "";
        call.Card = facts.Card?.Text ?? call.Card;
        call.Outcome = facts.Outcome ?? call.Outcome;
        call.Refused |= facts.Refused == true;
        call.AllowedHere |= facts.AllowedHere == true;
        call.DurationMs = facts.DurationMs ?? call.DurationMs;
        call.Hook = facts.Hook ?? call.Hook;
        call.Change = facts.Confirmation ?? call.Change;
        if (facts.Progress is { } step)
            call.Progress.Add(step);
        if (facts.Reply is { } reply)
            call.Replies.Add(reply);
        if (facts.Questions is { } questions)
        {
            Questions.Clear();
            Questions.AddRange(questions);
        }
    }

    private void TakeState(AcpUpdate update)
    {
        var facts = update.Beside?.Turn ?? new AcpTurnFacts();
        Unattended |= facts.Unattended == true;
        Source = facts.Source ?? Source;
        Memories = facts.Memories ?? Memories;
        PastFound = facts.PastFound ?? PastFound;
        if (facts.Gate is { } gate)
            SentBack.Add(gate.Gate);
        if (facts.Picture is { } picture)
            Pictures.Add(picture);
        if (update.State != "idle")
            return;
        (StopReason, Failure, End) = (update.StopReason ?? "end_turn", update.Error?.Message, facts);
    }

    private void Wake() =>
        Interlocked.Exchange(ref _changed, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
}

// ---- the surface ----------------------------------------------------------------------------------

/// <summary>What became of a message: the turn it opened, or that it waits behind one.</summary>
internal sealed record AcpSent(string? TurnId, bool Held);

/// <summary>
/// A surface of one person at one agent. It keeps every turn it is told of; what the person is asked waits in the turn until
/// <see cref="AnswerAsync"/>.
/// </summary>
internal sealed class AcpSurface : IAsyncDisposable
{
    private static readonly AcpSurfaceJsonContext Json = AcpSurfaceJsonContext.Default;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, AcpToldTurn> _turns = [];
    private readonly Dictionary<string, AcpToldTurn> _current = [];
    private readonly CancellationTokenSource _ending = new();
    private readonly Func<ValueTask> _close;
    private readonly Task _reading;

    /// <param name="client">The connection, which nobody else reads.</param>
    /// <param name="close">Lets go of what carries it.</param>
    public AcpSurface(AcpClient client, Func<ValueTask>? close = null)
    {
        Client = client;
        _close = close ?? (static () => ValueTask.CompletedTask);
        _reading = Task.Run(ReadAsync);
    }

    public AcpClient Client { get; }

    /// <summary>What happened to the person, since <see cref="FollowAsync"/>.</summary>
    public List<PersonEvent> Happened { get; } = [];

    /// <summary>The settings that were told of last, by conversation.</summary>
    public Dictionary<string, IReadOnlyList<AcpOption>> Settings { get; } = [];

    /// <summary>Hears every ask as it is put.</summary>
    public Action<AcpToldTurn, AcpToldAsk>? OnAsk { get; set; }

    /// <summary>Completes once the harness has ended the connection.</summary>
    public Task Over => _reading;

    /// <summary>A copy of what happened so far, which goes on being added to.</summary>
    public IReadOnlyList<PersonEvent> HappenedSoFar
    {
        get { lock (_gate) return [.. Happened]; }
    }

    private async Task ReadAsync()
    {
        try
        {
            await Client.ReadAsync(message =>
            {
                Take(message);
                return Task.CompletedTask;
            }, _ending.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Net.WebSockets.WebSocketException)
        {
        }
        finally
        {
            lock (_gate)
                foreach (var turn in _turns.Values)
                    turn.Lose();
        }
    }

    private void Take(AcpMessage message)
    {
        switch (message.Method)
        {
            case "session/update":
                var (sessionId, update) = message.Params(Json.AcpCallAcpUpdated);
                if (update.ConfigOptions is { } settings)
                    lock (_gate)
                        Settings[sessionId] = settings;
                AcpToldTurn? turn;
                lock (_gate)
                {
                    // Every message is of the turn that a state last named.
                    if (update.Beside?.TurnId is { } named)
                        _current[sessionId] = At(named, sessionId);
                    turn = _current.GetValueOrDefault(sessionId);
                }

                turn?.Take(update, message);
                break;
            case "session/request_permission":
                var asking = message.Params(Json.AcpCallAcpAsking);
                var ask = new AcpToldAsk(asking.Beside.Ask!.Request, message.Id!.Value.Number);
                AcpToldTurn of;
                lock (_gate)
                    of = At(asking.Beside.TurnId!, asking.SessionId);
                of.Asked(ask, message);
                OnAsk?.Invoke(of, ask);
                break;
            case "$/cancel_request":
                var withdrawn = message.Params(Json.AcpCallAcpWithdrawn).RequestId;
                lock (_gate)
                    foreach (var one in _turns.Values)
                        if (one.Withdraw(withdrawn))
                            break;
                break;
            case AcpExtensions.Person:
                if (message.Params(AcpClientJsonContext.Default.AcpCallPersonHappened).Event is { } happened)
                    lock (_gate)
                        Happened.Add(happened);
                break;
        }
    }

    // Called under the lock.
    private AcpToldTurn At(string turnId, string conversationId)
    {
        if (!_turns.TryGetValue(turnId, out var turn))
            _turns[turnId] = turn = new AcpToldTurn(turnId, conversationId);
        return turn;
    }

    /// <summary>A turn, told of yet or not.</summary>
    public AcpToldTurn Turn(string turnId, string conversationId)
    {
        lock (_gate)
            return At(turnId, conversationId);
    }

    /// <summary>Sends a message.</summary>
    public async Task<AcpSent> SendAsync(
        string conversationId, string text, CancellationToken cancellationToken, string? messageId = null, AcpTerms? terms = null, IReadOnlyList<string>? files = null)
    {
        IReadOnlyList<AcpPart> parts =
        [
            .. text.Length > 0 || files is not { Count: > 0 } ? [new AcpPart("text") { Text = text }] : Array.Empty<AcpPart>(),
            .. (files ?? []).Select(f => new AcpPart("resource_link") { Name = f, Uri = "tks-file:" + Uri.EscapeDataString(f) }),
        ];
        var sent = await Client.AskAsync(
            "session/prompt",
            new AcpPrompt(conversationId, parts, messageId ?? Guid.NewGuid().ToString("N")) { Beside = terms is null ? null : new AcpBeside { Message = terms } },
            Json.AcpCallAcpPrompt, Json.AcpAnswerAcpPrompted, cancellationToken);
        return new AcpSent(sent.Beside?.TurnId, sent.Beside?.Held == true);
    }

    /// <summary>Has a turn told that this surface did not begin, whether it runs or has just ended.</summary>
    public async Task<AcpToldTurn> ShowAsync(string conversationId, string turnId, CancellationToken cancellationToken)
    {
        await Client.AskAsync(
            "session/resume", new AcpSession(conversationId, "/", new AcpBeside { TurnId = turnId }), Json.AcpCallAcpSession, Json.AcpAnswerAcpOptions, cancellationToken);
        return Turn(turnId, conversationId);
    }

    public Task StopAsync(AcpToldTurn turn, CancellationToken cancellationToken) => Client.NotifyAsync(
        "session/cancel", new AcpSession(turn.ConversationId, Beside: new AcpBeside { TurnId = turn.Id }), Json.AcpCallAcpSession, cancellationToken);

    /// <summary>Answers an ask with one of its options.</summary>
    public Task AnswerAsync(AcpToldAsk ask, string reply, CancellationToken cancellationToken, string? words = null) => Client.AnswerAsync(
        ask.RpcId, new AcpChosen(new AcpChoice("selected", reply), words is null ? null : new AcpBeside { Words = words }), Json.AcpAnswerAcpChosen, cancellationToken);

    /// <summary>A setting of a conversation, given as its JSON.</summary>
    public async Task<IReadOnlyList<AcpOption>> SetAsync(string conversationId, string configId, string value, CancellationToken cancellationToken) =>
        (await Client.AskAsync(
            "session/set_config_option",
            new AcpSession(conversationId) { ConfigId = configId, Type = value is "true" or "false" ? "boolean" : "id", Value = new AcpRaw(value) },
            Json.AcpCallAcpSession, Json.AcpAnswerAcpOptions, cancellationToken)).ConfigOptions ?? [];

    // ---- the extensions -----------------------------------------------------------------------

    public Task<PersonStanding> FollowAsync(CancellationToken cancellationToken) => Client.AskAsync(
        AcpExtensions.PersonFollow, new AcpNothing(), AcpClientJsonContext.Default.AcpCallAcpNothing, AcpClientJsonContext.Default.AcpAnswerPersonStanding, cancellationToken);

    public Task<VoiceSession> OpenVoiceAsync(VoiceOpen open, CancellationToken cancellationToken) =>
        Client.AskAsync(AcpExtensions.VoiceOpen, open, Json.AcpCallVoiceOpen, Json.AcpAnswerVoiceSession, cancellationToken);

    public Task<VoiceOutcome> HearAsync(VoiceUtterance said, CancellationToken cancellationToken) =>
        Client.AskAsync(AcpExtensions.VoiceHear, said, Json.AcpCallVoiceUtterance, Json.AcpAnswerVoiceOutcome, cancellationToken);

    public Task CloseVoiceAsync(CancellationToken cancellationToken) => Client.AskAsync(
        AcpExtensions.VoiceClose, new AcpNothing(), AcpClientJsonContext.Default.AcpCallAcpNothing, AcpClientJsonContext.Default.AcpAnswerAcpNothing, cancellationToken);

    public Task ReplyAsync(AskAnswer answer, CancellationToken cancellationToken) => Client.AskAsync(
        AcpExtensions.AskReply, answer, AcpClientJsonContext.Default.AcpCallAskAnswer, AcpClientJsonContext.Default.AcpAnswerAcpNothing, cancellationToken);

    public Task<ConfirmationResolution> DecideAsync(ChangeDecision decision, CancellationToken cancellationToken) =>
        Client.AskAsync(AcpExtensions.ChangeDecide, decision, Json.AcpCallChangeDecision, Json.AcpAnswerConfirmationResolution, cancellationToken);

    public async ValueTask DisposeAsync()
    {
        await _ending.CancelAsync();
        await _reading;
        await _close();
    }
}
