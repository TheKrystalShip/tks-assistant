extern alias Sample;

using System.Net;
using System.Text;
using System.Text.Json;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

using Sample::TheKrystalShip.Agent.Mcp.Sample;

using TheKrystalShip.Agent.Mcp.Testing;
using TheKrystalShip.Harness.Assistant;

using SampleProgram = Sample::Program;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// The identity provider the harness's MCP client meets: it starts grants, renews them, trades them for product tokens
/// the sample's server accepts, and answers which agents a person holds. A test narrows what it grants, ends a grant, or holds
/// an exchange open to see how the harness orders its calls.
/// </summary>
internal sealed class FakeIdentity(AgentMcpHost<SampleProgram> server) : HttpMessageHandler
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, string> _live = new(StringComparer.Ordinal);
    private int _issued;
    private int _inFlight;

    /// <summary>The applications a person holds.</summary>
    public Func<string, IReadOnlyList<string>> Holds { get; set; } = _ => ["sample"];

    /// <summary>The people whose grant is refused a product token as not entitled.</summary>
    public HashSet<string> NotEntitled { get; } = [];

    /// <summary>Whether the provider refuses the assistant's own token, with which a definition is read.</summary>
    public bool RefuseDefinitions { get; set; }

    /// <summary>Held open until it completes, when set, by each request to <c>/token</c>.</summary>
    public Func<string, Task>? Gate { get; set; }

    /// <summary>How many requests to <c>/token</c> ran at once, at most.</summary>
    public int MostAtOnce { get; private set; }

    public int Starts { get; private set; }

    public int Renewals { get; private set; }

    public int ProductTokens { get; private set; }

    public int Definitions { get; private set; }

    /// <summary>Ends a person's grant at the provider: every refresh token of theirs is refused from now on.</summary>
    public void End(string subject)
    {
        lock (_gate)
            foreach (var token in _live.Where(l => l.Value == subject).Select(l => l.Key).ToList())
                _live.Remove(token);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path == "/assistant/entitlements")
        {
            var subject = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)).RootElement.GetProperty("subject").GetString()!;
            var held = string.Join(",", Holds(subject).Select(id => $$"""{"id":"{{id}}","name":"{{id}}","audience":"{{id}}","action":"{{id}}:assistant.use"}"""));
            return Json($$"""{"subject":"{{subject}}","applications":[{{held}}]}""");
        }

        var form = Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
        lock (_gate)
            MostAtOnce = Math.Max(MostAtOnce, ++_inFlight);
        try
        {
            if (Gate is { } gate)
                await gate(form.GetValueOrDefault("grant_type", ""));
            return Answer(form);
        }
        finally
        {
            lock (_gate)
                _inFlight--;
        }
    }

    private HttpResponseMessage Answer(Dictionary<string, string> form)
    {
        lock (_gate)
        {
            switch (form.GetValueOrDefault("grant_type"))
            {
                case "client_credentials":
                    if (RefuseDefinitions)
                        return Error("invalid_client");
                    Definitions++;
                    return Json($$"""{"access_token":"{{server.AssistantToken()}}","token_type":"Bearer","expires_in":300}""");

                case "refresh_token":
                {
                    var presented = form["refresh_token"];
                    if (!_live.Remove(presented, out var who))
                        return Error("invalid_grant");
                    Renewals++;
                    var next = "refresh-" + ++_issued;
                    _live[next] = who;
                    return Json($$"""{"access_token":"unused","token_type":"Bearer","expires_in":300,"refresh_token":"{{next}}"}""");
                }

                default:
                    if (form.GetValueOrDefault("subject_token_type") == "urn:ietf:params:oauth:token-type:refresh_token")
                    {
                        if (!_live.TryGetValue(form["subject_token"], out var subject))
                            return Error("invalid_grant");
                        if (NotEntitled.Contains(subject))
                            return Error("access_denied");
                        ProductTokens++;
                        return Json($$"""{"access_token":"{{server.PersonToken(subject)}}","issued_token_type":"urn:ietf:params:oauth:token-type:access_token","token_type":"Bearer","expires_in":300}""");
                    }

                    Starts++;
                    var started = SubjectOf(form["subject_token"]);
                    foreach (var older in _live.Where(l => l.Value == started).Select(l => l.Key).ToList())
                        _live.Remove(older);
                    var refresh = "refresh-" + ++_issued;
                    _live[refresh] = started;
                    return Json($$"""{"access_token":"{{refresh}}","issued_token_type":"urn:ietf:params:oauth:token-type:refresh_token","token_type":"N_A","expires_in":2592000}""");
            }
        }
    }

    private static string SubjectOf(string jwt)
    {
        var payload = jwt.Split('.')[1].Replace('-', '+').Replace('_', '/');
        payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
        return JsonDocument.Parse(Convert.FromBase64String(payload)).RootElement.GetProperty("sub").GetString()!;
    }

    private static Dictionary<string, string> Parse(string body) =>
        body.Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2))
            .ToDictionary(p => Uri.UnescapeDataString(p[0].Replace('+', ' ')), p => Uri.UnescapeDataString(p[1].Replace('+', ' ')));

    private static HttpResponseMessage Json(string body) =>
        new() { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Error(string error) =>
        new(HttpStatusCode.BadRequest) { Content = new StringContent($$"""{"error":"{{error}}"}""", Encoding.UTF8, "application/json") };
}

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
/// The harness, running a turn of the agent <c>sample</c> against the sample's MCP server in process, with the identity provider
/// above in place of tks-auth.
/// </summary>
internal sealed class McpWorld : IAsyncDisposable
{
    public const string Subject = "user-1";

    private readonly bool _ownsServer = true;
    private readonly Action<IServiceCollection>? _harnessServices;
    private readonly IReadOnlyDictionary<string, string?>? _settings;

    /// <param name="settings">Settings of the harness's beside the fixture's own, such as <c>Harness:Tools:Defaults:monitor</c>.</param>
    public McpWorld(
        Action<IServiceCollection>? serverServices = null, Action<IServiceCollection>? harnessServices = null,
        IReadOnlyDictionary<string, string?>? settings = null)
    {
        _harnessServices = harnessServices;
        _settings = settings;
        Server = new AgentMcpHost<SampleProgram>("sample", "sample", Subject, [SampleActions.Edit], serverServices);
        Identity = new FakeIdentity(Server);
        Tap = new WireTap();
        Harness = HarnessOver(null);
    }

    /// <summary>
    /// The harness started again over what <paramref name="previous"/> left: the same database and grants file, the same
    /// agent's server and identity provider, and nothing in memory. The earlier harness is left running, which a test that
    /// restarts it disposes itself.
    /// </summary>
    public McpWorld(McpWorld previous)
    {
        _ownsServer = false;
        _settings = previous._settings;
        Server = previous.Server;
        Identity = previous.Identity;
        Tap = new WireTap();
        Harness = HarnessOver(previous.Harness.Root);
    }

    private HarnessFixture HarnessOver(string? earlierRoot)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Assistant:Agents:sample:Name"] = "Recipes",
            ["Assistant:Agents:sample:Url"] = "http://localhost/mcp",
            ["Assistant:Agents:sample:Audience"] = "sample",
            ["Assistant:Agents:sample:Application"] = "sample",

            // A test reads the definition and starts the work itself, so each happens when it says.
            ["Assistant:Background"] = "false",
        };
        foreach (var (key, value) in _settings ?? new Dictionary<string, string?>())
            settings[key] = value;
        if (earlierRoot is not null)
        {
            settings["Conversation:DatabasePath"] = Path.Combine(earlierRoot, "state.db");
            settings["Assistant:GrantsPath"] = Path.Combine(earlierRoot, "grants.db");
        }

        return new HarnessFixture(
            settings,
            configure: builder =>
            {
                builder.Services.RemoveAll<AuthClient>();
                builder.Services.AddSingleton(provider => new AuthClient(new HttpClient(Identity), provider.GetRequiredService<IOptions<AssistantOptions>>()));
                builder.Services.RemoveAll<AgentHttp>();
                builder.Services.AddSingleton(new AgentHttp(Server.Http(Tap)));
                _harnessServices?.Invoke(builder.Services);
            });
    }

    public AgentMcpHost<SampleProgram> Server { get; }

    public FakeIdentity Identity { get; }

    public WireTap Tap { get; }

    public HarnessFixture Harness { get; }

    public SampleWorld Recipes => Server.Services.GetRequiredService<SampleWorld>();

    public AgentDefinitions Definitions => Harness.Services.GetRequiredService<AgentDefinitions>();

    internal GrantBook Grants => Harness.Services.GetRequiredService<GrantBook>();

    /// <summary>Reads the agent's definition and starts the person's grant, as a person's sign-in does.</summary>
    public async Task<string> ReadyAsync(string subject = Subject)
    {
        var info = await Definitions.ReadAsync("sample", CancellationToken.None);
        info.Problem.Should().BeNull();
        await Grants.StartAsync(subject, Server.PersonToken(subject), CancellationToken.None);
        return info.ProfileHash!;
    }

    public Task<SseStream> OpenTurnAsync(string? hash, string messageId = "m1", string prompt = "hello", Action<Agent.Contracts.TurnRequest>? shape = null) =>
        Harness.OpenTurnAsync(hash ?? "", messageId, prompt, "c1", shape: shape, agent: "sample");

    public HttpClient Client() => Harness.Client(HarnessFixture.KgsmKey, "sample");

    public async ValueTask DisposeAsync()
    {
        await Harness.DisposeAsync();
        if (_ownsServer)
            Server.Dispose();
    }
}
