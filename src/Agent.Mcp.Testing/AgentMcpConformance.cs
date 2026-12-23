using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

using ModelContextProtocol;
using ModelContextProtocol.Extensions.Skills;
using ModelContextProtocol.Protocol;

using TheKrystalShip.Auth.Sessions.Testing;

using Xunit;

namespace TheKrystalShip.Agent.Mcp.Testing;

/// <summary>
/// The conformance suite of <c>kgsm-docs/reference/assistant-mcp.md</c>, run against a product's server started
/// in-process with a fake issuer and a fake harness. A product's test project derives one class, names its audience
/// and one call for each case, and the suite runs as that class's tests.
/// </summary>
/// <typeparam name="TEntryPoint">A type of the product's server assembly, its <c>Program</c>.</typeparam>
public abstract class AgentMcpConformance<TEntryPoint> : IAsyncLifetime
    where TEntryPoint : class
{
    private AgentMcpHost<TEntryPoint>? _host;

    /// <summary>The audience the product's tokens are minted for.</summary>
    protected abstract string Audience { get; }

    /// <summary>The product's application id at the identity provider: <c>{Application}:assistant.use</c> opens its agent.</summary>
    protected abstract string Application { get; }

    /// <summary>
    /// The provenance the product's tools last saw (<see cref="ToolContext.Call"/>), read from the running server's services:
    /// what a read call's <c>com.thekrystalship/call</c> carried.
    /// </summary>
    protected abstract Func<IServiceProvider, CallMeta?> ObservedCall { get; }

    /// <summary>A read call, with what its result must show.</summary>
    protected abstract ReadCase Read { get; }

    /// <summary>A call that asks the person before it changes anything.</summary>
    protected abstract AskCase Ask { get; }

    /// <summary>A call that asks the person a question.</summary>
    protected abstract QuestionCase Question { get; }

    /// <summary>A reversible call.</summary>
    protected abstract ChangeCase Change { get; }

    /// <summary>
    /// An event type the server offers, polled and streamed by the events cases; null when the server offers none, which
    /// leaves those cases out.
    /// </summary>
    protected virtual EventCase? Events => null;

    /// <summary>
    /// A call whose work goes on after it, followed by the work cases; null when the server has none, which leaves those cases
    /// out.
    /// </summary>
    protected virtual WorkCase? Work => null;

    /// <summary>The person the calls run as.</summary>
    protected virtual string Subject => "person-1";

    /// <summary>The configuration section the product's session options bind from.</summary>
    protected virtual string SessionsSection => AgentMcpHost<TEntryPoint>.DefaultSessionsSection;

    /// <summary>The actions the person's token lists: what the cases' tools need.</summary>
    protected virtual IReadOnlyList<string> Actions => [];

    /// <summary>Adds to the server's services before it starts, for what a product's own tools reach.</summary>
    protected virtual void ConfigureServices(IServiceCollection services)
    {
    }

    /// <summary>The running server, its fake issuer and its clock.</summary>
    protected AgentMcpHost<TEntryPoint> Host => _host!;

    /// <summary>The fake issuer whose keys the server trusts.</summary>
    protected TestIssuer Issuer => Host.Issuer;

    /// <summary>The server's clock.</summary>
    protected FakeTimeProvider Time => Host.Time;

    /// <summary>The running server's services.</summary>
    protected IServiceProvider Services => Host.Services;

    public Task InitializeAsync()
    {
        _host = new AgentMcpHost<TEntryPoint>(Audience, Application, Subject, Actions, ConfigureServices, SessionsSection);
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        _host?.Dispose();
        return Task.CompletedTask;
    }

    private string PersonToken(string? subject = null) => Host.PersonToken(subject);

    private string AssistantToken() => Host.AssistantToken();

    private HttpClient Http(params DelegatingHandler[] handlers) => Host.Http(handlers);

    // ---------------------------------------------------------------------------------------------------------
    // The definition, read with the assistant's own token, and a call refused with it.

    [Fact]
    public async Task The_definition_is_read_with_the_assistants_own_token()
    {
        await using var assistant = await HarnessClient.ConnectAsync(Http(), AssistantToken());
        var discovered = await assistant.DiscoverAsync();

        Assert.False(string.IsNullOrWhiteSpace(discovered.Instructions));
        Assert.NotNull(discovered.TimeToLive);
        Assert.InRange(discovered.TimeToLive!.Value, TimeSpan.Zero, TimeSpan.FromMilliseconds(300_000));
        Assert.Equal(CacheScope.Private, discovered.CacheScope);
        Assert.NotNull(await assistant.AgentSettingsAsync());

        var tools = await assistant.ListToolsAsync();
        Assert.NotEmpty(tools);
        foreach (var tool in tools)
        {
            var settings = HarnessClient.SettingsOf(tool);
            Assert.True(settings is not null, $"The tool {tool.Name} carries no {McpKeys.Tool} settings.");
            Assert.NotNull(tool.Annotations);
            switch (settings!.Class)
            {
                case ToolClasses.Read or ToolClasses.Search or ToolClasses.Fetch:
                    Assert.True(tool.Annotations!.ReadOnlyHint, $"{tool.Name} is {settings.Class} and read-only.");
                    break;
                case ToolClasses.Write:
                    Assert.False(tool.Annotations!.ReadOnlyHint);
                    Assert.True(tool.Annotations.DestructiveHint, $"{tool.Name} is a write and destructive.");
                    break;
                case ToolClasses.Reversible:
                    Assert.False(tool.Annotations!.ReadOnlyHint);
                    Assert.False(tool.Annotations.DestructiveHint, $"{tool.Name} is reversible and not destructive.");
                    break;
                default:
                    Assert.Fail($"The tool {tool.Name} has the class '{settings.Class}'.");
                    break;
            }

            Assert.Equal(JsonValueKind.Object, tool.InputSchema.ValueKind);
        }

#pragma warning disable MCPEXP005 // the skills extension is experimental
        if (discovered.Capabilities.SupportsSkills())
            Assert.NotNull(await assistant.ListSkillsAsync());
#pragma warning restore MCPEXP005

        // A definition never varies by person.
        await using var person = await HarnessClient.ConnectAsync(Http(), PersonToken());
        Assert.Equal(discovered.Instructions, person.Instructions);
        Assert.Equal(Serialize(tools), Serialize(await person.ListToolsAsync()));
        Assert.Equal(
            JsonSerializer.Serialize(await assistant.AgentSettingsAsync(), AgentMcpJsonContext.Default.AgentSettings),
            JsonSerializer.Serialize(await person.AgentSettingsAsync(), AgentMcpJsonContext.Default.AgentSettings));
    }

    [Fact]
    public async Task A_call_is_refused_with_the_assistants_own_token()
    {
        await using var assistant = await HarnessClient.ConnectAsync(Http(), AssistantToken());
        var tool = Read.Tool;

        var refused = await Assert.ThrowsAsync<McpProtocolException>(() => assistant.CallAsync(tool, Read.Arguments));
        Assert.Equal(McpErrorCode.InvalidRequest, refused.ErrorCode);
    }

    // ---------------------------------------------------------------------------------------------------------
    // The tokens a server takes, and no other.

    [Fact]
    public async Task Another_audiences_token_is_refused()
    {
        using var http = Http();

        Assert.Equal(HttpStatusCode.Unauthorized, await PostDiscoverAsync(http, Issuer.Mint(Subject, actions: Actions, actor: AgentMcpOptions.DefaultAssistantClientId, audience: "another-application")));
        Assert.Equal(HttpStatusCode.Unauthorized, await PostDiscoverAsync(http, Issuer.Mint(AgentMcpOptions.DefaultAssistantClientId, clientId: AgentMcpOptions.DefaultAssistantClientId, audience: "another-application", claims: new Dictionary<string, string> { ["tks_principal"] = "client" })));
        Assert.Equal(HttpStatusCode.Unauthorized, await PostDiscoverAsync(http, null));
        Assert.Equal(
            HttpStatusCode.Unauthorized,
            await PostDiscoverAsync(http, new TestIssuer(Audience).Mint(Subject, actions: Actions, actor: AgentMcpOptions.DefaultAssistantClientId)));
    }

    [Fact]
    public async Task A_person_who_lacks_the_products_use_action_is_refused()
    {
        using var http = Http();
        var without = Host.PersonTokenWithoutUse();

        Assert.Equal(HttpStatusCode.Forbidden, await PostDiscoverAsync(http, without));
        Assert.Equal(HttpStatusCode.OK, await PostDiscoverAsync(http, PersonToken()));
    }

    [Fact]
    public async Task A_token_of_neither_kind_is_refused()
    {
        using var http = Http();

        // A person's own token for the right audience, with no assistant acting for them, is neither kind.
        var plain = Issuer.Mint(Subject, actions: Actions);
        Assert.Equal(HttpStatusCode.Forbidden, await PostDiscoverAsync(http, plain));

        // A token whose sub merely reads "assistant" is no client's: only tks_principal makes it one.
        Assert.Equal(HttpStatusCode.Forbidden, await PostDiscoverAsync(http, Issuer.Mint(AgentMcpOptions.DefaultAssistantClientId, clientId: AgentMcpOptions.DefaultAssistantClientId)));
    }

    // ---------------------------------------------------------------------------------------------------------
    // A typed call.

    [Fact]
    public async Task A_typed_call_is_made()
    {
        await using var person = await HarnessClient.ConnectAsync(Http(), PersonToken());

        var tool = (await person.ListToolsAsync()).Single(t => t.Name == Read.Tool);
        Assert.Equal("object", tool.InputSchema.GetProperty("type").GetString());
        foreach (var argument in Read.Arguments.Keys)
            Assert.True(tool.InputSchema.GetProperty("properties").TryGetProperty(argument, out _), $"The schema of {Read.Tool} names no argument '{argument}'.");

        var result = await person.CallAsync(Read.Tool, Read.Arguments);

        Assert.NotEqual(true, result.IsError);
        Read.Verify(result);
    }

    [Fact]
    public async Task The_calls_provenance_reaches_the_tool()
    {
        var sent = new CallMeta
        {
            ConversationId = "conversation-provenance",
            TurnId = "turn-provenance",
            CallId = "call-provenance",
            Attended = false,
            TimeZone = "Asia/Tokyo",
        };
        await using var person = await HarnessClient.ConnectAsync(Http(), PersonToken());

        await person.CallAsync(Read.Tool, Read.Arguments, sent);

        Assert.Equal(sent, ObservedCall(Services));
    }

    // ---------------------------------------------------------------------------------------------------------
    // An ask, answered accepted, rejected and expired.

    [Fact]
    public async Task An_ask_is_accepted()
    {
        var script = ElicitationScript.Replying("once");
        script.Before = AssertAskBeforeAnything;
        await using var person = await HarnessClient.ConnectAsync(Http(), PersonToken(), script);

        var result = await person.CallAsync(Ask.Tool, Ask.Arguments);

        Assert.NotEqual(true, result.IsError);
        Assert.True(Ask.Ran(Services), "An accepted ask runs the call.");
        Assert.Single(script.Seen);
    }

    [Fact]
    public async Task An_ask_whose_content_changed_before_it_was_answered_is_asked_again()
    {
        var round = 0;
        var script = new ElicitationScript
        {
            Answer = _ => ElicitationScript.Replying(round++ == 0 ? "once" : "reject").Answer(null!),
            Before = _ =>
            {
                if (round == 0)
                    Ask.ChangeWorld(Services);
            },
        };
        await using var person = await HarnessClient.ConnectAsync(Http(), PersonToken(), script);

        await person.CallAsync(Ask.Tool, Ask.Arguments);

        Assert.Equal(2, script.Seen.Count);
        Assert.NotEqual(
            script.Seen[0].Meta![McpKeys.Permission]!.ToJsonString(), script.Seen[1].Meta![McpKeys.Permission]!.ToJsonString());
        Assert.NotEqual(true, script.Seen[0].Meta![McpKeys.Permission]!["reasked"]?.GetValue<bool>());
        Assert.Equal(true, script.Seen[1].Meta![McpKeys.Permission]!["reasked"]?.GetValue<bool>());
        Assert.False(Ask.Ran(Services), "A change the person was shown is not made under their answer to another.");
    }

    [Fact]
    public async Task An_ask_answered_always_runs_the_call()
    {
        var script = ElicitationScript.Replying("always");
        await using var person = await HarnessClient.ConnectAsync(Http(), PersonToken(), script);

        await person.CallAsync(Ask.Tool, Ask.Arguments);

        Assert.True(Ask.Ran(Services));
    }

    [Theory]
    [InlineData("accept", "reject")]
    [InlineData("decline", null)]
    [InlineData("cancel", null)]
    public async Task An_ask_is_rejected(string action, string? reply)
    {
        var script = reply is null ? ElicitationScript.Replying("once", action) : ElicitationScript.Replying(reply, action);
        script.Before = AssertAskBeforeAnything;
        await using var person = await HarnessClient.ConnectAsync(Http(), PersonToken(), script);

        await person.CallAsync(Ask.Tool, Ask.Arguments);

        Assert.False(Ask.Ran(Services), "A rejected ask leaves the world as it was.");
    }

    [Fact]
    public async Task An_ask_whose_state_has_expired_is_refused_and_asked_again()
    {
        var script = ElicitationScript.Replying("once");
        script.Before = _ => Time.Advance(TimeSpan.FromHours(25));
        await using var person = await HarnessClient.ConnectAsync(Http(), PersonToken(), script);

        var expired = await Assert.ThrowsAsync<McpProtocolException>(() => person.CallAsync(Ask.Tool, Ask.Arguments));

        Assert.True(expired.Data.Contains(McpKeys.AskExpired), "The refusal carries com.thekrystalship/ask-expired in its data.");
        Assert.False(Ask.Ran(Services));

        // The harness sends the call again without a state, and the tool asks again.
        script.Before = null;
        await person.CallAsync(Ask.Tool, Ask.Arguments);
        Assert.True(Ask.Ran(Services));
        Assert.Equal(2, script.Seen.Count);
    }

    [Fact]
    public async Task A_tampered_state_is_refused()
    {
        var rewrite = new RewriteHandler { Rewrite = (_, body) => ChangeState(body) };
        await using var person = await HarnessClient.ConnectAsync(Http(rewrite), PersonToken(), ElicitationScript.Replying("once"));

        var refused = await Assert.ThrowsAsync<McpProtocolException>(() => person.CallAsync(Ask.Tool, Ask.Arguments));

        Assert.True(refused.Data.Contains(McpKeys.AskExpired));
        Assert.False(Ask.Ran(Services));
    }

    [Fact]
    public async Task A_state_sealed_for_another_person_is_refused()
    {
        var other = PersonToken("person-2");
        var rewrite = new RewriteHandler
        {
            Rewrite = (request, body) =>
            {
                if (body.Contains("\"requestState\"", StringComparison.Ordinal))
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", other);
                return body;
            },
        };
        await using var person = await HarnessClient.ConnectAsync(Http(rewrite), PersonToken(), ElicitationScript.Replying("once"));

        var refused = await Assert.ThrowsAsync<McpProtocolException>(() => person.CallAsync(Ask.Tool, Ask.Arguments));

        Assert.True(refused.Data.Contains(McpKeys.AskExpired));
        Assert.False(Ask.Ran(Services));
    }

    // ---------------------------------------------------------------------------------------------------------
    // A question, in the card's limits.

    [Fact]
    public async Task A_question_is_put_in_the_cards_limits()
    {
        var script = ElicitationScript.Answering(Question.Answer);
        script.Before = AssertQuestionInTheCardsLimits;
        await using var person = await HarnessClient.ConnectAsync(Http(), PersonToken(), script);

        var result = await person.CallAsync(Question.Tool, Question.Arguments);

        Assert.NotEqual(true, result.IsError);
        Assert.Single(script.Seen);
        Question.VerifyAnswered(result);
    }

    [Fact]
    public async Task A_dismissed_question_ends_the_call_without_failing()
    {
        var script = new ElicitationScript { Answer = _ => new ElicitResult { Action = "decline" } };
        await using var person = await HarnessClient.ConnectAsync(Http(), PersonToken(), script);

        var result = await person.CallAsync(Question.Tool, Question.Arguments);

        Assert.NotEqual(true, result.IsError);
    }

    // ---------------------------------------------------------------------------------------------------------
    // A change and its undo.

    [Fact]
    public async Task A_change_is_undone()
    {
        // A tool that asks before it changes is answered once, so it can be made and undone.
        await using var person = await HarnessClient.ConnectAsync(Http(), PersonToken(), ElicitationScript.Replying("once"));

        var result = await person.CallAsync(Change.Tool, Change.Arguments);

        Assert.NotEqual(true, result.IsError);
        Assert.True(Change.Changed(Services), "The call makes its change.");
        var change = HarnessClient.ResultMetaOf(result)?.Change;
        Assert.NotNull(change);
        Assert.False(string.IsNullOrWhiteSpace(change!.Verb));
        Assert.False(string.IsNullOrWhiteSpace(change.Subject));
        Assert.False(string.IsNullOrWhiteSpace(change.Summary));
        Assert.False(string.IsNullOrWhiteSpace(change.Undo.Tool));

        var undo = (await person.ListToolsAsync()).Single(t => t.Name == change.Undo.Tool);
        Assert.True(HarnessClient.SettingsOf(undo)!.Hidden, "The undo tool is never offered to the model.");

        // The undo is a call of its own: it works after either side restarts, as another call of a new turn.
        // Every member of the arguments it was made from is sent, the ones that hold nothing as null.
        var arguments = new Dictionary<string, JsonElement>(change.Undo.Arguments);
        foreach (var name in NullableMembers(undo).Where(n => !arguments.ContainsKey(n)))
            arguments[name] = ToolArguments.Of((name, null))[name];

        var undone = await person.CallAsync(change.Undo.Tool, arguments, new CallMeta
        {
            ConversationId = "conversation-1",
            TurnId = "undo",
            CallId = "undo-1",
            Attended = true,
            TimeZone = "Europe/Madrid",
        });

        Assert.NotEqual(true, undone.IsError);
        Assert.False(Change.Changed(Services), "The undo reverses the change.");
    }

    // ---------------------------------------------------------------------------------------------------------
    // Work that goes on after its call: named in the result, read by a hidden tool, whole at every read.

    [Fact]
    public async Task Work_that_goes_on_is_read_whole_and_each_end_is_news_until_the_read_moves_on()
    {
        if (Work is not { } work)
            return;

        await using var person = await Host.ConnectPersonAsync();
        var begun = await BeginAsync(person, work);
        var tool = (await person.ListToolsAsync()).SingleOrDefault(t => t.Name == begun.Read.Tool);
        Assert.True(tool is not null, $"The server has no tool {begun.Read.Tool}, which its work is read with.");
        Assert.True(HarnessClient.SettingsOf(tool!)!.Hidden, "The read is the harness's: it is hidden from the model.");
        Assert.True(tool!.Annotations!.ReadOnlyHint, "Reading how work stands changes nothing.");

        var (_, quiet) = await StandingAsync(person, begun);
        Assert.Null(quiet.News);
        Assert.NotEqual(true, quiet.Over);

        work.EndPart(Services);
        var (told, first) = await StandingAsync(person, begun);
        Assert.Equal(WorkNews.Step, first.News);
        Assert.NotEqual(true, first.Over);
        Assert.Equal(begun.Id, first.Id);
        var (again, same) = await StandingAsync(person, begun);
        Assert.Equal((told, first.News), (again, same.News));

        var (_, after) = await StandingAsync(person, first);
        Assert.Null(after.News);

        work.Finish(Services);
        var (_, over) = await StandingAsync(person, first);
        Assert.Equal(WorkNews.Tell, over.News);
        Assert.True(over.Over);
    }

    [Fact]
    public async Task Work_the_person_stopped_is_over_with_no_news()
    {
        if (Work is not { } work)
            return;

        await using var person = await Host.ConnectPersonAsync();
        var begun = await BeginAsync(person, work);
        work.EndPart(Services);
        work.Stop(Services);

        var result = await person.CallAsync(begun.Read.Tool, begun.Read.Arguments);

        // Deleted work may be refused instead: the server no longer has it.
        if (result.IsError == true)
        {
            Assert.True(HarnessClient.ResultMetaOf(result)?.Refused, "Work that is gone is refused, not failed.");
            return;
        }

        var stands = HarnessClient.ResultMetaOf(result)?.Work;
        Assert.True(stands?.Over);
        Assert.Null(stands!.News);
    }

    [Fact]
    public async Task Another_persons_work_is_not_read()
    {
        if (Work is not { } work)
            return;

        await using var person = await Host.ConnectPersonAsync();
        var begun = await BeginAsync(person, work);
        await using var other = await HarnessClient.ConnectAsync(Http(), PersonToken("someone-else"));

        var refused = await other.CallAsync(begun.Read.Tool, begun.Read.Arguments);

        Assert.True(refused.IsError, "How a person's work stands is theirs to read.");
        Assert.Null(HarnessClient.ResultMetaOf(refused)?.Work);
    }

    private static async Task<OngoingWork> BeginAsync(HarnessClient person, WorkCase work)
    {
        var result = await person.CallAsync(work.Tool, work.Arguments);
        Assert.NotEqual(true, result.IsError);
        var begun = HarnessClient.ResultMetaOf(result)?.Work;
        Assert.True(begun is not null, $"The result of {work.Tool} names no work in {McpKeys.Result}.");
        Assert.False(string.IsNullOrWhiteSpace(begun!.Id));
        Assert.False(string.IsNullOrWhiteSpace(begun.Title), "Work carries the title a wake is shown under.");
        if (work.More is { } more)
        {
            var added = HarnessClient.ResultMetaOf(await person.CallAsync(work.Tool, more))?.Work;
            Assert.Equal(begun.Id, added?.Id);
        }

        return begun;
    }

    private static async Task<(string Text, OngoingWork Work)> StandingAsync(HarnessClient person, OngoingWork work)
    {
        var result = await person.CallAsync(work.Read.Tool, work.Read.Arguments);
        Assert.NotEqual(true, result.IsError);
        var text = string.Join('\n', result.Content.OfType<TextContentBlock>().Select(c => c.Text));
        Assert.False(string.IsNullOrWhiteSpace(text), "A read says how the work stands in its text.");
        var stands = HarnessClient.ResultMetaOf(result)?.Work;
        Assert.True(stands is not null, "A read answers with the work it read.");
        return (text, stands!);
    }

    // ---------------------------------------------------------------------------------------------------------
    // Events: what the server offers is listed with the definition, and a person polls and streams it.

    [Fact]
    public async Task Event_types_are_listed_with_their_schemas_and_the_extension_is_advertised()
    {
        if (Events is not { } events)
            return;

        await using var assistant = await Host.ConnectAssistantAsync();
        var discovered = await assistant.DiscoverAsync();
        Assert.True(
            discovered.Capabilities.Extensions?.ContainsKey(EventProtocol.Extension) == true,
            "A server that offers events advertises the extension in server/discover.");

        var listed = (await assistant.ListEventsAsync()).Events.SingleOrDefault(e => e.Name == events.Name);
        Assert.NotNull(listed);
        Assert.False(string.IsNullOrWhiteSpace(listed!.Description));
        Assert.NotEmpty(listed.Delivery);
        Assert.All(listed.Delivery, mode => Assert.Contains(mode, new[] { EventProtocol.PollMode, EventProtocol.PushMode }));
        Assert.Equal(JsonValueKind.Object, listed.InputSchema.ValueKind);
        Assert.Equal(JsonValueKind.Object, listed.PayloadSchema.ValueKind);
        Assert.False(string.IsNullOrWhiteSpace(listed.Meta?[McpKeys.Event]?["title"]?.GetValue<string>()), "An event type carries the title a wake is shown under.");
    }

    [Fact]
    public async Task A_poll_starts_from_now_delivers_what_follows_once_and_resumes_after_its_cursor()
    {
        if (Events is not { } events || !PollsOrSkip(events))
            return;

        await using var person = await Host.ConnectPersonAsync();
        var start = await person.PollEventAsync(events.Name, events.Arguments, cursor: null);
        Assert.Empty(start.Events);
        Assert.False(string.IsNullOrEmpty(start.Cursor));
        Assert.False(start.Truncated);

        events.Publish(Services);
        var first = await person.PollEventAsync(events.Name, events.Arguments, start.Cursor);
        var occurrence = Assert.Single(first.Events);
        Assert.Equal(events.Name, occurrence.Name);
        Assert.False(string.IsNullOrEmpty(occurrence.EventId));
        Assert.Equal(JsonValueKind.Object, occurrence.Data.ValueKind);
        Assert.False(first.HasMore);
        Assert.True(first.NextPollMs > 0);

        var quiet = await person.PollEventAsync(events.Name, events.Arguments, first.Cursor);
        Assert.Empty(quiet.Events);

        // The same cursor again names the same position: the occurrence has the same id, so a client drops it by id.
        var again = await person.PollEventAsync(events.Name, events.Arguments, start.Cursor);
        Assert.Equal(occurrence.EventId, Assert.Single(again.Events).EventId);
    }

    [Fact]
    public async Task A_poll_that_reaches_its_limit_says_more_waits_and_the_next_poll_has_it()
    {
        if (Events is not { } events || !PollsOrSkip(events))
            return;

        await using var person = await Host.ConnectPersonAsync();
        var start = await person.PollEventAsync(events.Name, events.Arguments, cursor: null);
        events.Publish(Services);
        events.Publish(Services);

        var one = await person.PollEventAsync(events.Name, events.Arguments, start.Cursor, maxEvents: 1);
        Assert.Single(one.Events);
        Assert.True(one.HasMore);

        var rest = await person.PollEventAsync(events.Name, events.Arguments, one.Cursor, maxEvents: 1);
        Assert.Single(rest.Events);
        Assert.NotEqual(one.Events[0].EventId, rest.Events[0].EventId);
        Assert.False(rest.HasMore);
    }

    [Fact]
    public async Task A_cursor_the_server_did_not_give_is_answered_truncated_with_a_cursor_to_go_on_from()
    {
        if (Events is not { } events || !PollsOrSkip(events))
            return;

        await using var person = await Host.ConnectPersonAsync();
        var poll = await person.PollEventAsync(events.Name, events.Arguments, cursor: "from-another-life.7");

        Assert.True(poll.Truncated);
        Assert.False(string.IsNullOrEmpty(poll.Cursor));
        Assert.False((await person.PollEventAsync(events.Name, events.Arguments, poll.Cursor)).Truncated);
    }

    [Fact]
    public async Task Only_a_person_who_may_subscribe_polls_and_an_unknown_event_type_is_not_found()
    {
        if (Events is not { } events || !PollsOrSkip(events))
            return;

        await using var assistant = await Host.ConnectAssistantAsync();
        var withAssistant = await Assert.ThrowsAsync<McpProtocolException>(() => assistant.PollEventAsync(events.Name, events.Arguments));
        Assert.NotEqual(EventProtocol.NotFound, (int)withAssistant.ErrorCode);

        await using var person = await Host.ConnectPersonAsync();
        var unknown = await Assert.ThrowsAsync<McpProtocolException>(() => person.PollEventAsync("no.such.event"));
        Assert.Equal(EventProtocol.NotFound, (int)unknown.ErrorCode);

        if (events.OutsiderActions is { } actions)
        {
            await using var outsider = await HarnessClient.ConnectAsync(Http(), Host.PersonToken("outsider", actions));
            var refused = await Assert.ThrowsAsync<McpProtocolException>(() => outsider.PollEventAsync(events.Name, events.Arguments));
            Assert.Equal(EventProtocol.Forbidden, (int)refused.ErrorCode);
        }
    }

    [Fact]
    public async Task A_stream_of_an_event_type_that_is_only_polled_is_refused_as_unsupported()
    {
        if (Events is not { } events || events.Delivery.HasFlag(EventDelivery.Push))
            return;

        await using var person = await Host.ConnectPersonAsync();
        var stream = person.StreamEvents(events.Name, events.Arguments);

        var refused = await Assert.ThrowsAsync<McpProtocolException>(() => stream.Completion.WaitAsync(Guard));
        Assert.Equal(EventProtocol.Unsupported, (int)refused.ErrorCode);
    }

    [Fact]
    public async Task A_stream_confirms_delivers_each_occurrence_with_its_cursor_and_ends_with_the_persons_token()
    {
        if (Events is not { } events || !StreamsOrSkip(events))
            return;

        await using var person = await Host.ConnectPersonAsync();
        var stream = person.StreamEvents(events.Name, events.Arguments, heartbeatMs: 5_000);

        var waiting = stream.NextAsync<EventActive>();
        if (await Task.WhenAny(waiting, stream.Completion).WaitAsync(Guard) == stream.Completion)
            await stream.Completion;
        var active = await waiting;
        Assert.False(string.IsNullOrEmpty(active.Cursor));
        Assert.Equal(5_000, active.HeartbeatMs);

        events.Publish(Services);
        var delivered = await stream.NextAsync<EventOccurrence>().WaitAsync(Guard);
        Assert.Equal(events.Name, delivered.Name);
        Assert.False(string.IsNullOrEmpty(delivered.EventId));
        Assert.False(string.IsNullOrEmpty(delivered.Cursor));

        // A quiet stretch is a heartbeat carrying the position checked up to. The server arms its beat after it has sent the
        // occurrence; the clock moves one beat on once the server has armed it, so the move lands on the beat.
        var beating = stream.NextAsync<EventHeartbeat>();
        await Host.TimerArmedAsync(TimeSpan.FromMilliseconds(active.HeartbeatMs)).WaitAsync(Guard);
        Time.Advance(TimeSpan.FromMilliseconds(active.HeartbeatMs));
        await beating.WaitAsync(Guard);

        var beat = await beating;
        Assert.False(string.IsNullOrEmpty(beat.Cursor));

        // The stream lasts as long as the token that opened it; the client reconnects with a new one and its cursor.
        Time.Advance(TimeSpan.FromDays(2));
        await stream.Completion.WaitAsync(Guard);
    }

    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

    private static bool PollsOrSkip(EventCase events) => events.Delivery.HasFlag(EventDelivery.Poll);

    private static bool StreamsOrSkip(EventCase events) => events.Delivery.HasFlag(EventDelivery.Push);

    // ---------------------------------------------------------------------------------------------------------

    private void AssertAskBeforeAnything(ElicitRequestParams request)
    {
        Assert.NotNull(request.Meta?[McpKeys.Permission]);
        var ask = System.Text.Json.JsonSerializer.Deserialize(
            request.Meta![McpKeys.Permission]!, AgentMcpJsonContext.Default.PermissionAskPost);
        Assert.NotNull(ask);
        Assert.False(string.IsNullOrWhiteSpace(ask!.Title));
        Assert.NotEmpty(ask.Patterns);

        var properties = request.RequestedSchema!.Properties!;
        var reply = Assert.IsType<ElicitRequestParams.UntitledSingleSelectEnumSchema>(Assert.Single(properties).Value);
        Assert.Equal(McpKeys.ReplyProperty, Assert.Single(properties).Key);
        Assert.Equal(["once", "always", "reject"], reply.Enum);

        Assert.False(Ask.Ran(Services), "Nothing before the ask changes the world.");
    }

    // The members of a tool's arguments its schema types to take null.
    private static IEnumerable<string> NullableMembers(Tool tool)
    {
        if (!tool.InputSchema.TryGetProperty("properties", out var properties))
            yield break;
        foreach (var property in properties.EnumerateObject())
        {
            if (property.Value.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.Array
                && type.EnumerateArray().Any(t => t.ValueKind == JsonValueKind.String && t.GetString() == "null"))
                yield return property.Name;
        }
    }

    private static void AssertQuestionInTheCardsLimits(ElicitRequestParams request)
    {
        Assert.True(request.Meta?[McpKeys.Permission] is null, "A question is an elicitation without a permission ask.");

        var properties = request.RequestedSchema!.Properties!;
        Assert.InRange(properties.Count, 1, 4);
        foreach (var (key, schema) in properties)
        {
            Assert.False(string.IsNullOrWhiteSpace(schema.Title), $"The question '{key}' needs a title: the title is the question.");
            switch (schema)
            {
                case ElicitRequestParams.TitledSingleSelectEnumSchema single:
                    AssertOptions(key, single.OneOf);
                    break;
                case ElicitRequestParams.TitledMultiSelectEnumSchema multiple:
                    AssertOptions(key, multiple.Items.AnyOf);
                    break;
                case ElicitRequestParams.StringSchema:
                    break;
                default:
                    Assert.Fail($"The question '{key}' is a {schema.GetType().Name}; the card draws a single choice, a multiple choice or free text.");
                    break;
            }
        }

        static void AssertOptions(string key, IList<ElicitRequestParams.EnumSchemaOption> options)
        {
            Assert.InRange(options.Count, 2, 6);
            Assert.All(options, o => Assert.False(string.IsNullOrWhiteSpace(o.Title), $"An option of '{key}' needs a title."));
        }
    }

    // Changes a character inside the payload of the request state a retried call carries.
    private static string ChangeState(string body)
    {
        const string marker = "\"requestState\":\"";
        var at = body.IndexOf(marker, StringComparison.Ordinal);
        if (at < 0)
            return body;

        var position = at + marker.Length + 20;
        var changed = body[position] == 'A' ? 'B' : 'A';
        return new StringBuilder(body) { [position] = changed }.ToString();
    }

    private static string Serialize(IList<Tool> tools)
    {
        var info = (System.Text.Json.Serialization.Metadata.JsonTypeInfo<Tool>)McpJsonUtilities.DefaultOptions.GetTypeInfo(typeof(Tool));
        return string.Join("\n", tools.Select(t => JsonSerializer.Serialize(t, info)));
    }

    private static async Task<HttpStatusCode> PostDiscoverAsync(HttpClient http, string? token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent(
                """{"jsonrpc":"2.0","id":1,"method":"server/discover","params":{}}""", Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        if (token is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await http.SendAsync(request);
        return response.StatusCode;
    }
}
