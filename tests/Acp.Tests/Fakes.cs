using System.IO.Pipelines;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Assistant.Front.Harness;

namespace TheKrystalShip.Acp.Tests;

/// <summary>A harness whose turns run as the test says: what it publishes is what the adapter follows.</summary>
internal sealed class FakeHarness : HttpMessageHandler
{
    private static readonly AgentContractsJsonContext Json = AgentContractsJsonContext.Default;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, List<(long Seq, string Text)>> _logs = [];
    private readonly Dictionary<string, List<PipeWriter>> _readers = [];
    private readonly List<PendingInput> _inbox = [];

    public const string Conversation = "c1";

    public List<ConversationInfo> Conversations { get; } = [];

    /// <summary>The turns of the conversation, as the harness writes them.</summary>
    public string History { get; set; } = "";
    public string Subagents { get; set; } = "";
    public List<RunningTurn> Running { get; } = [];
    public List<ConversationRule> Rules { get; } = [new() { Permission = "shell", Title = "Run commands" }, new() { Permission = "*" }];
    private int _uploads;

    /// <summary>Whether the conversation thinks before it answers.</summary>
    public bool Thinks { get; set; }

    /// <summary>The conversation's commands and what each has printed, its watches, and what an unknown one is answered with.</summary>
    public List<ShellCommandInfo> Commands { get; } = [];
    public Dictionary<string, string> Printed { get; } = [];
    public List<MonitorInfo> Monitors { get; } = [];
    public List<ConversationImage> Pictures { get; } = [];

    /// <summary>Tells that the commands are as they now stand.</summary>
    public void TellCommands() => Publish("person", new ShellUpdatedEvent { ConversationId = Conversation, Commands = [.. Commands] });

    /// <summary>The turn the next message opens; null holds it.</summary>
    public string? Opens { get; set; } = "t1";

    /// <summary>The requests the adapter made, but for its reads.</summary>
    public Channel<(string Call, string Body)> Changes { get; } = Channel.CreateUnbounded<(string, string)>();

    /// <summary>Begins a turn and tells the person's surfaces.</summary>
    public void Begin(string turnId, string prompt, DateTimeOffset? at = null) => Publish("person", new TurnStartedEvent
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
        Publish("person", new InboxUpdatedEvent { ConversationId = Conversation });
    }

    /// <summary>Adds a frame to a turn's stream, or to the person's.</summary>
    public void Publish(string log, HarnessFrame frame)
    {
        lock (_gate)
        {
            var frames = Of(_logs, log);
            frame.Seq = frames.Count + 1;
            var text = $"event: {frame.Type}\ndata: {JsonSerializer.Serialize(frame, frame.GetType(), Json)}\n\n";
            frames.Add((frame.Seq, text));
            foreach (var reader in Of(_readers, log))
                Write(reader, text);
        }
    }

    /// <summary>Breaks every connection that follows the log.</summary>
    public void Break(string log)
    {
        lock (_gate)
        {
            foreach (var reader in Of(_readers, log))
                reader.Complete();
            _readers.Remove(log);
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        var path = request.RequestUri!.AbsolutePath;
        var after = long.Parse(request.RequestUri.Query is { Length: > 0 } query && query.StartsWith("?after=", StringComparison.Ordinal) ? query["?after=".Length..] : "0");
        string[] parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        HttpResponseMessage response;
        lock (_gate)
            response = Respond(request.Method, parts, body, after);
        // Told once it is answered, so a test that goes on from here changes nothing of that answer.
        if (request.Method != HttpMethod.Get)
            Changes.Writer.TryWrite(($"{request.Method} {request.RequestUri.PathAndQuery}", body));
        return response;
    }

    private HttpResponseMessage Respond(HttpMethod method, string[] parts, string body, long after)
    {
        switch (method.Method, parts)
        {
            case ("GET", ["people", _, "events"]): return Follow("person", after);
            case ("GET", ["people", _, "turns", var turn, "events"]): return Follow(turn, after);
            case ("GET", ["people", _, "turns"]): return Answer(new RunningTurns { Turns = [.. Running] }, Json.RunningTurns);
            case ("GET", ["people", _, "conversations"]): return Answer(new ConversationList { Conversations = [.. Conversations] }, Json.ConversationList);
            case ("GET", ["people", _, "conversations", _, "settings"]):
                return Answer(new ConversationSettings { Think = Thinks, Model = new ConversationModel { Id = "gemma4:12b", Name = "Gemma 4 12B" } }, Json.ConversationSettings);
            case ("GET", ["people", _, "conversations", _]): return new HttpResponseMessage { Content = new StringContent($$"""{"id":"c1","entries":[{{History}}],"subagents":[{{Subagents}}]}""") };
            case ("GET", ["people", _, "conversations", var of, "shell"]):
                return Answer(new ShellCommandList { Commands = of == Conversation ? [.. Commands] : [] }, Json.ShellCommandList);
            case ("GET", ["people", _, "conversations", var of, "images"]):
                return Answer(new ImageList { Images = of == Conversation ? [.. Pictures] : [] }, Json.ImageList);
            case ("GET", ["people", _, "conversations", _, "images", _]): return new HttpResponseMessage { Content = new ByteArrayContent([1, 2, 3]) };
            case ("GET", ["people", _, "conversations", _, "shell", var command]):
                if (!Printed.TryGetValue(command, out var printed))
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                return Answer(new ShellOutputPart { Text = printed[(int)after..], Next = printed.Length, Running = true }, Json.ShellOutputPart);
            case ("GET", ["people", _, "conversations", var of, "monitors"]):
                return Answer(new MonitorList { Monitors = of == Conversation ? [.. Monitors] : [] }, Json.MonitorList);
            case ("PATCH", ["people", _, "conversations", var named]):
                if (Conversations.FirstOrDefault(c => c.Id == named) is not { } conversation)
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                conversation.Title = JsonSerializer.Deserialize(body, Json.ConversationPatch)!.Title!;
                Publish("person", new ConversationUpdatedEvent { ConversationId = named, Change = ConversationChanges.Named });
                return new HttpResponseMessage(HttpStatusCode.NoContent);

            case ("GET", ["people", _, "conversations", _, "inbox"]): return Answer(new ConversationInbox { Inputs = [.. _inbox] }, Json.ConversationInbox);

            case ("POST", ["people", _, "conversations"]):
                Conversations.Add(new ConversationInfo { Id = Conversation, Title = "New conversation" });
                return Answer(Conversations[^1], Json.ConversationInfo);

            case ("POST", ["turns"]):
                var sent = JsonSerializer.Deserialize(body, Json.TurnRequest)!;
                if (Opens is not null)
                    return Stream(new TurnAdmittedFrame { TurnId = Opens, ConversationId = Conversation });
                _inbox.Add(new PendingInput { InputId = "in1", MessageId = sent.MessageId, Text = sent.Prompt });
                Publish("person", new InboxUpdatedEvent { ConversationId = Conversation, Inputs = [.. _inbox] });
                return Stream(new InputHeldFrame { InputId = "in1" });

            case ("GET", ["people", _, "conversations", _, "rules"]): return Answer(new ConversationRuleList { Rules = [.. Rules] }, Json.ConversationRuleList);
            case ("POST", ["people", _, "conversations", _, "rules"]):
                var post = JsonSerializer.Deserialize(body, Json.ConversationRulePost)!;
                Rules.Single(r => r.Permission == post.Permission).Allowed = post.Allowed;
                return Answer(new ConversationRuleList { Rules = [.. Rules] }, Json.ConversationRuleList);
            case ("GET", ["people", _, "conversations", _, "attachments", _]): return new HttpResponseMessage { Content = new ByteArrayContent([1, 2, 3]) };
            case ("POST", ["people", _, "attachments"]): return Answer(new AttachmentInfo { Id = $"a{++_uploads}" }, Json.AttachmentInfo);
            case ("GET", ["commands"]):
                return Answer(new CommandList { Commands = [new CommandInfo { Name = "new" }, new CommandInfo { Name = "compact", Description = "Makes room" }] }, Json.CommandList);
            case ("POST", ["commands", var command]):
                if (command == "think")
                    Thinks = body.Contains("\"on\"");
                return Answer(new CommandResult
                {
                    Command = command, Message = "Made room.", State = body.Contains("\"on\""),
                    Compaction = new CompactionResult { Compacted = true, Summary = "What was said" },
                }, Json.CommandResult);

            default: return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
    }

    private HttpResponseMessage Follow(string log, long after)
    {
        var pipe = new Pipe();
        foreach (var (_, text) in Of(_logs, log).Where(f => f.Seq > after))
            Write(pipe.Writer, text);
        Of(_readers, log).Add(pipe.Writer);
        return new HttpResponseMessage { Content = new StreamContent(pipe.Reader.AsStream()) };
    }

    private static HttpResponseMessage Stream(HarnessFrame frame) =>
        new() { Content = new StringContent($"event: {frame.Type}\ndata: {JsonSerializer.Serialize(frame, frame.GetType(), Json)}\n\n") };

    private static HttpResponseMessage Answer<T>(T value, JsonTypeInfo<T> type) => new() { Content = new StringContent(JsonSerializer.Serialize(value, type)) };

    // A write completes at once: no test writes near what a pipe holds.
    private static void Write(PipeWriter writer, string text) => _ = writer.WriteAsync(Encoding.UTF8.GetBytes(text));

    private static List<T> Of<T>(Dictionary<string, List<T>> of, string log) => of.TryGetValue(log, out var list) ? list : of[log] = [];
}

/// <summary>A client of the adapter, which writes lines and reads those that come.</summary>
internal sealed class FakeClient : IAsyncDisposable
{
    private readonly Pipe _in = new();
    private readonly Pipe _out = new();
    private readonly CancellationTokenSource _stopping = new();
    private readonly StreamReader _reader;
    private readonly Task _served;

    public FakeHarness Harness { get; } = new();

    /// <param name="made">Makes the agent, when it is not the one for a client of any kind.</param>
    public FakeClient(Func<PersonHarness, Connection, CancellationToken, IAgent>? made = null)
    {
        var harness = new PersonHarness(new HarnessClient(new HttpClient(Harness) { BaseAddress = new Uri("http://harness/") }), "local", "me", "Me");
        var connection = new Connection(new LineLink(_in.Reader.AsStream(), _out.Writer.AsStream()));
        var agent = made?.Invoke(harness, connection, _stopping.Token) ?? new AcpAgent(harness, connection, "local", "/home/me", _stopping.Token);
        _reader = new StreamReader(_out.Reader.AsStream());
        _served = Task.WhenAll(agent.FollowAsync(), connection.ReadAsync(agent, _stopping.Token));
    }

    public void Write(string line) => _ = _in.Writer.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"));

    public void Request(int id, string method, string parameters) =>
        Write($$"""{"jsonrpc":"2.0","id":{{id}},"method":"{{method}}","params":{{parameters}}}""");

    /// <summary>Reads on to the line that holds <paramref name="part"/>, and gives every line it read.</summary>
    public async Task<List<string>> UntilAsync(string part)
    {
        var lines = new List<string>();
        while (await _reader.ReadLineAsync(TestContextToken) is { } line)
        {
            lines.Add(line);
            if (line.Contains(part, StringComparison.Ordinal))
                return lines;
        }

        throw new InvalidOperationException($"The adapter ended without {part}. It wrote:\n{string.Join('\n', lines)}");
    }

    /// <summary>The next change the adapter asked of the harness.</summary>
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
        (await ChangeAsync()).Call.Should().Be("POST /people/me/conversations");
    }

    // Ends a test that waits for what never comes; no assertion rests on how long it is.
    private CancellationToken TestContextToken { get; } = new CancellationTokenSource(TimeSpan.FromSeconds(30)).Token;

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        try
        {
            await _served;
        }
        catch (OperationCanceledException)
        {
        }
    }
}
