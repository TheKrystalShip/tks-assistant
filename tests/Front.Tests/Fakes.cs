using System.IO.Pipelines;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Assistant.Front.Identity;
using TheKrystalShip.Assistant.Front.Harness;
using TheKrystalShip.Assistant.Front.Relay;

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
/// The identity provider as the front meets it: it exchanges the site tokens it was given for <c>assistant</c> tokens, and
/// refuses any other. It holds the clock the tests move, and counts what it was asked.
/// </summary>
internal sealed class FakeAuth(FakeTimeProvider clock) : HttpMessageHandler
{
    private readonly Dictionary<string, SiteToken> _site = [];

    /// <summary>The actions an <c>assistant</c> token lists for a person.</summary>
    public Func<string, string[]> AssistantActions { get; set; } = _ => [];

    /// <summary>How long an <c>assistant</c> token lives.</summary>
    public TimeSpan Lifetime { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>A status the provider answers every exchange with, when set (500 is unavailable).</summary>
    public int? Fails { get; set; }

    public int Exchanges { get; private set; }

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
        Exchanges++;
        LastAuthorization = request.Headers.Authorization?.ToString();
        LastForm = (await request.Content!.ReadAsStringAsync(cancellationToken)).Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2)).ToDictionary(p => Uri.UnescapeDataString(p[0]), p => Uri.UnescapeDataString(p[1]));
        var presented = LastForm["subject_token"];
        Presented.Add(presented);

        if (Fails is { } status)
            return Error(status, status >= 500 ? "temporarily_unavailable" : "invalid_client");
        if (!_site.TryGetValue(presented, out var site) || site.Expires <= clock.GetUtcNow())
            return Error(400, "invalid_grant");

        var assistant = Jwt(site.Subject, clock.GetUtcNow() + Lifetime, AssistantActions(site.Subject));
        return Json(new ExchangeAnswer { AccessToken = assistant, ExpiresIn = (long)Lifetime.TotalSeconds, SubjectAudience = site.Audience });
    }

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
internal sealed record HarnessCall(string Method, string Path, string? Agent, string? Authorization, string Body, string? Operator = null, string? ContentType = null, string? Vocabulary = null, string? Continues = null)
{
    public string PathOnly => Path.Split('?')[0];
}

/// <summary>
/// The harness as the front meets it, scripted: it records every request, answers grants and agents from state the test sets,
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

    public GrantState Grant { get; set; } = new();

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
            request.Headers.TryGetValues(HarnessRoutes.VoiceContinuesHeader, out var continues) ? continues.Single() : null);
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

        if (segments is ["grants", _])
        {
            if (call.Method == "PUT")
                Grant = new GrantState { Active = true, StartedAt = DateTimeOffset.UnixEpoch.AddYears(60) };
            return Json(JsonSerializer.Serialize(Grant, AgentContractsJsonContext.Default.GrantState));
        }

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

/// <summary>The front on a test server, with a fake identity provider and a fake harness behind it.</summary>
internal sealed class FrontFixture : IAsyncDisposable
{
    public const string GalleyAudience = "galley-api";
    public const string KgsmAudience = "kgsm-cluster";
    public const string GalleyOrigin = "https://galley.test";
    public const string KgsmOrigin = "https://kgsm.test";

    private readonly WebApplication _app;

    public FrontFixture(
        IReadOnlyDictionary<string, string?>? settings = null, Action<WebApplicationBuilder>? configure = null, FakeHarness? harness = null)
    {
        Harness = harness ?? new FakeHarness();
        Root = Path.Combine(Path.GetTempPath(), "front-" + Guid.NewGuid().ToString("N"));
        Auth = new FakeAuth(Clock);
        var configuration = new Dictionary<string, string?>
        {
            ["Front:Harness:Address"] = "http://harness.test",
            ["Front:Harness:Key"] = "front-key",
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
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            builder.Logging.AddProvider(Logs);
            builder.Configuration.AddInMemoryCollection(configuration);

            builder.Services.RemoveAll<TimeProvider>();
            builder.Services.AddSingleton<TimeProvider>(Clock);
            builder.Services.RemoveAll<HarnessClient>();
            builder.Services.AddSingleton(provider => new HarnessClient(
                new HttpClient(Harness) { BaseAddress = new Uri("http://harness.test") }, provider.GetRequiredService<IOptions<FrontOptions>>()));
            builder.Services.RemoveAll<AuthClient>();
            builder.Services.AddSingleton(provider => new AuthClient(new HttpClient(Auth), provider.GetRequiredService<IOptions<FrontOptions>>()));
            configure?.Invoke(builder);
        });
        _app.StartAsync().GetAwaiter().GetResult();
    }

    public string Root { get; }

    public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));

    public FakeAuth Auth { get; }

    public FakeHarness Harness { get; }

    public CapturedLogs Logs { get; } = new();

    public IServiceProvider Services => _app.Services;

    /// <summary>A client of the front that presents <paramref name="site"/> as its bearer token.</summary>
    public HttpClient Client(SiteToken? site = null, string? origin = null)
    {
        var client = _app.GetTestClient();
        if (site is not null)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", site.Token);
        if (origin is not null)
            client.DefaultRequestHeaders.Add("Origin", origin);
        return client;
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
