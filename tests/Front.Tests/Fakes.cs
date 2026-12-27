using System.IO.Pipelines;
using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Assistant.Front.Identity;
using TheKrystalShip.Assistant.Front.Harness;
using TheKrystalShip.Assistant.Front.Relay;
using TheKrystalShip.Hosting;

namespace TheKrystalShip.Assistant.Front.Tests;

/// <summary>The payload of a token the fake identity provider mints.</summary>
internal sealed record TokenPayload
{
    [JsonPropertyName("sub")] public string Sub { get; set; } = "";
    [JsonPropertyName("exp")] public long Exp { get; set; }
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("jti")] public string? Jti { get; set; }
    [JsonPropertyName("tks_actions")] public string[] Actions { get; set; } = [];
}

[JsonSerializable(typeof(TokenPayload))]
internal sealed partial class TestJsonContext : JsonSerializerContext;

/// <summary>A token as a person holds one for a product's site, as the fake provider recognises it.</summary>
internal sealed record SiteToken(string Token, string Subject, string Audience, string[] Actions, DateTimeOffset Expires);

/// <summary>
/// The identity provider as the front meets it: it exchanges the site tokens it was given for <c>assistant</c> tokens,
/// starts and renews grants from those, trades a grant for a product's token, and gives the assistant's own token for an
/// audience. It refuses anything else, holds the clock the tests move, and counts what it was asked.
/// </summary>
internal sealed class FakeAuth(FakeTimeProvider clock) : HttpMessageHandler
{
    private const string AccessTokenType = "urn:ietf:params:oauth:token-type:access_token";
    private const string RefreshTokenType = "urn:ietf:params:oauth:token-type:refresh_token";

    private readonly Lock _gate = new();
    private readonly Dictionary<string, SiteToken> _site = [];
    private readonly Dictionary<string, string> _assistant = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _live = new(StringComparer.Ordinal);
    private int _issued;
    private int _inFlight;

    /// <summary>The actions an <c>assistant</c> token lists for a person.</summary>
    public Func<string, string[]> AssistantActions { get; set; } = _ => [];

    /// <summary>How long an <c>assistant</c> token lives.</summary>
    public TimeSpan Lifetime { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>A status the provider answers every exchange with, when set (500 is unavailable).</summary>
    public int? Fails { get; set; }

    /// <summary>How many site tokens were exchanged.</summary>
    public int Exchanges { get; private set; }

    public int Starts { get; private set; }

    public int Renewals { get; private set; }

    public int ProductTokens { get; private set; }

    public int ClientTokens { get; private set; }

    /// <summary>The people whose grant is refused a product token as not entitled.</summary>
    public HashSet<string> NotEntitled { get; } = [];

    /// <summary>Held open until it completes, when set, by each grant request, with its <c>grant_type</c>.</summary>
    public Func<string, Task>? Gate { get; set; }

    /// <summary>How many grant requests ran at once, at most.</summary>
    public int MostAtOnce { get; private set; }

    /// <summary>The product token the provider gives a person for an audience: what a test expects a call to carry.</summary>
    public static string ProductToken(string subject, string audience, int n) => $"product-{audience}-{subject}-{n}";

    /// <summary>The assistant's own token for an audience.</summary>
    public static string ClientToken(string audience) => "client-" + audience;

    /// <summary>Ends a person's grant at the provider: every refresh token of theirs is refused from now on.</summary>
    public void End(string subject)
    {
        lock (_gate)
            foreach (var token in _live.Where(l => l.Value == subject).Select(l => l.Key).ToList())
                _live.Remove(token);
    }

    public List<string> Presented { get; } = [];

    public string? LastAuthorization { get; private set; }

    public Dictionary<string, string> LastForm { get; private set; } = [];

    /// <summary>Mints a site token for <paramref name="subject"/> that the provider will recognise.</summary>
    public SiteToken Site(string subject, string audience, string[]? actions = null, TimeSpan? lives = null, bool mayUse = true)
    {
        var application = audience == FrontFixture.GalleyAudience ? "galley" : audience == FrontFixture.KgsmAudience ? "kgsm" : null;
        if (mayUse && application is not null)
            actions = [.. actions ?? [], $"{application}:assistant.use"];
        var expires = clock.GetUtcNow() + (lives ?? TimeSpan.FromMinutes(5));
        var token = Jwt(subject, expires, actions ?? [], name: "Person " + subject, jti: _site.Count.ToString());
        var site = new SiteToken(token, subject, audience, actions ?? [], expires);
        _site[token] = site;
        return site;
    }

    public static string Jwt(string subject, DateTimeOffset expires, string[] actions, string? name = null, string? jti = null)
    {
        static string B64(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var payload = JsonSerializer.SerializeToUtf8Bytes(
            new TokenPayload { Sub = subject, Exp = expires.ToUnixTimeSeconds(), Name = name, Jti = jti, Actions = actions }, TestJsonContext.Default.TokenPayload);
        return $"{B64("""{"alg":"ES256","typ":"at+jwt"}"""u8.ToArray())}.{B64(payload)}.signature";
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var form = (await request.Content!.ReadAsStringAsync(cancellationToken)).Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2)).ToDictionary(p => Uri.UnescapeDataString(p[0].Replace('+', ' ')), p => Uri.UnescapeDataString(p[1].Replace('+', ' ')));
        if (form.GetValueOrDefault("subject_token_type") == AccessTokenType && !form.ContainsKey("requested_token_type"))
            return SiteExchange(request, form);
        if (Fails is { } status)
            return Error(status, status >= 500 ? "temporarily_unavailable" : "invalid_client");

        var grant = form.GetValueOrDefault("grant_type", "");
        lock (_gate)
            MostAtOnce = Math.Max(MostAtOnce, ++_inFlight);
        try
        {
            if (Gate is { } gate)
                await gate(grant);
            lock (_gate)
                return GrantAnswer(grant, form);
        }
        finally
        {
            lock (_gate)
                _inFlight--;
        }
    }

    private HttpResponseMessage SiteExchange(HttpRequestMessage request, Dictionary<string, string> form)
    {
        Exchanges++;
        LastAuthorization = request.Headers.Authorization?.ToString();
        LastForm = form;
        var presented = form["subject_token"];
        Presented.Add(presented);

        if (Fails is { } status)
            return Error(status, status >= 500 ? "temporarily_unavailable" : "invalid_client");
        if (!_site.TryGetValue(presented, out var site) || site.Expires <= clock.GetUtcNow())
            return Error(400, "invalid_grant");

        var assistant = Jwt(site.Subject, clock.GetUtcNow() + Lifetime, AssistantActions(site.Subject));
        lock (_gate)
            _assistant[assistant] = site.Subject;
        return Json(new ExchangeAnswer { AccessToken = assistant, ExpiresIn = (long)Lifetime.TotalSeconds, SubjectAudience = site.Audience });
    }

    private HttpResponseMessage GrantAnswer(string grant, Dictionary<string, string> form)
    {
        switch (grant)
        {
            case "client_credentials":
                ClientTokens++;
                return Grant(new GrantTokenAnswer { AccessToken = ClientToken(form["audience"]), ExpiresIn = 300 });
            case "refresh_token":
            {
                if (!_live.Remove(form["refresh_token"], out var who))
                    return Error(400, "invalid_grant");
                Renewals++;
                var next = "refresh-" + ++_issued;
                _live[next] = who;
                return Grant(new GrantTokenAnswer { AccessToken = "unused", RefreshToken = next, ExpiresIn = 300 });
            }
            default:
                if (form.GetValueOrDefault("subject_token_type") == RefreshTokenType)
                {
                    if (!_live.TryGetValue(form["subject_token"], out var subject))
                        return Error(400, "invalid_grant");
                    if (NotEntitled.Contains(subject))
                        return Error(400, "access_denied");
                    ProductTokens++;
                    return Grant(new GrantTokenAnswer { AccessToken = ProductToken(subject, form["audience"], ProductTokens), ExpiresIn = 300 });
                }

                if (!_assistant.TryGetValue(form["subject_token"], out var started))
                    return Error(400, "invalid_grant");
                Starts++;
                foreach (var older in _live.Where(l => l.Value == started).Select(l => l.Key).ToList())
                    _live.Remove(older);
                var refresh = "refresh-" + ++_issued;
                _live[refresh] = started;
                return Grant(new GrantTokenAnswer { AccessToken = refresh, ExpiresIn = 2_592_000 });
        }
    }

    /// <summary>An <c>assistant</c> token of <paramref name="subject"/>, as a sign-in would have given the front.</summary>
    public string AssistantToken(string subject)
    {
        var token = Jwt(subject, clock.GetUtcNow() + Lifetime, AssistantActions(subject), jti: Guid.NewGuid().ToString("N"));
        lock (_gate)
            _assistant[token] = subject;
        return token;
    }

    private static HttpResponseMessage Grant(GrantTokenAnswer answer) => new()
    {
        Content = new StringContent(JsonSerializer.Serialize(answer, AuthJsonContext.Default.GrantTokenAnswer), Encoding.UTF8, "application/json"),
    };

    private static HttpResponseMessage Json(ExchangeAnswer answer) => new()
    {
        Content = new StringContent(JsonSerializer.Serialize(answer, AuthJsonContext.Default.ExchangeAnswer), Encoding.UTF8, "application/json"),
    };

    private static HttpResponseMessage Error(int status, string code) => new((HttpStatusCode)status)
    {
        Content = new StringContent(
            JsonSerializer.Serialize(new OAuthErrorBody { Error = code }, AuthJsonContext.Default.OAuthErrorBody), Encoding.UTF8, "application/json"),
    };
}

/// <summary>One request the front made to the harness.</summary>
internal sealed record HarnessCall(string Method, string Path, string? Agent, string? Authorization, string Body, string? Operator = null, string? ContentType = null, string? Vocabulary = null, string? Continues = null, string? Muted = null)
{
    public string PathOnly => Path.Split('?')[0];
}

/// <summary>
/// The harness as the front meets it, scripted: it records every request, answers the agents from state the test sets,
/// answers a route a test taught it, and holds a person's event stream open for the test to write to.
/// </summary>
internal sealed class FakeHarness : HttpMessageHandler
{
    private readonly Lock _gate = new();
    private readonly List<HarnessCall> _calls = [];
    private readonly Dictionary<string, Func<HarnessCall, HttpResponseMessage>> _routes = [];
    private readonly Dictionary<string, Pipe> _events = [];

    private readonly List<Notice> _owed = [];
    private readonly HashSet<string> _told = [];


    /// <summary>When set, recording a notice as told is refused: the front told it and could not say so.</summary>
    public bool RefuseTold { get; set; }

    /// <summary>The harness owes the person this notice, until it is recorded told or <see cref="Settle"/>d.</summary>
    public void Owe(Notice notice)
    {
        lock (_gate)
            _owed.Add(notice);
    }

    /// <summary>The notice no longer needs telling.</summary>
    public void Settle(string noticeId)
    {
        lock (_gate)
            _owed.RemoveAll(n => n.Id == noticeId);
    }

    /// <summary>The ids of the notices recorded told.</summary>
    public IReadOnlyList<string> Told
    {
        get { lock (_gate) return [.. _told]; }
    }

    public string? ProfileHash { get; set; } = "hash";

    /// <summary>The kgsm agent's definition hash; the same as galley's unless set.</summary>
    public string? KgsmProfileHash { get; set; } = "hash";

    public IReadOnlyList<HarnessCall> Calls
    {
        get { lock (_gate) return [.. _calls]; }
    }

    /// <summary>Teaches the harness an answer to <c>METHOD path</c>, the path without its query.</summary>
    public void Answer(string method, string path, Func<HarnessCall, HttpResponseMessage> answer) => _routes[$"{method} {path}"] = answer;

    public void Answer(string method, string path, int status, string json = "{}") =>
        Answer(method, path, _ => new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(json, Encoding.UTF8, "application/json") });

    /// <summary>The pipe a person's event stream at the harness is written to; made the first time it is asked for.</summary>
    public Pipe EventsOf(string agent, string subject)
    {
        lock (_gate)
        {
            if (!_events.TryGetValue(agent + "/" + subject, out var pipe))
                _events[agent + "/" + subject] = pipe = new Pipe();
            return pipe;
        }
    }

    public async Task WriteAsync(string agent, string subject, HarnessFrame frame) =>
        await EventsOf(agent, subject).Writer.WriteAsync(Encoding.UTF8.GetBytes(SurfaceStream.Encode(frame)));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var call = new HarnessCall(
            request.Method.Method,
            request.RequestUri!.PathAndQuery,
            request.Headers.TryGetValues(HarnessClient.AgentHeader, out var agent) ? agent.Single() : null,
            request.Headers.Authorization?.ToString(),
            request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken),
            request.Headers.TryGetValues(HarnessRoutes.OperatorHeader, out var marked) ? marked.Single() : null,
            request.Content?.Headers.ContentType?.ToString(),
            request.Headers.TryGetValues(HarnessRoutes.SpeechVocabularyHeader, out var vocabulary) ? vocabulary.Single() : null,
            request.Headers.TryGetValues(HarnessRoutes.VoiceContinuesHeader, out var continues) ? continues.Single() : null,
            request.Headers.TryGetValues(HarnessRoutes.VoiceMutedHeader, out var muted) ? muted.Single() : null);
        lock (_gate)
            _calls.Add(call);

        if (_routes.TryGetValue($"{call.Method} {call.PathOnly}", out var taught))
            return taught(call);

        var segments = call.PathOnly.Split('/', StringSplitOptions.RemoveEmptyEntries);
        switch (call.Method, call.PathOnly)
        {
            case ("GET", "/agents"):
                return Json(JsonSerializer.Serialize(
                    new AgentList { Agents = [new AgentInfo { Id = "galley", Name = "Galley", ProfileHash = ProfileHash }, new AgentInfo { Id = "kgsm", Name = "KGSM", ProfileHash = KgsmProfileHash }] },
                    AgentContractsJsonContext.Default.AgentList));
        }

        if (segments is ["people", _, "resume"] && call.Method == "POST")
            return new HttpResponseMessage(HttpStatusCode.NoContent);

        if (segments is ["people", var owed, "notices"] && call.Method == "GET")
        {
            lock (_gate)
                return Json(JsonSerializer.Serialize(
                    new NoticeList { Notices = [.. _owed.Where(n => n.Subject == owed && n.Agent == call.Agent && !_told.Contains(n.Id))] },
                    AgentContractsJsonContext.Default.NoticeList));
        }

        if (segments is ["people", _, "notices", var noticeId, "told"] && call.Method == "PUT")
        {
            if (RefuseTold)
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            lock (_gate)
                _told.Add(noticeId);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }

        if (segments is ["people", var subject, "events"] && call.Agent is { } agentId)
        {
            var pipe = EventsOf(agentId, subject);
            return new HttpResponseMessage { Content = new StreamContent(pipe.Reader.AsStream()) { Headers = { ContentType = new MediaTypeHeaderValue("text/event-stream") } } };
        }

        return Json("{}");
    }

    private static HttpResponseMessage Json(string json) => new() { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}

/// <summary>A clock the tests move, which keeps the waits it was asked for.</summary>
internal sealed class WaitedClock(DateTimeOffset start) : FakeTimeProvider(start)
{
    private readonly List<TimeSpan> _waits = [];

    /// <summary>How long each timer was to wait, in the order they were made.</summary>
    public IReadOnlyList<TimeSpan> Waits
    {
        get { lock (_waits) return [.. _waits]; }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = base.CreateTimer(callback, state, dueTime, period);
        lock (_waits)
            _waits.Add(dueTime);
        return timer;
    }
}

/// <summary>
/// The front on a test server, with a fake identity provider and a fake harness behind it. One that is <c>listening</c> is served by
/// the program's own server on a socket in its root, whose stop waits for the requests that are open: for an hour, so a stop that ends
/// waited for none it should not have.
/// </summary>
internal sealed class FrontFixture : IAsyncDisposable
{
    public const string GalleyAudience = "galley-api";
    public const string KgsmAudience = "kgsm-cluster";
    public const string GalleyOrigin = "https://galley.test";
    public const string KgsmOrigin = "https://kgsm.test";

    private readonly WebApplication _app;
    private readonly string? _socket;

    public FrontFixture(
        IReadOnlyDictionary<string, string?>? settings = null, Action<WebApplicationBuilder>? configure = null, FakeHarness? harness = null,
        bool listening = false)
    {
        Harness = harness ?? new FakeHarness();
        Root = Path.Combine(Path.GetTempPath(), "front-" + Guid.NewGuid().ToString("N"));
        if (listening)
            _socket = Path.Combine(Directory.CreateDirectory(Root).FullName, "f.sock");
        Auth = new FakeAuth(Clock);
        var configuration = new Dictionary<string, string?>
        {
            ["Front:Harness:Address"] = "http://harness.test",
            ["Front:Auth:Address"] = "http://auth.test",
            ["Front:Auth:ClientSecret"] = "secret",
            ["Front:Agents:galley:Audience"] = GalleyAudience,
            ["Front:Agents:galley:Application"] = "galley",
            ["Front:Agents:galley:Origin"] = GalleyOrigin,
            ["Front:Agents:galley:ConversationPath"] = "/chat?c={conversationId}",
            ["Front:Agents:galley:SiteName"] = "Galley Site",
            ["Front:Agents:kgsm:Audience"] = KgsmAudience,
            ["Front:Agents:kgsm:Application"] = "kgsm",
            ["Front:Agents:kgsm:Origin"] = KgsmOrigin,
            ["Front:DataDirectory"] = Root,
            ["Front:PublicBaseUrl"] = "https://assistant.test",
        };
        foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
            configuration[key] = value;

        _app = FrontHost.Build([], builder =>
        {
            if (_socket is null)
                builder.WebHost.UseTestServer();
            else
                builder.WebHost.UseUrls("http://unix:" + _socket);
            builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromHours(1));
            builder.Logging.ClearProviders();
            builder.Logging.AddProvider(Logs);
            builder.Configuration.AddInMemoryCollection(configuration);

            builder.Services.RemoveAll<TimeProvider>();
            builder.Services.AddSingleton<TimeProvider>(Clock);
            builder.Services.RemoveAll<HarnessClient>();
            builder.Services.AddSingleton(new HarnessClient(new HttpClient(Harness) { BaseAddress = new Uri("http://harness.test") }));
            builder.Services.RemoveAll<AuthClient>();
            builder.Services.AddSingleton(provider => new AuthClient(new HttpClient(Auth), provider.GetRequiredService<IOptions<FrontOptions>>()));
            builder.Services.RemoveAll<GrantClient>();
            builder.Services.AddSingleton(provider => new GrantClient(new HttpClient(Auth), provider.GetRequiredService<IOptions<FrontOptions>>()));
            configure?.Invoke(builder);
        });
        _app.StartAsync().GetAwaiter().GetResult();
    }

    public string Root { get; }

    public WaitedClock Clock { get; } = new(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));

    public FakeAuth Auth { get; }

    public FakeHarness Harness { get; }

    public CapturedLogs Logs { get; } = new();

    public IServiceProvider Services => _app.Services;

    /// <summary>The front itself, as a host beside it (the header source) is built from.</summary>
    public WebApplication App => _app;

    /// <summary>A client of the front that presents <paramref name="site"/> as its bearer token.</summary>
    public HttpClient Client(SiteToken? site = null, string? origin = null)
    {
        var client = _socket is null ? _app.GetTestClient() : LocalAddress.Client("unix:" + _socket, Timeout.InfiniteTimeSpan);
        if (site is not null)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", site.Token);
        if (origin is not null)
            client.DefaultRequestHeaders.Add("Origin", origin);
        return client;
    }

    /// <summary>A page's websocket to the front.</summary>
    public Task<WebSocket> SocketAsync(string pathAndQuery, string? origin = null)
    {
        var client = _app.GetTestServer().CreateWebSocketClient();
        client.ConfigureRequest = request => request.Headers.Origin = origin;
        return client.ConnectAsync(new Uri("ws://front.test" + pathAndQuery), CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

/// <summary>Everything the front logged, so a test can see that no token was.</summary>
internal sealed class CapturedLogs : ILoggerProvider
{
    private readonly List<string> _lines = [];

    public IReadOnlyList<string> Lines
    {
        get { lock (_lines) return [.. _lines]; }
    }

    public ILogger CreateLogger(string categoryName) => new Capture(this);

    public void Dispose()
    {
    }

    private sealed class Capture(CapturedLogs logs) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (logs._lines)
                logs._lines.Add(formatter(state, exception) + (exception is null ? "" : " " + exception));
        }
    }
}
