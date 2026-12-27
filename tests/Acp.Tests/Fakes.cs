using System.Text;
using System.Text.Json;
using System.Threading.Channels;

using Microsoft.Extensions.Logging.Abstractions;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Turns;

namespace TheKrystalShip.Harness.Acp.Tests;

/// <summary>What a turn does, said with what a test cares for.</summary>
internal static class Did
{
    private static readonly JsonElement None = JsonDocument.Parse("{}").RootElement;

    public static CallStarted Start(string callId, string tool, string? title = null, string? toolClass = null, JsonElement? arguments = null) =>
        new(callId, tool, arguments ?? None, title, toolClass);

    public static CallSucceeded Succeed(string callId, string tool, string text, JsonElement? card = null, string? outcome = null, long ms = 0) =>
        new(callId, tool, text, card, ms, outcome, AllowedHere: false);

    public static TurnReplied Reply(string text = "", TurnUsage? usage = null, long recordId = 1) => new(text, usage, recordId, "ok");
}

/// <summary>A harness whose turns run as the test says: what it publishes is what an agent follows.</summary>
internal sealed class FakeHarness : IPersonHarness
{
    private static readonly AgentContractsJsonContext Json = AgentContractsJsonContext.Default;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Log> _logs = [];
    private readonly List<PendingInput> _inbox = [];
    private int _uploads;

    private sealed class Log
    {
        public List<object> Events { get; } = [];
        public TaskCompletionSource More { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public const string Conversation = "c1";

    public List<ConversationInfo> Conversations { get; } = [];

    /// <summary>The turns of the conversation, as the harness writes them.</summary>
    public string History { get; set; } = "";
    public string Subagents { get; set; } = "";
    public List<TurnStartedEvent> Running { get; } = [];
    public List<ConversationRule> Rules { get; } = [new() { Permission = "shell", Title = "Run commands" }, new() { Permission = "*" }];

    /// <summary>What reading a conversation is refused with.</summary>
    public HarnessError? Refusal { get; set; }

    /// <summary>Whether the conversation thinks before it answers.</summary>
    public bool Thinks { get; set; }

    /// <summary>The conversation's commands and what each has printed, its watches, and the pictures drawn in it.</summary>
    public List<ShellCommandInfo> Shell { get; } = [];
    public Dictionary<string, string> Printed { get; } = [];
    public List<MonitorInfo> Monitors { get; } = [];
    public List<ConversationImage> Pictures { get; } = [];

    public IReadOnlyList<CommandInfo> Commands => [new CommandInfo { Name = "new" }, new CommandInfo { Name = "compact", Description = "Makes room" }];

    /// <summary>Tells that the commands are as they now stand.</summary>
    public void TellCommands() => Publish(new ShellUpdatedEvent { ConversationId = Conversation, Commands = [.. Shell] });

    /// <summary>The turn the next message opens; null holds it.</summary>
    public string? Opens { get; set; } = "t1";

    /// <summary>The turn at work that a held message waits behind.</summary>
    public string? Ahead { get; set; }

    /// <summary>What an agent asked of the harness, but for its reads.</summary>
    public Channel<(string Call, string Body)> Changes { get; } = Channel.CreateUnbounded<(string, string)>();

    /// <summary>Begins a turn and tells the person's surfaces.</summary>
    public void Begin(string turnId, string prompt, DateTimeOffset? at = null) => Publish(new TurnStartedEvent
    {
        TurnId = turnId, ConversationId = Conversation, Prompt = prompt, StartedAt = at ?? DateTimeOffset.UtcNow.AddHours(1),
    });

    /// <summary>The held message leaves the inbox, taken by a turn when one is named.</summary>
    public void Release(string? turnId)
    {
        PendingInput held;
        lock (_gate)
        {
            held = _inbox[0];
            _inbox.RemoveAt(0);
        }

        if (turnId is not null)
            Begin(turnId, held.Text);
        Publish(new InboxUpdatedEvent { ConversationId = Conversation });
    }

    /// <summary>Adds what a turn did to its log.</summary>
    public void Publish(string turnId, TurnEvent did) => Add(turnId, did);

    /// <summary>Tells the person's surfaces what happened.</summary>
    public void Publish(PersonEvent happened) => Add("person", happened);

    private void Add(string log, object happened)
    {
        lock (_gate)
        {
            var of = Of(log);
            of.Events.Add(happened);
            var told = of.More;
            of.More = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            told.SetResult();
        }
    }

    // ---- as the agent asks it -----------------------------------------------------------------

    public Task<IReadOnlyList<ConversationInfo>> ConversationsAsync(CancellationToken cancellationToken) =>
        Read<IReadOnlyList<ConversationInfo>>(() => [.. Conversations]);

    public Task<ConversationInfo?> ConversationAsync(string conversationId, CancellationToken cancellationToken) =>
        Read(() => Conversations.FirstOrDefault(c => c.Id == conversationId));

    public Task<ConversationInfo> StartConversationAsync(CancellationToken cancellationToken) => Change("start", "", () =>
    {
        Conversations.Add(new ConversationInfo { Id = Conversation, Title = "New conversation" });
        return Conversations[^1];
    });

    public Task DeleteConversationAsync(string conversationId, CancellationToken cancellationToken) =>
        Change($"delete {conversationId}", "", () => Conversations.RemoveAll(c => c.Id == conversationId));

    public Task<bool> NameConversationAsync(string conversationId, string title, CancellationToken cancellationToken) =>
        Change($"name {conversationId}", title, () =>
        {
            if (Conversations.FirstOrDefault(c => c.Id == conversationId) is not { } named)
                return false;
            named.Title = title;
            Publish(new ConversationUpdatedEvent { ConversationId = conversationId, Change = ConversationChanges.Named });
            return true;
        });

    public Task<IReadOnlyList<ShellCommandInfo>> CommandsOfAsync(string conversationId, CancellationToken cancellationToken) =>
        Read<IReadOnlyList<ShellCommandInfo>>(() => conversationId == Conversation ? [.. Shell] : []);

    public Task<ShellOutputPart?> OutputAsync(string conversationId, string commandId, long after, CancellationToken cancellationToken) =>
        Read(() => Printed.TryGetValue(commandId, out var printed)
            ? new ShellOutputPart { Text = printed[(int)after..], Next = printed.Length, Running = true }
            : null);

    public Task<bool> StopCommandAsync(string conversationId, string commandId, CancellationToken cancellationToken) =>
        Change($"stop {commandId}", "", () => Shell.Any(c => c.Id == commandId));

    public Task<IReadOnlyList<MonitorInfo>> MonitorsAsync(string conversationId, CancellationToken cancellationToken) =>
        Read<IReadOnlyList<MonitorInfo>>(() => conversationId == Conversation ? [.. Monitors] : []);

    public Task<bool> StopMonitorAsync(string monitorId, CancellationToken cancellationToken) => Change($"stop {monitorId}", "", () => true);

    public Task<IReadOnlyList<SubagentInfo>> SubagentsAsync(string conversationId, CancellationToken cancellationToken) =>
        Read(() => Kept().Subagents);

    public Task<ConversationSettings> SettingsAsync(string conversationId, CancellationToken cancellationToken) =>
        Read(() => new ConversationSettings { Think = Thinks, Model = new ConversationModel { Id = "gemma4:12b", Name = "Gemma 4 12B" }, Mode = Mode, Modes = Mode is null ? [] : Modes });

    public Task<ConversationSettings> ModelAsync(string conversationId, string model, CancellationToken cancellationToken) =>
        Change($"model {model}", "", () => new ConversationSettings { Think = Thinks, Model = new ConversationModel { Id = model, Name = model } });

    /// <summary>The conversation's mode; null as for an agent that has none.</summary>
    public string? Mode { get; set; }

    private static readonly ConversationModeChoice[] Modes = [new("ask", "Ask before edits"), new("plan", "Plan only")];

    public Task<ConversationSettings> ModeAsync(string conversationId, string mode, CancellationToken cancellationToken) =>
        Change($"mode {mode}", "", () => new ConversationSettings { Think = Thinks, Mode = Mode = mode, Modes = Modes });

    public Task<bool> ThinkAsync(string conversationId, bool on, CancellationToken cancellationToken) => Change("think", "", () => Thinks = on);

    public Task<IReadOnlyList<ConversationRule>> RulesAsync(string conversationId, CancellationToken cancellationToken) =>
        Read<IReadOnlyList<ConversationRule>>(() => [.. Rules.Select(r => r with { })]);

    public Task<IReadOnlyList<ConversationRule>> AllowAsync(string conversationId, string permission, bool allowed, CancellationToken cancellationToken) =>
        Change<IReadOnlyList<ConversationRule>>($"allow {permission}", "", () =>
        {
            Rules.Single(r => r.Permission == permission).Allowed = allowed;
            return [.. Rules.Select(r => r with { })];
        });

    public Task<CommandResult> CommandAsync(string command, string conversationId, CancellationToken cancellationToken) =>
        Change($"command {command}", "", () => new CommandResult
        {
            Command = command, Message = "Made room.", Compaction = new CompactionResult { Compacted = true, Summary = "What was said" },
        });

    public Task<string> UploadAsync(string file, byte[] bytes, CancellationToken cancellationToken) =>
        Change($"upload {file}", Encoding.UTF8.GetString(bytes), () => $"a{++_uploads}");

    public Task<byte[]?> AttachmentAsync(string conversationId, string attachmentId, CancellationToken cancellationToken) => Read<byte[]?>(() => [1, 2, 3]);

    public Task<IReadOnlyList<ConversationImage>> PicturesAsync(string conversationId, CancellationToken cancellationToken) =>
        Read<IReadOnlyList<ConversationImage>>(() => conversationId == Conversation ? [.. Pictures] : []);

    public Task<(byte[] Bytes, string MimeType)?> PictureAsync(string conversationId, string imageId, CancellationToken cancellationToken) =>
        Read<(byte[], string)?>(() => (new byte[] { 1, 2, 3 }, "image/png"));

    public Task<IReadOnlyList<(HistoryTurn Turn, DateTimeOffset At)>> HistoryAsync(string conversationId, CancellationToken cancellationToken) =>
        Read<IReadOnlyList<(HistoryTurn, DateTimeOffset)>>(() => Refusal is { } refusal
            ? throw new RefusedException(refusal)
            : [.. Kept().Entries.Select(e => (e.Turn!, e.StartedAt ?? e.CreatedAt))]);

    public Task<IReadOnlyList<TurnStartedEvent>> RunningAsync(CancellationToken cancellationToken) => Read<IReadOnlyList<TurnStartedEvent>>(() => [.. Running]);

    public Task<SentMessage> SendAsync(TurnRequest request, CancellationToken cancellationToken) =>
        Change("send", JsonSerializer.Serialize(request, Json.TurnRequest), () =>
        {
            if (Opens is not null)
                return new SentMessage(Opens);
            _inbox.Add(new PendingInput { InputId = "in1", MessageId = request.MessageId, Text = request.Prompt });
            Publish(new InboxUpdatedEvent { ConversationId = Conversation, Inputs = [.. _inbox] });
            return new SentMessage(Ahead, Held: true);
        });

    public Task WithdrawAsync(string conversationId, string messageId, CancellationToken cancellationToken) =>
        Change("withdraw", messageId, () => true);

    public Task CancelTurnAsync(string turnId, CancellationToken cancellationToken) => Change($"cancel {turnId}", "", () => true);

    public Task ReplyAsync(string turnId, string requestId, string reply, CancellationToken cancellationToken, string? words = null, string? source = null) =>
        Refusal is { } refusal
            ? throw new RefusedException(refusal)
            : Change($"reply {turnId}/{requestId}", string.Join(": ", new[] { reply, words, source }.OfType<string>()), () => true);

    public IAsyncEnumerable<PersonEvent> FollowPersonAsync(CancellationToken cancellationToken) => FollowAsync<PersonEvent>("person", 0, cancellationToken);

    /// <summary>How things stand with the person when a surface asks.</summary>
    public PersonStanding Standing { get; } = new();

    /// <summary>Once it is set, what happens to the person is read as by one who fell too far behind.</summary>
    public bool Lost { get; set; }

    public (PersonStanding Standing, IAsyncEnumerable<PersonEvent> Next) StandingOf(CancellationToken cancellationToken)
    {
        lock (_gate)
            return (Standing, NextAsync(Of("person").Events.Count));

        async IAsyncEnumerable<PersonEvent> NextAsync(int from)
        {
            await foreach (var happened in FollowAsync<PersonEvent>("person", from, cancellationToken))
                yield return Lost ? throw new EventsLostException() : happened;
        }
    }

    public Task<ConfirmationResolution> DecideAsync(ChangeDecision decision) => Change(
        $"decide {decision.ConversationId}/{decision.Handle}", decision.Decision, () => new ConfirmationResolution { Status = ConfirmationStatuses.Undone, Result = "Put back." });

    public Task<VoiceSession> OpenVoiceAsync(VoiceOpen open, CancellationToken cancellationToken) =>
        Change("voice open", open.ConversationId, () => new VoiceSession { SessionId = "vs_1", ConversationId = open.ConversationId });

    public Task<VoiceOutcome> HearAsync(VoiceUtterance said, CancellationToken cancellationToken) => Refusal is { } refusal
        ? throw new RefusedException(refusal)
        : Change("voice hear", said.Text ?? $"{said.Audio!.Data.Length} bytes of {said.Audio.MimeType}", () => new VoiceOutcome { UtteranceId = "ut_1", Became = VoiceBecame.Turn, TurnId = "t1" });

    public Task CloseVoiceAsync(CancellationToken cancellationToken) => Change("voice close", "", () => true);

    public IAsyncEnumerable<TurnEvent> FollowTurnAsync(string turnId, CancellationToken cancellationToken) => FollowAsync<TurnEvent>(turnId, 0, cancellationToken);

    private async IAsyncEnumerable<T> FollowAsync<T>(
        string log, int from, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken) where T : class
    {
        for (var at = from; ; at++)
        {
            object? next;
            Task more;
            lock (_gate)
                (next, more) = (Of(log).Events.ElementAtOrDefault(at), Of(log).More.Task);
            if (next is null)
            {
                await more.WaitAsync(cancellationToken);
                at--;
                continue;
            }

            yield return (T)next;
            if (next is TurnOver)
                yield break;
        }
    }

    // As the harness does, off the caller's thread, which may hold a session's lock.
    private Task<T> Read<T>(Func<T> read) => Task.Run(() =>
    {
        lock (_gate)
            return read();
    });

    // Told once it is done, so a test that goes on from here changes nothing of that answer.
    private async Task<T> Change<T>(string call, string body, Func<T> change)
    {
        var made = await Read(change);
        Changes.Writer.TryWrite((call, body));
        return made;
    }

    private ConversationHistory Kept() =>
        JsonSerializer.Deserialize($$"""{"id":"c1","entries":[{{History}}],"subagents":[{{Subagents}}]}""", Json.ConversationHistory)!;

    private Log Of(string log) => _logs.TryGetValue(log, out var known) ? known : _logs[log] = new Log();
}

/// <summary>A client of an agent, which gives it messages and reads those that come.</summary>
internal sealed class FakeClient : IAsyncDisposable
{
    private readonly Connection _connection = new(NullLogger.Instance);
    private readonly Agent _agent;
    private readonly Queue<string> _told = [];
    private readonly Task _followed;

    public FakeHarness Harness { get; } = new();

    /// <param name="surface">Whether the client is a surface of ours.</param>
    public FakeClient(bool surface = false)
    {
        var host = typeof(FakeClient).Assembly.GetName();
        _agent = surface ? new SurfaceAgent(Harness, _connection, "local", host) : new AcpAgent(Harness, _connection, "local", "/home/me", host);
        _followed = Task.Run(_agent.FollowAsync);
    }

    public void Write(string line) => _connection.Take(_agent, Encoding.UTF8.GetBytes(line));

    public void Request(int id, string method, string parameters) =>
        Write($$"""{"jsonrpc":"2.0","id":{{id}},"method":"{{method}}","params":{{parameters}}}""");

    /// <summary>Reads on to the message that holds <paramref name="part"/>, and gives every one it read.</summary>
    public async Task<List<string>> UntilAsync(string part)
    {
        var lines = new List<string>();
        while (true)
        {
            while (_told.TryDequeue(out var line))
            {
                lines.Add(line);
                if (line.Contains(part, StringComparison.Ordinal))
                    return lines;
            }

            var (messages, over) = await _connection.NextAsync(Timeout.InfiniteTimeSpan, TestContextToken);
            if (over)
                throw new InvalidOperationException($"The agent ended without {part}. It told:\n{string.Join('\n', lines)}");
            foreach (var message in messages)
                _told.Enqueue(Encoding.UTF8.GetString(message));
        }
    }

    /// <summary>The next change the agent asked of the harness.</summary>
    public async Task<(string Call, string Body)> ChangeAsync() => await Harness.Changes.Reader.ReadAsync(TestContextToken);

    public Task InitializeAsync(string capabilities = "{}")
    {
        Request(1, "initialize", $$"""{"protocolVersion":2,"info":{"name":"test","version":"1"},"capabilities":{{capabilities}}}""");
        return UntilAsync("\"id\":1");
    }

    /// <summary>Initializes and opens a new session.</summary>
    public async Task OpenAsync(string capabilities = "{}")
    {
        await InitializeAsync(capabilities);
        Request(2, "session/new", """{"cwd":"/work"}""");
        await UntilAsync("available_commands_update");
        (await ChangeAsync()).Call.Should().Be("start");
    }

    // Ends a test that waits for what never comes; no assertion rests on how long it is.
    private CancellationToken TestContextToken { get; } = new CancellationTokenSource(TimeSpan.FromSeconds(30)).Token;

    public async ValueTask DisposeAsync()
    {
        _connection.End();
        try
        {
            await _followed;
        }
        catch (OperationCanceledException)
        {
        }
    }
}
