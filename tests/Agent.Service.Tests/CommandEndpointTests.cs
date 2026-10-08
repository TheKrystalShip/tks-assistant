using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

using Microsoft.Extensions.DependencyInjection;

using NSubstitute;

using TheKrystalShip.Agent.Commands;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Agent.Service.Tests;

/// <summary>
/// The typed-command surface: the catalog filtered by what the caller holds, the checks a run makes
/// before any command does anything, and the baseline commands' bodies. The load-bearing claim is that
/// every listed command runs — surfaces treat <c>GET /commands</c> as authoritative rather than advisory.
/// </summary>
public sealed class CommandEndpointTests : IAsyncLifetime
{
    private readonly TestHost _host = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _host.DisposeAsync();

    private SyncConversations Conversations =>
        new(_host.Services.GetRequiredService<IConversationStore>());

    private static async Task<JsonElement> RunAsync(
        HttpClient client, string command, string? conversationId = null, string? argument = null)
    {
        var response = await client.PostAsJsonAsync($"/commands/{command}", new CommandRequest(conversationId, argument));
        response.StatusCode.Should().Be(HttpStatusCode.OK, $"/{command} should run");
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task<string?> ErrorOf(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString();

    // --- The catalog and who sees it ----------------------------------------------------------

    [Fact]
    public async Task Commands_RequireACaller()
    {
        (await _host.Anonymous().GetAsync("/commands")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await _host.Anonymous().PostAsJsonAsync("/commands/help", new CommandRequest())).StatusCode
            .Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Commands_ListsWhatTheCallerHolds_InCatalogOrder()
    {
        var commands = await _host.As("reader").GetFromJsonAsync<CommandDto[]>("/commands");

        commands!.Select(c => c.Name).Should().Equal(
            "help", "tools", "compact", "new", "memory", "think", "ghost");
        commands.Should().OnlyContain(c => c.Action == TestHost.Chat);
    }

    [Fact]
    public async Task Commands_IncludeAHostCommand_ForSomebodyHoldingItsAction()
    {
        var commands = await _host.As("holder", null, TestHost.Chat, TestHost.Extra)
            .GetFromJsonAsync<CommandDto[]>("/commands");

        commands!.Select(c => c.Name).Should().Contain("echo");
    }

    [Fact]
    public async Task ASwitchListsItsOnOffValues()
    {
        var commands = await _host.As("reader").GetFromJsonAsync<CommandDto[]>("/commands");

        commands!.Single(c => c.Name == "think").Options.Single().Values
            .Should().BeEquivalentTo([ChatCommandCatalog.On, ChatCommandCatalog.Off]);
    }

    // --- What a run checks before it does anything --------------------------------------------

    [Fact]
    public async Task Running_ACommand_WithoutItsAction_IsForbiddenNamingTheAction()
    {
        // Re-checked at the POST rather than trusted from the listing: a client can post any name.
        var response = await _host.As("reader").PostAsJsonAsync("/commands/echo", new CommandRequest("c1"));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await ErrorOf(response)).Should().Be($"/echo needs {TestHost.Extra}.");
    }

    [Fact]
    public async Task Running_AnUnknownCommand_IsNotFound()
    {
        var response = await _host.As("reader").PostAsJsonAsync("/commands/nope", new CommandRequest("c1"));

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ErrorOf(response)).Should().Be("There is no /nope command.");
    }

    [Fact]
    public async Task ACommandName_IsCaseInsensitive()
    {
        var help = await RunAsync(_host.As("reader"), "HELP");
        help.GetProperty("command").GetString().Should().Be("help");
    }

    [Fact]
    public async Task ABadSwitchArgument_IsRefused_RatherThanGuessed()
    {
        var response = await _host.As("reader").PostAsJsonAsync("/commands/think", new CommandRequest("chat-c", "yes"));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ErrorOf(response)).Should().Be("/think takes on or off, or nothing at all to toggle it.");
    }

    [Fact]
    public async Task AListedCommandWithNoBody_SaysSo_RatherThanClaimingItDoesNotExist()
    {
        var response = await _host.As("reader").PostAsJsonAsync("/commands/ghost", new CommandRequest("c1"));

        response.StatusCode.Should().Be(HttpStatusCode.NotImplemented);
    }

    [Fact]
    public async Task AHostCommand_RunsTheHostsBody()
    {
        var echo = await RunAsync(_host.As("holder", null, TestHost.Chat, TestHost.Extra), "echo");
        echo.GetProperty("message").GetString().Should().Be("echo for User holder");
    }

    // --- help and tools -----------------------------------------------------------------------

    [Fact]
    public async Task Help_AnswersTheSameCatalogTheListingDoes()
    {
        var client = _host.As("holder", null, TestHost.Chat, TestHost.Extra);

        var listed = await client.GetFromJsonAsync<CommandDto[]>("/commands");
        var help = await RunAsync(client, "help", "help-chat");

        help.GetProperty("message").GetString().Should().Be("Here's what you can type here.");
        help.GetProperty("commands").EnumerateArray().Select(c => c.GetProperty("name").GetString())
            .Should().Equal(listed!.Select(c => c.Name));
    }

    [Fact]
    public async Task Tools_AnswersTheSameToolsTheToolsRouteDoes()
    {
        var client = _host.As("reader");

        var listed = await client.GetFromJsonAsync<JsonElement>("/tools");
        var tools = await RunAsync(client, "tools", "tools-chat");

        tools.GetProperty("message").GetString().Should().Be("Here's what I can do for you.");
        tools.GetProperty("tools").GetRawText().Should().Be(listed.GetRawText());
        listed.EnumerateArray().Single().GetProperty("name").GetString().Should().Be("look_around");
    }

    // --- think --------------------------------------------------------------------------------

    [Fact]
    public async Task Think_TogglesWhenGivenNoArgument_AndStatesWhenGivenOne()
    {
        var client = _host.As("thinker");

        var on = await RunAsync(client, "think", "toggle-chat", ChatCommandCatalog.On);
        on.GetProperty("state").GetBoolean().Should().BeTrue();
        on.GetProperty("message").GetString().Should().Be("Thinking on — I'll reason it through before answering.");

        var toggled = await RunAsync(client, "think", "toggle-chat");
        toggled.GetProperty("state").GetBoolean().Should().BeFalse();
        toggled.GetProperty("message").GetString().Should().Be("Thinking off — I'll answer directly.");

        var off = await RunAsync(client, "think", "toggle-chat", ChatCommandCatalog.Off);
        off.GetProperty("state").GetBoolean().Should().BeFalse();

        Conversations.GetPreferences("web:thinker:toggle-chat").Think.Should().BeFalse();
        _host.Events.Seen.Should().Contain("switches web:thinker:toggle-chat ");
    }

    [Fact]
    public async Task Think_IsScopedToOneConversation()
    {
        // The switches live on the conversation, not on the person.
        var client = _host.As("scoped-thinker");

        await RunAsync(client, "think", "chat-a", ChatCommandCatalog.On);
        var other = await RunAsync(client, "think", "chat-b", ChatCommandCatalog.On);
        other.GetProperty("state").GetBoolean().Should().BeTrue();

        var backOnA = await RunAsync(client, "think", "chat-a");
        backOnA.GetProperty("state").GetBoolean().Should().BeFalse("chat-a's own value is what toggles");
    }

    [Fact]
    public async Task ACommandCarriesTheOriginTheSurfaceNamed()
    {
        var client = _host.As("origin-user");
        client.DefaultRequestHeaders.Add(AssistantHeaders.Origin, "stream-7");

        await RunAsync(client, "think", "origin-chat", ChatCommandCatalog.On);

        _host.Events.Seen.Should().Contain("switches web:origin-user:origin-chat stream-7");
    }

    // --- new ----------------------------------------------------------------------------------

    [Fact]
    public async Task New_CreatesTheConversation_AndIsIdempotent()
    {
        var client = _host.As("starter");

        var first = await RunAsync(client, "new", "fresh-chat");
        first.GetProperty("conversationId").GetString().Should().Be("fresh-chat");
        first.GetProperty("message").GetString().Should().Be("Started a fresh conversation.");

        var again = await RunAsync(client, "new", "fresh-chat");
        again.GetProperty("conversationId").GetString().Should().Be("fresh-chat");

        Conversations.ListConversations("web:starter").Select(c => c.ConversationId)
            .Should().Contain("web:starter:fresh-chat");
    }

    [Fact]
    public async Task New_AnswersWithTheRowTheHostListsItAs()
    {
        var started = await RunAsync(_host.As("row-user"), "new", "named-chat");

        var row = started.GetProperty("conversation");
        row.GetProperty("id").GetString().Should().Be("named-chat");
        row.GetProperty("title").GetString().Should().Be("New chat");
        _host.Events.Seen.Should().Contain("started web:row-user:named-chat ");
    }

    [Fact]
    public async Task New_StartsADIFFERENTConversation_WhenTheOneItIsTypedInHasBeenSpokenIn()
    {
        // "Start a fresh conversation" typed mid-chat cannot mean the chat it was typed in.
        Conversations.AppendTurn(new ConversationTurnRecord
        {
            ConversationId = "web:mid-chat-user:in-progress",
            StartedAt = DateTimeOffset.UtcNow,
            CompletedAt = DateTimeOffset.UtcNow,
            UserPrompt = "hello",
            SystemPromptHash = "h",
            Tools = [],
            Iterations = 1,
            Outcome = TurnOutcome.Ok,
            Think = false,
            Final = "hi",
        });

        var started = (await RunAsync(_host.As("mid-chat-user"), "new", "in-progress"))
            .GetProperty("conversationId").GetString();

        started.Should().NotBeNullOrEmpty().And.NotBe("in-progress");
        Conversations.ListConversations("web:mid-chat-user").Select(c => c.ConversationId)
            .Should().Contain($"web:mid-chat-user:{started}");
    }

    [Fact]
    public async Task New_NeedsAConversationToStart()
    {
        var response = await _host.As("idless").PostAsJsonAsync("/commands/new", new CommandRequest());

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ErrorOf(response)).Should().Be("/new needs the id of the conversation to start.");
    }

    [Fact]
    public async Task New_InASharedConversation_NeedsTheHostsClearingAction()
    {
        var response = await _host.As("guest", room: "hall").PostAsJsonAsync("/commands/new", new CommandRequest("x"));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await ErrorOf(response)).Should().Be($"Clearing a shared conversation needs {TestHost.ClearShared}.");
    }

    [Fact]
    public async Task New_InASharedConversation_ResetsIt()
    {
        Conversations.AppendTurn(new ConversationTurnRecord
        {
            ConversationId = "room:hall",
            StartedAt = DateTimeOffset.UtcNow,
            CompletedAt = DateTimeOffset.UtcNow,
            UserPrompt = "hello room",
            SystemPromptHash = "h",
            Tools = [],
            Iterations = 1,
            Outcome = TurnOutcome.Ok,
            Think = false,
            Final = "hi room",
        });

        var cleared = await RunAsync(
            _host.As("host-of-hall", "hall", TestHost.Chat, TestHost.ClearShared), "new", "x");

        cleared.GetProperty("message").GetString().Should().Be("Cleared this conversation. I've forgotten what we were talking about.");
        cleared.GetProperty("conversationId").ValueKind.Should().Be(JsonValueKind.Null);
        // A reset is a checkpoint carrying no summary: the transcript keeps every word, and the model
        // replays nothing from before it.
        Conversations.GetHistory("room:hall").Last().Kind.Should().Be(ConversationEntryKind.Checkpoint);
    }

    // --- compact ------------------------------------------------------------------------------

    [Fact]
    public async Task Compact_WithNothingToCompact_SaysSo_AndAnnouncesNothing()
    {
        _host.Compactor.CompactAsync("assistant", "web:compactor:quiet", "assistant", Arg.Any<CancellationToken>())
            .Returns(Result<CompactionOutcome>.Success(CompactionOutcome.Nothing()));

        var result = await RunAsync(_host.As("compactor"), "compact", "quiet");

        result.GetProperty("message").GetString().Should().Be("Nothing to compact yet.");
        result.GetProperty("compaction").GetProperty("compacted").GetBoolean().Should().BeFalse();
        _host.Events.Seen.Should().NotContain(e => e.StartsWith("changed web:compactor:quiet"));
    }

    [Fact]
    public async Task Compact_ThatFolds_ReportsHowMuch_AndAnnouncesTheChange()
    {
        _host.Compactor.CompactAsync("assistant", "web:compactor:busy", "assistant", Arg.Any<CancellationToken>())
            .Returns(Result<CompactionOutcome>.Success(CompactionOutcome.Done(4, "The gist.")));

        var result = await RunAsync(_host.As("compactor"), "compact", "busy");

        result.GetProperty("message").GetString().Should().Be("Compacted 4 messages into a summary.");
        result.GetProperty("compaction").GetProperty("summary").GetString().Should().Be("The gist.");
        _host.Events.Seen.Should().Contain("changed web:compactor:busy ");
    }

    [Fact]
    public async Task Compact_WhenTheModelFails_IsABadGateway()
    {
        _host.Compactor.CompactAsync("assistant", "web:compactor:broken", "assistant", Arg.Any<CancellationToken>())
            .Returns(Result<CompactionOutcome>.Failure("model unreachable"));

        var response = await _host.As("compactor").PostAsJsonAsync("/commands/compact", new CommandRequest("broken"));

        response.StatusCode.Should().Be(HttpStatusCode.BadGateway);
    }
}
