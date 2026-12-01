using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;

using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

using TheKrystalShip.Agent.Mcp;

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
/// Where a connection leaves a question a tool put to the person. The SDK's client answers an input-required result itself
/// with its elicitation handler, which can only answer at once; a question waits for the person's next message, maybe much
/// later, so the harness keeps the server's state and sends the call again then.
/// </summary>
internal sealed class QuestionCatch
{
    public const string Marker = "tks-assistant:question";

    /// <summary>The question the server put, when the call ended on one.</summary>
    public CapturedQuestion? Question { get; set; }
}

/// <summary>
/// Opens connections to an agent's MCP server: stateless Streamable HTTP, the bearer given, and the answer to every
/// elicitation in the handlers given.
/// </summary>
internal static class McpConnection
{
    public static async Task<McpClient> OpenAsync(
        AgentHttp http, AgentOptions agent, string token, McpClientHandlers? handlers, QuestionCatch? questions,
        CancellationToken cancellationToken)
    {
        IClientTransport transport = new HttpClientTransport(
            new HttpClientTransportOptions
            {
                Endpoint = new Uri(agent.Url),
                TransportMode = HttpTransportMode.StreamableHttp,
                EnableStandaloneGetStream = false,
                AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + token },
            },
            http.Client,
            ownsHttpClient: false);
        if (questions is not null)
            transport = new QuestionTransport(transport, questions);

        return await McpClient.CreateAsync(
            transport,
            new McpClientOptions
            {
                ClientInfo = new Implementation { Name = "tks-assistant", Version = "1" },
                Handlers = handlers ?? new McpClientHandlers(),
            },
            cancellationToken: cancellationToken);
    }
}

/// <summary>
/// A transport that turns a result asking the person a question into an error the caller reads, after leaving the
/// question and its state in a <see cref="QuestionCatch"/>. A permission ask, and every other message, passes untouched.
/// </summary>
internal sealed class QuestionTransport(IClientTransport inner, QuestionCatch questions) : IClientTransport
{
    private static readonly JsonTypeInfo<InputRequiredResult> InputRequired =
        (JsonTypeInfo<InputRequiredResult>)McpJsonUtilities.DefaultOptions.GetTypeInfo(typeof(InputRequiredResult));

    public string Name => inner.Name;

    public async Task<ITransport> ConnectAsync(CancellationToken cancellationToken = default) =>
        new Catching(await inner.ConnectAsync(cancellationToken), questions);

    private sealed class Catching : ITransport
    {
        private readonly ITransport _inner;
        private readonly QuestionCatch _questions;
        private readonly Channel<JsonRpcMessage> _channel = Channel.CreateUnbounded<JsonRpcMessage>();
        private readonly Task _pump;

        public Catching(ITransport inner, QuestionCatch questions)
        {
            _inner = inner;
            _questions = questions;
            _pump = Task.Run(PumpAsync);
        }

        public string? SessionId => _inner.SessionId;

        public ChannelReader<JsonRpcMessage> MessageReader => _channel.Reader;

        public Task SendMessageAsync(JsonRpcMessage message, CancellationToken cancellationToken = default) =>
            _inner.SendMessageAsync(message, cancellationToken);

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
                    await _channel.Writer.WriteAsync(Caught(message));
                _channel.Writer.TryComplete();
            }
            catch (Exception ex)
            {
                _channel.Writer.TryComplete(ex);
            }
        }

        private JsonRpcMessage Caught(JsonRpcMessage message)
        {
            if (message is not JsonRpcResponse { Result: JsonObject result } response
                || result["resultType"]?.GetValue<string>() != "input_required"
                || JsonSerializer.Deserialize(result, InputRequired) is not { InputRequests: { Count: > 0 } requests } required)
                return message;

            foreach (var entry in requests)
            {
                var (key, request) = (entry.Key, entry.Value);
                if (request.ElicitationParams is not { } elicitation
                    || elicitation.Meta?[McpKeys.Permission] is not null)
                    return message;

                _questions.Question = new CapturedQuestion(key, elicitation, required.RequestState);
                return new JsonRpcError
                {
                    Id = response.Id,
                    Error = new JsonRpcErrorDetail { Code = (int)McpErrorCode.InternalError, Message = QuestionCatch.Marker },
                    Context = response.Context,
                };
            }

            return message;
        }
    }
}
