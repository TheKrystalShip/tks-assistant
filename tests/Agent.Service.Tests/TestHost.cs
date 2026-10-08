using System.Collections.Concurrent;
using System.Net;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using NSubstitute;

using TheKrystalShip.Agent.Commands;
using TheKrystalShip.Agent.Confirmations;
using TheKrystalShip.Agent.Service.Commands;
using TheKrystalShip.Agent.Service.Conversations;
using TheKrystalShip.Agent.Service.Memory;
using TheKrystalShip.Agent.Service.Push;
using TheKrystalShip.Agent.Service.Speech;
using TheKrystalShip.Agent.Service.Turns;
using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;
using TheKrystalShip.WebPush;

namespace TheKrystalShip.Agent.Service.Tests;

/// <summary>
/// A host of the shared routes with the smallest seam that can stand behind them: who a caller is comes
/// from request headers, so a test names the person, the actions they hold and the room they speak in.
/// The stores are the real SQLite ones on a file of the test's own.
/// </summary>
internal sealed class TestHost : IAsyncDisposable
{
    public const string UserHeader = "X-Test-User";
    public const string ActionsHeader = "X-Test-Actions";
    public const string RoomHeader = "X-Test-Room";

    /// <summary>The action every baseline command needs here.</summary>
    public const string Chat = "test:chat";

    /// <summary>The action clearing a shared conversation needs here.</summary>
    public const string ClearShared = "test:clear-shared";

    /// <summary>The action the host's own command needs.</summary>
    public const string Extra = "test:extra";

    private readonly WebApplication _app;

    public TestHost(Action<IServiceCollection>? configure = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();

        var databasePath = Path.Combine(Path.GetTempPath(), $"agent-service-{Guid.NewGuid():N}", "state.db");
        builder.Services.Configure<ConversationOptions>(o => o.DatabasePath = databasePath);
        builder.Services.Configure<MemoryOptions>(_ => { });
        builder.Services.Configure<LlmBackendOptions>(o => o.Think = false);
        builder.Services.AddSingleton<IConversationStore, SqliteConversationStore>();
        builder.Services.AddSingleton<IMemoryStore, SqliteMemoryStore>();
        builder.Services.AddSingleton(Compactor);
        builder.Services.AddSingleton<IAssistantCallers>(Callers);
        builder.Services.AddSingleton<IAssistantToolOffer>(Tools);
        builder.Services.AddSingleton<IAssistantConversationEvents>(Events);

        var catalog = new ChatCommandCatalog(
        [
            .. BaselineCommands.All(Chat),
            new ChatCommand("echo", "Say it back", Extra, Mutates: false, Options: []),
            new ChatCommand("ghost", "Listed with nothing behind it", Chat, Mutates: false, Options: []),
        ]);
        builder.Services.AddAssistantCommands(catalog, commands => commands
            .AddBaseline(ClearShared)
            .Handle("echo", (run, _) => Task.FromResult(Results.Ok(new CommandResultDto(
                run.Command.Name, $"echo for {run.Caller.DisplayName}")))));

        builder.Services.AddAssistantPush<TestAction>();
        builder.Services.AddSingleton<IConfirmationPushHost<TestAction>>(Push);
        builder.Services.Configure<AssistantPushOptions>(o =>
        {
            o.PollSeconds = 3600;
            o.NotificationTag = "test-confirmation";
        });
        builder.Services.AddHttpClient<WebPushSender>().ConfigurePrimaryHttpMessageHandler(() => PushService);

        builder.Services.AddAssistantTurns();
        builder.Services.AddSingleton<IAssistantTurnRunner>(Runner);
        builder.Services.AddSingleton<IAssistantConfirmations>(Confirmations);

        configure?.Invoke(builder.Services);

        _app = builder.Build();
        _app.MapAssistantMemory();
        _app.MapAssistantCommands();
        _app.MapAssistantPush<TestAction>(_app);
        _app.MapAssistantTurns();
        _app.MapAssistantConversations();
        _app.MapAssistantConfirm();
        _app.MapAssistantSpeech();
        _app.StartAsync().GetAwaiter().GetResult();
    }

    public ScriptedRunner Runner { get; } = new();

    public TestConfirmations Confirmations { get; } = new();

    public IConversationCompactor Compactor { get; } = Substitute.For<IConversationCompactor>();

    public HeaderCallers Callers { get; } = new();

    public FixedToolOffer Tools { get; } = new();

    public RecordingEvents Events { get; } = new();

    public TestPushHost Push { get; } = new();

    public RecordingPushService PushService { get; } = new(HttpStatusCode.Created);

    public IServiceProvider Services => _app.Services;

    /// <summary>A client with nobody signed in.</summary>
    public HttpClient Anonymous() => _app.GetTestClient();

    /// <summary>A client signed in as <paramref name="user"/>, holding <paramref name="actions"/>.</summary>
    public HttpClient As(string user, string? room = null, params string[] actions)
    {
        var client = _app.GetTestClient();
        client.DefaultRequestHeaders.Add(UserHeader, user);
        client.DefaultRequestHeaders.Add(ActionsHeader, string.Join(',', actions.Length == 0 ? [Chat] : actions));
        if (room is not null)
            client.DefaultRequestHeaders.Add(RoomHeader, room);
        return client;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    /// <summary>The seam over the test's headers: a person is <c>web:{user}</c>, a room is <c>room:{room}</c>.</summary>
    public sealed class HeaderCallers : IAssistantCallers
    {
        /// <summary>Recorded stagers the host no longer lets act.</summary>
        public HashSet<string> Disabled { get; } = [];

        /// <summary>Whether a room keeps memories of its own, or none at all.</summary>
        public bool RoomsRemember { get; set; } = true;

        public AssistantCaller? Caller(HttpContext http)
        {
            var user = http.Request.Headers[UserHeader].ToString();
            if (string.IsNullOrEmpty(user))
                return null;

            var actions = http.Request.Headers[ActionsHeader].ToString()
                .Split(',', StringSplitOptions.RemoveEmptyEntries);
            return new AssistantCaller(user, "User " + user, actions);
        }

        public AssistantConversation Conversation(HttpContext http, AssistantCaller caller, string? chatId)
        {
            var chat = string.IsNullOrWhiteSpace(chatId) ? null : chatId.Trim();
            var room = http.Request.Headers[RoomHeader].ToString();
            if (!string.IsNullOrEmpty(room))
                return new AssistantConversation($"room:{room}", RoomsRemember ? $"room:{room}" : "", chat, Shared: true);

            return OwnChat(caller, chat);
        }

        public AssistantConversation OwnChat(AssistantCaller caller, string? chatId)
        {
            var chat = string.IsNullOrWhiteSpace(chatId) ? null : chatId.Trim();
            var key = chat is null ? ChatsOf(caller) : $"{ChatsOf(caller)}:{chat}";
            return new AssistantConversation(key, MemoryScope.OwnerOf(key), chat, Shared: false);
        }

        public string ChatsOf(AssistantCaller caller) => $"web:{caller.OwnerKey}";

        public ValueTask<Func<string, bool>> HeldAsync(AssistantCaller caller, CancellationToken ct)
        {
            var held = (string[])caller.Principal!;
            return ValueTask.FromResult<Func<string, bool>>(action => held.Contains(action));
        }

        public ValueTask<AssistantCaller?> ResolveRecordedAsync(ConfirmationStager stager, CancellationToken ct) =>
            ValueTask.FromResult(Disabled.Contains(stager.UserId)
                ? null
                : new AssistantCaller(stager.UserId, stager.DisplayName, new[] { Chat }));
    }

    public sealed class FixedToolOffer : IAssistantToolOffer
    {
        public Task<IReadOnlyList<ToolDto>> OfferedAsync(AssistantCaller caller, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ToolDto>>(
            [
                ToolDto.From(LlmToolDefinition.Create(new Tool("look_around"), "Looks around.",
                    new LlmToolParameter("where", "Where to look."))),
            ]);
    }

    public sealed class RecordingEvents : IAssistantConversationEvents
    {
        public ConcurrentQueue<string> Seen { get; } = new();

        public Task<object?> StartedAsync(
            AssistantCaller caller, AssistantConversation conversation, string? origin, CancellationToken ct)
        {
            Seen.Enqueue($"started {conversation.Key} {origin}");
            return Task.FromResult<object?>(new { id = conversation.ChatId, title = "New chat" });
        }

        public void Changed(AssistantCaller caller, AssistantConversation conversation, string? origin) =>
            Seen.Enqueue($"changed {conversation.Key} {origin}");

        public Task SwitchesChangedAsync(
            AssistantCaller caller, AssistantConversation conversation, string? origin, CancellationToken ct)
        {
            Seen.Enqueue($"switches {conversation.Key} {origin}");
            return Task.CompletedTask;
        }
    }
}

/// <summary>
/// The test's assistant: each turn says the frames the test scripted for its prompt, and a turn whose
/// prompt names a gate waits on it before answering, so a test can hold one turn while another queues.
/// </summary>
internal sealed class ScriptedRunner : IAssistantTurnRunner
{
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _gates = new();

    /// <summary>The turns run, in order, as their prompts.</summary>
    public ConcurrentQueue<string> Ran { get; } = new();

    /// <summary>Makes every turn whose prompt contains <paramref name="name"/> wait until <see cref="Open"/>.</summary>
    public void Gate(string name) => _gates[name] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Open(string name)
    {
        if (_gates.TryGetValue(name, out var gate))
            gate.TrySetResult();
    }

    public async IAsyncEnumerable<TurnFrame> RunAsync(
        AssistantTurnContext turn, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        Ran.Enqueue(turn.Run.Prompt);

        yield return new TurnFrame(TurnStream.TextDelta, new TokenEvent("Hello. "));

        foreach (var (name, gate) in _gates)
        {
            if (turn.Run.Prompt.Contains(name, StringComparison.Ordinal))
                await gate.Task.WaitAsync(ct);
        }

        yield return new TurnFrame(TurnStream.ToolStart, new ToolStartEvent(
            "call_1", "look_around", ToolArguments.Of(("where", "here")), "Looking around"));
        yield return new TurnFrame(TurnStream.ToolResult, new ToolResultEvent("call_1", "look_around", "Nothing here."));
        yield return new TurnFrame(TurnStream.CommandProposed, new { id = "cmd_0", verb = "wave", token = "tok" });
        yield return new TurnFrame("launch", new { name = "a thing of the product's own" });
        yield return new TurnFrame(TurnStream.TextDelta, new TokenEvent($"You said {turn.Run.Prompt}."));
        yield return new TurnFrame(TurnStream.Done, new DoneEvent(
            $"Hello. You said {turn.Run.Prompt}.", DateTimeOffset.UtcNow, new UsageDto(10, 5, 15, 100, 85), 7));
    }
}

/// <summary>Confirmations by token: <c>refuse</c> is refused, anything else runs and reports two steps.</summary>
internal sealed class TestConfirmations : IAssistantConfirmations
{
    public ValueTask<ConfirmPreparation> PrepareAsync(
        HttpContext http, AssistantCaller caller, System.Text.Json.JsonElement body, CancellationToken ct)
    {
        var token = body.TryGetProperty("token", out var t) ? t.GetString() : null;
        if (token is null or "refuse")
            return ValueTask.FromResult(ConfirmPreparation.Refused(
                Results.BadRequest(new { error = "Invalid or expired confirmation." })));

        return ValueTask.FromResult(ConfirmPreparation.Run(async (progress, c) =>
        {
            progress.Report(new ProgressEvent("wave", "lift", "Lifting the hand", "active"));
            await Task.Yield();
            progress.Report(new ProgressEvent("wave", "wave", "Waving", "active"));
            return new { text = $"Waved for {caller.DisplayName}.", success = true };
        }));
    }
}

/// <summary>A held action in the test host: what it does, to what.</summary>
internal sealed record TestAction(string Verb, string Target, string Subject);

/// <summary>Held actions in memory, owned by whoever staged them.</summary>
internal sealed class TestPushHost : IConfirmationPushHost<TestAction>
{
    private readonly ConcurrentDictionary<string, (WaitingAction<TestAction> Waiting, bool Announced)> _held = new();

    public bool Present { get; set; }

    public bool Allowed { get; set; } = true;

    public HeldActionOutcome Outcome { get; set; } = new(true, "It ran.");

    public ConcurrentQueue<(TestAction Action, AssistantCaller Approver)> Executed { get; } = new();

    public string Stage(TestAction action, ConfirmationStager stager, DateTimeOffset expiresAt)
    {
        var handle = ConfirmationHandle.New();
        _held[handle] = (new WaitingAction<TestAction>(handle, stager, action, expiresAt), false);
        return handle;
    }

    public bool Holds(string handle) => _held.ContainsKey(handle);

    public IReadOnlyList<WaitingAction<TestAction>> Unannounced() =>
        [.. _held.Values.Where(h => !h.Announced && h.Waiting.ExpiresAt > DateTimeOffset.UtcNow).Select(h => h.Waiting)];

    public void MarkAnnounced(string handle)
    {
        if (_held.TryGetValue(handle, out var held))
            _held[handle] = (held.Waiting, true);
    }

    public bool PresentWithin(string userId, TimeSpan grace) => Present;

    public PushedActionWords Describe(TestAction action) => new(action.Verb, action.Subject, action.Target);

    public bool TryTake(string handle, AssistantCaller caller, out TestAction action)
    {
        action = null!;
        if (!_held.TryGetValue(handle, out var held) || held.Waiting.Stager.UserId != caller.OwnerKey)
            return false;
        if (!_held.TryRemove(handle, out held) || held.Waiting.ExpiresAt <= DateTimeOffset.UtcNow)
            return false;

        action = held.Waiting.Action;
        return true;
    }

    public ValueTask<bool> AllowedAsync(TestAction action, AssistantCaller caller, CancellationToken ct) =>
        ValueTask.FromResult(Allowed);

    public Task<HeldActionOutcome> ExecuteAsync(
        TestAction action, AssistantCaller approver, ConfirmationStager stager, IServiceProvider services,
        CancellationToken ct)
    {
        Executed.Enqueue((action, approver));
        return Task.FromResult(Outcome);
    }
}

/// <summary>Stands in for a push service: records every delivery and answers what the test asks.</summary>
internal sealed class RecordingPushService(HttpStatusCode status) : HttpMessageHandler
{
    public HttpStatusCode Status { get; set; } = status;

    public ConcurrentQueue<Uri> Sent { get; } = new();

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Sent.Enqueue(request.RequestUri!);
        return Task.FromResult(new HttpResponseMessage(Status));
    }
}

/// <summary>A browser's subscription with real keys, so the sender's encryption actually succeeds.</summary>
internal static class TestBrowser
{
    public const string Endpoint = "https://fcm.googleapis.com/fcm/send/abc123";

    public static PushSubscription Subscription(string endpoint = Endpoint)
    {
        using var browser = System.Security.Cryptography.ECDiffieHellman.Create(
            System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var p = browser.ExportParameters(false);
        var point = new byte[65];
        point[0] = 0x04;
        p.Q.X!.CopyTo(point, 33 - p.Q.X!.Length);
        p.Q.Y!.CopyTo(point, 65 - p.Q.Y!.Length);

        return new PushSubscription(
            endpoint,
            WebPushCrypto.ToBase64Url(point),
            WebPushCrypto.ToBase64Url(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)));
    }
}
