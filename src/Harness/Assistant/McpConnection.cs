using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;

using Microsoft.Extensions.Logging;

using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Agent.Mcp;
using TheKrystalShip.Harness.Tools;

namespace TheKrystalShip.Harness.Assistant;

/// <summary>The HTTP client the harness reaches agents' MCP servers with; a host and its tests give it the route to them.</summary>
internal sealed class AgentHttp(HttpClient client)
{
    public HttpClient Client { get; } = client;
}

/// <summary>A question a tool put to the person, as the server's answer carried it.</summary>
/// <param name="InputKey">The key of the input request, which the answer goes back under.</param>
/// <param name="Request">The elicitation.</param>
/// <param name="RequestState">The server's sealed state, which goes back with the answer.</param>
internal sealed record CapturedQuestion(string InputKey, ElicitRequestParams Request, string? RequestState);

/// <summary>
/// What one request over a shared connection is made as. The connection holds no person: each request names the headers it
/// carries, the session that answers a permission ask during it, and where a question a tool puts is left.
/// </summary>
/// <remarks>
/// A scope is set for the duration of one call (<see cref="AgentLink.RunAsync{T}"/>) and read where the SDK's client, which
/// has no per-request seams of its own, reaches the wire (<see cref="HeadersHandler"/>), answers an elicitation, or sees a
/// result (<see cref="QuestionEndsCallTransport"/>). It flows with the call's own asynchronous work and nowhere else, so
/// concurrent calls of different people never see each other's.
/// </remarks>
internal sealed class CallScope(
    IReadOnlyDictionary<string, string> headers, IAgentCallSession? session = null, string? progressToken = null,
    Func<CancellationToken, Task<IReadOnlyDictionary<string, string>>>? later = null)
{
    private int _sent;

    /// <summary>The <c>progressToken</c> a call's progress notifications name.</summary>
    public static string ProgressTokenOf(string callId) => "progress-" + callId;

    /// <summary>
    /// The headers of the scope's next request. Never logged. A call is more than one request when a person answers in it, and by then
    /// what its first one carried can have stopped holding, so each after that asks for headers again.
    /// </summary>
    /// <exception cref="AgentRefusedException">The agent's header source refused, or could not be asked.</exception>
    public Task<IReadOnlyDictionary<string, string>> HeadersAsync(CancellationToken cancellationToken) =>
        Interlocked.Exchange(ref _sent, 1) == 0 || later is null ? Task.FromResult(headers) : later(cancellationToken);

    /// <summary>The call's session: it answers a permission ask and shows progress. Null for a call nobody watches.</summary>
    public IAgentCallSession? Session { get; } = session;

    /// <summary>The <c>progressToken</c> the call's progress notifications name.</summary>
    public string? ProgressToken { get; } = progressToken;

    /// <summary>The question the call ended on, when it did.</summary>
    public CapturedQuestion? Question { get; internal set; }

    /// <summary>What the server asked that the chat cannot put to a person, which the call ended on instead; the model reads it.</summary>
    public string? Unsupported { get; internal set; }
}

/// <summary>
/// One connection to an agent's MCP server, shared by every call to it. Stateless Streamable HTTP means the connection holds
/// no person, so the first call's discovery serves them all and each request carries its own headers.
/// </summary>
internal sealed class AgentLink : IAsyncDisposable
{
    private static readonly AsyncLocal<CallScope?> Ambient = new();

    private static readonly JsonTypeInfo<ProgressNotificationParams> ProgressInfo =
        (JsonTypeInfo<ProgressNotificationParams>)McpJsonUtilities.DefaultOptions.GetTypeInfo(typeof(ProgressNotificationParams));

    private readonly HttpClient _http;
    private readonly QuestionEndsCallTransport _transport;

    private AgentLink(HttpClient http, QuestionEndsCallTransport transport, McpClient client)
    {
        _http = http;
        _transport = transport;
        Client = client;
    }

    /// <summary>The connection.</summary>
    public McpClient Client { get; }

    /// <summary>Whether the connection has closed and a call needs a new one.</summary>
    public bool Closed => Client.Completion.IsCompleted;

    /// <summary>Why the closed connection closed, as the transport reported it.</summary>
    public async Task<string> ClosedBecauseAsync()
    {
        var details = await Client.Completion;
        return details.Exception?.Message
            ?? (details is HttpClientCompletionDetails { HttpStatusCode: { } status } ? $"HTTP {(int)status}" : "the transport ended without a reason");
    }

    /// <summary>
    /// Connects, over HTTP to the agent's <see cref="AgentOptions.Url"/> or by starting its <see cref="AgentOptions.Command"/>,
    /// and reads the server's capabilities with <paramref name="headers"/>, which the connection's own work then no longer
    /// holds on to. Connecting takes at most <paramref name="timeout"/>.
    /// </summary>
    public static async Task<AgentLink> ConnectAsync(
        AgentHttp agentHttp, string id, AgentOptions agent, IReadOnlyDictionary<string, string> headers, TimeSpan timeout,
        ILogger logger, CancellationToken cancellationToken, Action<string>? lookAgain = null)
    {
        var http = new HttpClient(new HeadersHandler(agentHttp.Client), disposeHandler: false);
        var transport = new QuestionEndsCallTransport(agent.IsProgram
            ? new StdioClientTransport(ProgramOf(id, agent, logger))
            : new HttpClientTransport(
                new HttpClientTransportOptions
                {
                    Endpoint = new Uri(agent.Url),
                    TransportMode = HttpTransportMode.StreamableHttp,
                    EnableStandaloneGetStream = false,
                },
                http,
                ownsHttpClient: false));

        AgentLink? link = null;
        var previous = Ambient.Value;
        Ambient.Value = new CallScope(headers);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bounded.CancelAfter(timeout);
        try
        {
            var client = await McpClient.CreateAsync(
                transport,
                new McpClientOptions
                {
                    ClientInfo = new Implementation { Name = "tks-assistant", Version = "1" },
                    Handlers = new McpClientHandlers
                    {
                        ElicitationHandler = (request, ct) => AnswerAsync(request, Ambient.Value?.Session, ct),
                        NotificationHandlers =
                        [
                            new(McpKeys.LookAgain, (_, _) =>
                            {
                                lookAgain?.Invoke(id);
                                return default;
                            }),
                        ],
                    },
                },
                cancellationToken: bounded.Token);
            link = new AgentLink(http, transport, client);
        }
        catch (OperationCanceledException) when (bounded.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"{id} did not answer within {timeout.TotalSeconds:0} seconds of being reached.");
        }
        catch (IOException ex) when (agent.IsProgram)
        {
            // The transport's own message names neither the program nor why; the reason is the start's.
            throw new IOException($"{agent.Command} did not start as an MCP server: {(ex.InnerException ?? ex).Message}", ex);
        }
        finally
        {
            Ambient.Value = previous;
            if (link is null)
                http.Dispose();
        }

        return link!;
    }

    // How the agent's program is started. Its environment is the harness's less the harness's own settings, which carry the
    // keys of the model server and the search providers, then the agent's own variables. A setting is named with the
    // configuration's "__" after its section; a name that begins with "__" is the session's (__GLX_VENDOR_LIBRARY_NAME), not one. What it writes to standard error is
    // its log, kept in the harness's.
    private static StdioClientTransportOptions ProgramOf(string id, AgentOptions agent, ILogger logger)
    {
        var environment = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var name in System.Environment.GetEnvironmentVariables().Keys.OfType<string>())
            if (name.IndexOf("__", 1, StringComparison.Ordinal) > 0 || name.StartsWith("ASPNETCORE_", StringComparison.OrdinalIgnoreCase))
                environment[name] = null;
        foreach (var (name, value) in agent.Environment)
            environment[name] = value;

        return new StdioClientTransportOptions
        {
            Name = id,
            Command = agent.Command,
            Arguments = [.. agent.Arguments],
            EnvironmentVariables = environment,
            WorkingDirectory = agent.WorkingDirectory.Length > 0 ? agent.WorkingDirectory : null,
            StandardErrorLines = line => logger.LogInformation("{Agent}: {Line}", id, line),
        };
    }

    /// <summary>Runs <paramref name="work"/> on the connection as <paramref name="scope"/>, and only as it.</summary>
    public async Task<T> RunAsync<T>(CallScope scope, Func<McpClient, Task<T>> work)
    {
        var previous = Ambient.Value;
        Ambient.Value = scope;

        // Every progress notification of the connection reaches each registration, so one takes only those naming its call's
        // token. Disposing it waits for the handlers running, so the call's progress is told before its result is.
        var progress = scope.ProgressToken is { } token && scope.Session is { } session
            ? Client.RegisterNotificationHandler(
                NotificationMethods.ProgressNotification,
                (notification, _) =>
                {
                    if (notification.Params?.Deserialize(ProgressInfo) is { } reported
                        && string.Equals(reported.ProgressToken.ToString(), token, StringComparison.Ordinal))
                        session.Progress(TextOf(reported.Progress));
                    return default;
                })
            : null;
        try
        {
            return await work(Client);
        }
        finally
        {
            if (progress is not null)
                await progress.DisposeAsync();
            _transport.Forget(scope);
            Ambient.Value = previous;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Client.DisposeAsync();
        _http.Dispose();
    }

    // An ask the harness answers: the rules or the person decide. With nobody to ask (an undo) it is refused.
    private static async ValueTask<ElicitResult> AnswerAsync(ElicitRequestParams? request, IAgentCallSession? session, CancellationToken cancellationToken)
    {
        if (request?.Meta?[McpKeys.Permission] is not { } node
            || JsonSerializer.Deserialize(node, AgentMcpJsonContext.Default.PermissionAskPost) is not { } ask)
            return new ElicitResult { Action = "decline" };

        var reply = session is null ? PermissionReplies.Reject : await session.AskAsync(ask, cancellationToken);
        return new ElicitResult
        {
            Action = "accept",
            Content = new Dictionary<string, JsonElement>
            {
                [McpKeys.ReplyProperty] = JsonSerializer.SerializeToElement(reply, AgentMcpJsonContext.Default.String),
            },
        };
    }

    private static string TextOf(ProgressNotificationValue progress) =>
        progress.Message is { Length: > 0 } message
            ? message
            : progress.Total is { } total
                ? $"{progress.Progress:0.##} of {total:0.##}"
                : $"{progress.Progress:0.##}";

    /// <summary>The scope of the call in progress on this flow of work, if any.</summary>
    internal static CallScope? Current => Ambient.Value;

    /// <summary>
    /// Puts the headers of the call's scope on each request. A request made outside any scope is refused rather than sent
    /// without them, or with another call's.
    /// </summary>
    private sealed class HeadersHandler(HttpClient inner) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Ambient.Value is not { } scope)
                throw new InvalidOperationException("A request to an agent's server is made inside a call's scope.");

            // The client the SDK holds has sent this message; the route's own client sends its copy.
            var forwarded = new HttpRequestMessage(request.Method, request.RequestUri)
            {
                Content = request.Content,
                Version = request.Version,
                VersionPolicy = request.VersionPolicy,
            };
            foreach (var header in request.Headers)
                forwarded.Headers.TryAddWithoutValidation(header.Key, header.Value);
            foreach (var (name, value) in await scope.HeadersAsync(cancellationToken))
            {
                forwarded.Headers.Remove(name);
                forwarded.Headers.TryAddWithoutValidation(name, value);
            }
            return await inner.SendAsync(forwarded, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
    }
}

/// <summary>
/// The harness's connections to the agents' servers: one for each agent, opened by the first call that needs it and
/// reopened when it has closed. An agent that is a program has exited when its connection has, and reopening starts it again.
/// </summary>
internal sealed class AgentLinks(
    AgentHttp http, AgentHeaders headers, Microsoft.Extensions.Options.IOptions<AssistantOptions> options,
    ILogger<AgentLinks> logger) : IAsyncDisposable
{
    private readonly Dictionary<string, AgentLink> _links = new(StringComparer.Ordinal);

    // One gate for each agent, so an agent slow to answer holds up only the calls that need it.
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _opening = new(StringComparer.Ordinal);

    /// <summary>Raised with an agent's id when its program says that something it told the progress of has changed.</summary>
    public event Action<string>? LookAgain;

    /// <summary>
    /// The agent's shared connection, connected with the headers of a call that acts for nobody when there is none open.
    /// </summary>
    /// <exception cref="AgentRefusedException">The agent's header source refused, or could not be asked.</exception>
    /// <exception cref="TimeoutException">The agent did not answer within <see cref="AssistantOptions.ConnectTimeout"/>.</exception>
    public async Task<AgentLink> LinkAsync(string agent, CancellationToken cancellationToken)
    {
        var gate = _opening.GetOrAdd(agent, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            AgentLink? open;
            lock (_links)
                if (_links.TryGetValue(agent, out open) && !open.Closed)
                    return open;

            if (open is not null)
            {
                // A link is replaced only for a reason it can state: the server ended the session, the transport failed or
                // the program exited.
                logger.LogWarning("The connection to {Agent} had closed ({Reason}); opening another", agent, await open.ClosedBecauseAsync());
                await open.DisposeAsync();
            }

            var opened = await ConnectAsync(agent, await headers.ForAgentAsync(agent, cancellationToken), cancellationToken);
            lock (_links)
                _links[agent] = opened;
            return opened;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>The agent's shared connection while it is open; none is opened.</summary>
    public AgentLink? Open(string agent)
    {
        lock (_links)
            return _links.TryGetValue(agent, out var open) && !open.Closed ? open : null;
    }

    /// <summary>A connection of its own, for reading a definition: its capabilities are those the server has now.</summary>
    public Task<AgentLink> ConnectAsync(string agent, IReadOnlyDictionary<string, string> agentHeaders, CancellationToken cancellationToken) =>
        AgentLink.ConnectAsync(http, agent, options.Value.Agents[agent], agentHeaders, options.Value.ConnectTimeout, logger, cancellationToken, who => LookAgain?.Invoke(who));

    public async ValueTask DisposeAsync()
    {
        List<AgentLink> links;
        lock (_links)
        {
            links = [.. _links.Values];
            _links.Clear();
        }
        foreach (var link in links)
            await link.DisposeAsync();
        foreach (var gate in _opening.Values)
            gate.Dispose();
    }
}

/// <summary>
/// Ends a call on a question a tool put to the person. A tool that asks an elicitation without
/// <c>com.thekrystalship/permission</c> is putting a question, which waits for the person's next message, maybe much later;
/// the SDK's client answers an input-required result at once through its elicitation handler, which cannot wait. This
/// transport reads the server's answer first: a result whose one input request is such a question is left, with the server's
/// sealed request state, in the <see cref="CallScope"/> of the call that sent the request, and the caller is given an error
/// to end the call on. The harness sends the call again when the person has answered, with the state and the answers.
/// A form the chat cannot show (several inputs at once, an input that is not an elicitation) ends the call on an error that
/// says so, in <see cref="CallScope.Unsupported"/>. A permission ask, and every other message, passes untouched.
/// </summary>
internal sealed class QuestionEndsCallTransport(IClientTransport inner) : IClientTransport
{
    /// <summary>The message of the error a call ends on once its question is left.</summary>
    public const string Marker = "tks-assistant:question";

    private static readonly JsonTypeInfo<InputRequiredResult> InputRequired =
        (JsonTypeInfo<InputRequiredResult>)McpJsonUtilities.DefaultOptions.GetTypeInfo(typeof(InputRequiredResult));

    // The scope each request in flight was sent under, by the request's id, so its answer finds the call it belongs to.
    private readonly ConcurrentDictionary<RequestId, CallScope> _sent = new();

    public string Name => inner.Name;

    public async Task<ITransport> ConnectAsync(CancellationToken cancellationToken = default) =>
        new Reading(await inner.ConnectAsync(cancellationToken), this);

    /// <summary>Drops the requests a call left without an answer.</summary>
    public void Forget(CallScope scope)
    {
        foreach (var sent in _sent.Where(s => ReferenceEquals(s.Value, scope)))
            _sent.TryRemove(sent.Key, out _);
    }

    private sealed class Reading : ITransport
    {
        private readonly ITransport _inner;
        private readonly QuestionEndsCallTransport _owner;
        private readonly Channel<JsonRpcMessage> _channel = Channel.CreateUnbounded<JsonRpcMessage>();
        private readonly Task _pump;

        public Reading(ITransport inner, QuestionEndsCallTransport owner)
        {
            _inner = inner;
            _owner = owner;
            _pump = Task.Run(PumpAsync);
        }

        public string? SessionId => _inner.SessionId;

        public ChannelReader<JsonRpcMessage> MessageReader => _channel.Reader;

        public Task SendMessageAsync(JsonRpcMessage message, CancellationToken cancellationToken = default)
        {
            if (message is JsonRpcRequest request && AgentLink.Current is { } scope)
                _owner._sent[request.Id] = scope;
            return _inner.SendMessageAsync(message, cancellationToken);
        }

        public async ValueTask DisposeAsync()
        {
            await _inner.DisposeAsync();
            await _pump.ConfigureAwait(false);
        }

        private async Task PumpAsync()
        {
            try
            {
                await foreach (var message in _inner.MessageReader.ReadAllAsync())
                    await _channel.Writer.WriteAsync(Read(message));
                _channel.Writer.TryComplete();
            }
            catch (Exception ex)
            {
                _channel.Writer.TryComplete(ex);
            }
        }

        // A result is the answer to the request of its id, which names the call it ends.
        private JsonRpcMessage Read(JsonRpcMessage message)
        {
            if (message is not JsonRpcResponse { Result: JsonObject result } response
                || !_owner._sent.TryRemove(response.Id, out var scope)
                || result["resultType"]?.GetValue<string>() != "input_required"
                || JsonSerializer.Deserialize(result, InputRequired) is not { InputRequests: { } requests } required
                || requests.Values.Any(r => r.ElicitationParams?.Meta?[McpKeys.Permission] is not null))
                return message;

            if (requests.Count != 1 || requests.Single() is not { Value.ElicitationParams: { } elicitation } entry)
            {
                scope.Unsupported = requests.Count == 1
                    ? "The tool asked for input the chat cannot put to a person."
                    : $"The tool asked {requests.Count} questions at once, which the chat cannot put to a person.";
                return new JsonRpcError
                {
                    Id = response.Id,
                    Error = new JsonRpcErrorDetail { Code = (int)McpErrorCode.InternalError, Message = Marker },
                    Context = response.Context,
                };
            }

            scope.Question = new CapturedQuestion(entry.Key, elicitation, required.RequestState);
            return new JsonRpcError
            {
                Id = response.Id,
                Error = new JsonRpcErrorDetail { Code = (int)McpErrorCode.InternalError, Message = Marker },
                Context = response.Context,
            };
        }
    }
}
