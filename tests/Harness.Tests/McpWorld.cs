extern alias Sample;

using System.Net;
using System.Text;
using System.Text.Json;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

using Sample::TheKrystalShip.Agent.Mcp.Sample;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Agent.Mcp.Testing;
using TheKrystalShip.Harness.Assistant;

using SampleProgram = Sample::Program;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// The header source the harness's MCP client asks: a call that acts for nobody carries the sample server's assistant
/// token, and a call as a person carries the sample's token for them. A test refuses a person, takes the source down, gives
/// the headers a time they hold until, or holds a question open to see how the harness orders its calls.
/// </summary>
internal sealed class FakeHeaderSource(AgentMcpHost<SampleProgram> server) : HttpMessageHandler
{
    /// <summary>The address the agent is configured with.</summary>
    public const string Address = "http://source.test/";

    private readonly Lock _gate = new();
    private readonly List<AgentHeadersRequest> _asked = [];
    private int _inFlight;

    /// <summary>The refusal each person is given, by subject.</summary>
    public Dictionary<string, AgentRefusal> Refused { get; } = new(StringComparer.Ordinal);

    /// <summary>The actions a person's token lists, by subject; the usual person's when they are not here.</summary>
    public Dictionary<string, IReadOnlyList<string>> Actions { get; } = new(StringComparer.Ordinal);

    /// <summary>Whether the source answers <c>503</c> to every question.</summary>
    public bool Down { get; set; }

    /// <summary>Whether nobody listens at the source's address, as while the front has not started.</summary>
    public bool Absent { get; set; }

    /// <summary>Until when the headers it answers hold; null asks for them again on every call.</summary>
    public DateTimeOffset? Until { get; set; }

    /// <summary>Held open until it completes, when set, by each question.</summary>
    public Func<AgentHeadersRequest, Task>? Gate { get; set; }

    /// <summary>How many questions ran at once, at most.</summary>
    public int MostAtOnce { get; private set; }

    /// <summary>Every question asked, in order.</summary>
    public IReadOnlyList<AgentHeadersRequest> Asked
    {
        get { lock (_gate) return [.. _asked]; }
    }

    /// <summary>A refusal that holds the person's work until their access is back, as an ended grant's does.</summary>
    public static AgentRefusal Ended { get; } = new()
    {
        Text = "The assistant no longer has access to the person's Recipes account. Tell them to sign in again, and that nothing was done.",
        Notice = "the assistant's access to your account has ended; sign in again and it goes on",
        Lasting = true,
    };

    /// <summary>A refusal that passes by itself.</summary>
    public static AgentRefusal Passing { get; } = new()
    {
        Text = "Recipes is busy, so nothing was done. Try again shortly.",
        Notice = "Recipes is busy",
        Lasting = false,
    };

    /// <summary>The person a bearer the source gave names: its token's <c>sub</c>, read without verifying it.</summary>
    public static string SubjectOf(string? bearer)
    {
        var payload = bearer!.Split('.')[1].Replace('-', '+').Replace('_', '/');
        payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
        return JsonSerializer.Deserialize(Convert.FromBase64String(payload), TokenJsonContext.Default.TokenSubject)!.Sub;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var asked = JsonSerializer.Deserialize(
            await request.Content!.ReadAsStringAsync(cancellationToken), AgentContractsJsonContext.Default.AgentHeadersRequest)!;
        lock (_gate)
        {
            _asked.Add(asked);
            MostAtOnce = Math.Max(MostAtOnce, ++_inFlight);
        }

        try
        {
            if (Gate is { } gate)
                await gate(asked);
            if (Absent)
                throw new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused");
            if (Down)
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);

            AgentHeadersAnswer answer;
            lock (_gate)
                answer = asked.Subject is { } subject && Refused.TryGetValue(subject, out var refusal)
                    ? new AgentHeadersAnswer { Refusal = refusal }
                    : new AgentHeadersAnswer
                    {
                        Headers = new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["Authorization"] = "Bearer " + (asked.Subject is { } person ? Actions.TryGetValue(person, out var held) ? server.PersonToken(person, held) : server.PersonToken(person) : server.AssistantToken()),
                        },
                        Until = Until,
                    };
            return new HttpResponseMessage
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(answer, AgentContractsJsonContext.Default.AgentHeadersAnswer), Encoding.UTF8, "application/json"),
            };
        }
        finally
        {
            lock (_gate)
                _inFlight--;
        }
    }
}

/// <summary>The claim of a token a test reads.</summary>
internal sealed record TokenSubject([property: System.Text.Json.Serialization.JsonPropertyName("sub")] string Sub);

[System.Text.Json.Serialization.JsonSerializable(typeof(TokenSubject))]
internal sealed partial class TokenJsonContext : System.Text.Json.Serialization.JsonSerializerContext;

/// <summary>Sees every request the harness sends the sample's server, and may change a response as it comes back.</summary>
internal sealed class WireTap : DelegatingHandler
{
    private readonly List<string> _bodies = [];
    private readonly List<(string Body, string? Bearer)> _sent = [];

    /// <summary>Changes what the server answered; null leaves it.</summary>
    public Func<string, string>? Respond { get; set; }

    /// <summary>Changes a request body as it leaves, as a faulty client would; null leaves it.</summary>
    public Func<string, string>? Rewrite { get; set; }

    /// <summary>Held, when set, before each request goes on, with its body; a test orders concurrent calls with it.</summary>
    public Func<string, Task>? Before { get; set; }

    public IReadOnlyList<string> Bodies
    {
        get { lock (_bodies) return [.. _bodies]; }
    }

    /// <summary>Every request's body with the bearer it carried.</summary>
    public IReadOnlyList<(string Body, string? Bearer)> Sent
    {
        get { lock (_bodies) return [.. _sent]; }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Content is { } content)
        {
            var body = await content.ReadAsStringAsync(cancellationToken);
            if (Rewrite is { } rewrite && rewrite(body) is var rewritten && !ReferenceEquals(rewritten, body))
            {
                body = rewritten;
                request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            }

            lock (_bodies)
            {
                _bodies.Add(body);
                _sent.Add((body, request.Headers.Authorization?.Parameter));
            }

            if (Before is { } before)
                await before(body);
        }

        var response = await base.SendAsync(request, cancellationToken);
        if (Respond is { } respond && response.Content.Headers.ContentType?.MediaType is { } type
            && type is "application/json" or "text/event-stream")
        {
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            var changed = respond(text);
            if (!ReferenceEquals(changed, text))
                response.Content = new StringContent(changed, Encoding.UTF8, type);
        }

        return response;
    }
}

/// <summary>
/// The harness, running a turn of the agent <c>sample</c> against the sample's MCP server in process, its calls taking their
/// headers from the source above.
/// </summary>
internal sealed class McpWorld : IAsyncDisposable
{
    public const string Subject = "user-1";

    private readonly bool _ownsServer = true;
    private readonly Action<IServiceCollection>? _harnessServices;
    private readonly IReadOnlyDictionary<string, string?>? _settings;

    /// <param name="settings">Settings of the harness's beside the fixture's own, such as <c>Harness:Tools:Defaults:monitor</c>.</param>
    /// <param name="sourceAbsent">Whether the harness starts before its header source: <see cref="FakeHeaderSource.Absent"/> from the first question on.</param>
    public McpWorld(
        Action<IServiceCollection>? serverServices = null, Action<IServiceCollection>? harnessServices = null,
        IReadOnlyDictionary<string, string?>? settings = null, bool sourceAbsent = false)
    {
        _harnessServices = harnessServices;
        _settings = settings;
        Server = new AgentMcpHost<SampleProgram>("sample", "sample", Subject, [SampleActions.Edit], serverServices);
        Source = new FakeHeaderSource(Server) { Absent = sourceAbsent };
        Tap = new WireTap();
        Harness = HarnessOver(null);
    }

    /// <summary>
    /// The harness started again over what <paramref name="previous"/> left: the same database, the same agent's server and
    /// header source, and nothing in memory. The earlier harness is left running, which a test that
    /// restarts it disposes itself.
    /// </summary>
    public McpWorld(McpWorld previous)
    {
        _ownsServer = false;
        _settings = previous._settings;
        Server = previous.Server;
        Source = previous.Source;
        Tap = new WireTap();
        Harness = HarnessOver(previous.Harness.Root);
    }

    private HarnessFixture HarnessOver(string? earlierRoot)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Assistant:Agents:sample:Name"] = "Recipes",
            ["Assistant:Agents:sample:Url"] = "http://localhost/mcp",
            ["Assistant:Agents:sample:HeaderSource"] = FakeHeaderSource.Address,

            // A test reads the definition and starts the work itself, so each happens when it says.
            ["Assistant:Background"] = "false",
        };
        foreach (var (key, value) in _settings ?? new Dictionary<string, string?>())
            settings[key] = value;
        if (earlierRoot is not null)
        {
            settings["Conversation:DatabasePath"] = Path.Combine(earlierRoot, "state.db");
        }

        return new HarnessFixture(
            settings,
            configure: builder =>
            {
                builder.Services.RemoveAll<HeaderSourceHttp>();
                builder.Services.AddSingleton(new HeaderSourceHttp(_ => new HttpClient(Source)));
                builder.Services.RemoveAll<AgentHttp>();
                builder.Services.AddSingleton(new AgentHttp(Server.Http(Tap)));
                _harnessServices?.Invoke(builder.Services);
            });
    }

    public AgentMcpHost<SampleProgram> Server { get; }

    public FakeHeaderSource Source { get; }

    public WireTap Tap { get; }

    public HarnessFixture Harness { get; }

    public SampleWorld Recipes => Server.Services.GetRequiredService<SampleWorld>();

    public AgentDefinitions Definitions => Harness.Services.GetRequiredService<AgentDefinitions>();

    internal AgentHeaders Headers => Harness.Services.GetRequiredService<AgentHeaders>();

    /// <summary>Reads the agent's definition, as the harness does at start.</summary>
    public async Task<string> ReadyAsync()
    {
        var info = await Definitions.ReadAsync("sample", CancellationToken.None);
        info.Problem.Should().BeNull();
        return info.ProfileHash!;
    }

    /// <summary>The source says the person's access is back, as the front does when it starts their grant again.</summary>
    public async Task ResumeAsync(string subject = Subject)
    {
        using var client = Client();
        (await client.PostAsync(HarnessRoutes.Resume(subject), null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    public Task<Turn> OpenTurnAsync(
        string? hash, string messageId = "m1", string prompt = "hello", string conversation = "c1", string subject = Subject, AcpTerms? terms = null,
        IReadOnlyList<string>? files = null, Func<AcpOpening, AcpOpening>? opened = null) =>
        Harness.OpenTurnAsync(hash, messageId, prompt, conversation, "sample", subject, terms, files, opened);

    /// <summary>A page of a person's that is told what happens to them.</summary>
    public Task<Page> FollowAsync(string subject = Subject) => Harness.FollowAsync(subject, "sample");

    /// <summary>The person answers an ask from somewhere that does not show its turn.</summary>
    public Task AnswerAskAsync(string turnId, string requestId, string reply, string? words = null, string subject = Subject) =>
        Harness.AnswerAskAsync(turnId, requestId, reply, words, subject: subject, agent: "sample");

    /// <summary>The person keeps a change, or takes it back.</summary>
    public Task<ConfirmationResolution> DecideAsync(HeldChange held, string decision, string subject = Subject, string? timeZone = null) =>
        Harness.DecideAsync(held.ConversationId, held.Confirmation.Handle, decision, subject, "sample", timeZone);

    public HttpClient Client() => Harness.Client("sample");

    public async ValueTask DisposeAsync()
    {
        await Harness.DisposeAsync();
        if (_ownsServer)
            Server.Dispose();
    }
}
