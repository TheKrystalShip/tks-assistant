using System.Text.Json;

using Microsoft.Extensions.DependencyInjection;

using ModelContextProtocol;
using ModelContextProtocol.Protocol;

using TheKrystalShip.Agent.Mcp.Testing;

namespace TheKrystalShip.Agent.Mcp.Sample.Tests;

/// <summary>What the package does beyond the conformance suite, seen from the harness.</summary>
public sealed class SampleBehaviour
{
    private static AgentMcpHost<Program> Host(params string[] actions) =>
        new("sample", "sample", "person-1", actions);

    [Fact]
    public async Task The_assistants_own_token_reads_the_skills()
    {
        using var host = Host();
        await using var assistant = await host.ConnectAssistantAsync();

        var skills = await assistant.ListSkillsAsync();

        Assert.Equal("weeknight-dinners", Assert.Single(skills).Name);
    }

    [Fact]
    public async Task A_missing_argument_is_answered_naming_it()
    {
        using var host = Host(SampleActions.Edit);
        await using var person = await host.ConnectPersonAsync();

        var result = await person.CallAsync("delete_recipe", ToolArguments.Of());

        Assert.True(result.IsError);
        Assert.Contains("'id'", ((TextContentBlock)result.Content[0]).Text);
        Assert.NotNull(host.Services.GetRequiredService<SampleWorld>().Find("pancakes"));
    }

    [Fact]
    public async Task An_argument_of_the_wrong_type_is_answered_naming_what_was_sent()
    {
        using var host = Host();
        await using var person = await host.ConnectPersonAsync();

        var result = await person.CallAsync("list_recipes", ToolArguments.Of(("query", "pan"), ("limit", "many")));

        Assert.True(result.IsError);
        Assert.Contains("could not be read", ((TextContentBlock)result.Content[0]).Text);
        Assert.Contains("\"limit\":\"many\"", ((TextContentBlock)result.Content[0]).Text);
    }

    [Fact]
    public async Task A_person_lacking_the_action_is_refused_before_anyone_is_asked()
    {
        using var host = Host();
        var script = ElicitationScript.Replying("once");
        await using var person = await host.ConnectPersonAsync(script);

        var result = await person.CallAsync("delete_recipe", ToolArguments.Of(("id", "pancakes")));

        Assert.True(result.IsError);
        Assert.Contains("right to edit", ((TextContentBlock)result.Content[0]).Text);
        Assert.Empty(script.Seen);
        Assert.NotNull(host.Services.GetRequiredService<SampleWorld>().Find("pancakes"));
    }

    [Fact]
    public async Task A_call_reports_its_progress()
    {
        using var host = Host();
        await using var person = await host.ConnectPersonAsync();
        var progress = new ProgressLog();
        using var failsafe = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await person.CallAsync("list_recipes", ToolArguments.Of(("query", "pan")), progress: progress);

        var reported = Assert.Single(await progress.ReportedAsync(1, failsafe.Token));
        Assert.Equal("Searched the book", reported.Message);
        Assert.Equal(1, reported.Progress);
    }

    [Fact]
    public async Task A_call_without_its_provenance_is_refused()
    {
        using var host = Host();
        await using var person = await host.ConnectPersonAsync();

        var refused = await Assert.ThrowsAsync<ModelContextProtocol.McpProtocolException>(
            () => person.CallWithoutProvenanceAsync("list_recipes", ToolArguments.Of(("query", "pan"))));

        Assert.Contains("provenance", refused.Message);
    }

    [Fact]
    public async Task The_declared_permission_rule_is_in_the_agents_settings()
    {
        using var host = Host();
        await using var assistant = await host.ConnectAssistantAsync();

        var settings = await assistant.AgentSettingsAsync();

        Assert.Equal(12, settings!.Steps);
        var rule = Assert.Single(settings.Permissions!);
        Assert.Equal(("delete_recipe", "*", "ask", "Delete recipes"), (rule.Permission, rule.Pattern, rule.Action, rule.Title));
        var knowledge = settings.Knowledge!;
        Assert.Equal((5, true, true, 8_000), (knowledge.Documents, knowledge.Whole, knowledge.Links, knowledge.Budget));
        var floor = Assert.Single(knowledge.Floors!);
        Assert.Equal(("folder", 0.72, "embeddinggemma-2/q8_0", 256), (floor.Collection, floor.Floor, floor.Model, floor.Width));
        Assert.Null(settings.Memory);
    }

    [Fact]
    public void A_server_whose_knowledge_settings_have_a_fault_refuses_to_start_naming_the_field()
    {
        var refused = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddAgentMcp(o =>
        {
            o.Json = SampleJsonContext.Default;
            o.Application = "sample";
            o.Instructions = "You help.";
            o.Agent = new AgentSettings { Knowledge = new TheKrystalShip.Agent.Contracts.ProfileKnowledge { Documents = 30 } };
        }));

        Assert.Contains("knowledge.documents is 30", refused.Message);
    }

    private sealed class Described(AgentJson json, string name) : DescribedTool(json, new AgentToolDeclaration { Name = name, Description = "Does it." }, [])
    {
        protected override ValueTask<ToolOutcome> RunAsync(SentArguments args, ToolContext context) => ValueTask.FromResult(ToolOutcome.Text("Done."));
    }

    [Fact]
    public void A_described_tool_with_the_name_of_another_stops_the_start()
    {
        var refused = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddAgentMcp(o =>
        {
            o.Json = SampleJsonContext.Default;
            o.Application = "sample";
            o.Instructions = "You help.";
            o.AddTool(json => new Described(json, "do_it"));
            o.AddTool(json => new Described(json, "do_it"));
        }));

        Assert.Contains("'do_it' is declared twice", refused.Message);
    }

    [Fact]
    public async Task The_protected_resource_names_the_issuer()
    {
        using var host = Host();
        using var http = host.Http();

        var document = await http.GetStringAsync("/.well-known/oauth-protected-resource");

        var parsed = JsonSerializer.Deserialize(document, AgentMcpJsonContext.Default.ProtectedResourceDocument)!;
        Assert.Equal("sample", parsed.Resource);
        Assert.Equal([host.Issuer.Issuer], parsed.AuthorizationServers);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    public void A_question_takes_one_to_four_properties(int count)
    {
        var fields = Enumerable.Range(0, count).Select(i => (QuestionField)new TextQuestion("k" + i, "Q" + i)).ToArray();

        Assert.Throws<ArgumentException>(() => QuestionLimits.Check("Which?", fields));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    public void A_choice_takes_two_to_six_options(int options)
    {
        var choice = new ChoiceQuestion("k", "Q", [.. Enumerable.Range(0, options).Select(i => new QuestionOption("v" + i, "T" + i))]);

        Assert.Throws<ArgumentException>(() => QuestionLimits.Check("Which?", [choice]));
    }

    [Fact]
    public void A_question_in_the_limits_passes()
    {
        var choice = new MultiChoiceQuestion("k", "Q", [.. Enumerable.Range(0, 6).Select(i => new QuestionOption("v" + i, "T" + i))]);

        QuestionLimits.Check("Which?", [choice, new TextQuestion("note", "Anything else?")]);
    }

    [Fact]
    public void Sealed_state_opens_only_under_its_own_key()
    {
        var state = new RequestState { Subject = "person-1", Tool = "delete_recipe", ArgumentsHash = "abc", ExpiresAt = DateTimeOffset.UnixEpoch };
        var key = new byte[32];
        var other = new byte[32];
        other[0] = 1;

        var sealedState = RequestStateSealer.Seal(state, key);

        var opened = RequestStateSealer.Open(sealedState, key)!;
        Assert.Equal(("person-1", "delete_recipe", "abc", DateTimeOffset.UnixEpoch), (opened.Subject, opened.Tool, opened.ArgumentsHash, opened.ExpiresAt));
        Assert.Null(RequestStateSealer.Open(sealedState, other));
        Assert.Null(RequestStateSealer.Open(sealedState[..^2] + "AA", key));
        Assert.Null(RequestStateSealer.Open("not a state", key));
    }

    [Fact]
    public void Arguments_hash_the_same_in_any_order()
    {
        var one = JsonSerializer.SerializeToElement(ToolArguments.Of(("a", 1), ("b", "x")), AgentMcpJsonContext.Default.DictionaryStringJsonElement);
        var two = JsonSerializer.SerializeToElement(ToolArguments.Of(("b", "x"), ("a", 1)), AgentMcpJsonContext.Default.DictionaryStringJsonElement);
        var three = JsonSerializer.SerializeToElement(ToolArguments.Of(("a", 2), ("b", "x")), AgentMcpJsonContext.Default.DictionaryStringJsonElement);

        Assert.Equal(RequestStateSealer.HashArguments(one), RequestStateSealer.HashArguments(two));
        Assert.NotEqual(RequestStateSealer.HashArguments(one), RequestStateSealer.HashArguments(three));
    }

    [Fact]
    public async Task A_polled_event_type_reads_as_the_polling_person_and_resumes_after_its_cursor()
    {
        using var host = Host(SampleActions.Edit);
        await using var person = await host.ConnectPersonAsync();
        var world = host.Services.GetRequiredService<SampleWorld>();
        var arguments = ToolArguments.Of();

        var start = await person.PollEventAsync("recipe.cooked", arguments);
        Assert.Empty(start.Events);
        world.Cook("ramen", "person-1");
        world.Cook("pancakes", "person-1");

        var first = await person.PollEventAsync("recipe.cooked", arguments, start.Cursor, maxEvents: 1);
        Assert.Equal("cooked-1", Assert.Single(first.Events).EventId);
        Assert.True(first.HasMore);
        // The upstream saw the person's own bearer token: three dotted parts whose claims name the person.
        var parts = Assert.IsType<string>(world.LastReader).Split('.');
        Assert.Equal(3, parts.Length);
        var payload = System.Text.Encoding.UTF8.GetString(Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlDecode(parts[1]));
        Assert.Contains("\"sub\":\"person-1\"", payload);

        var rest = await person.PollEventAsync("recipe.cooked", arguments, first.Cursor);
        Assert.Equal("cooked-2", Assert.Single(rest.Events).EventId);
        Assert.Empty((await person.PollEventAsync("recipe.cooked", arguments, rest.Cursor)).Events);
    }

    [Fact]
    public async Task A_polled_event_type_is_not_streamed_and_nothing_is_published_to_it()
    {
        using var host = Host(SampleActions.Edit);
        await using var person = await host.ConnectPersonAsync();

        var stream = person.StreamEvents("recipe.cooked");
        var refused = await Assert.ThrowsAsync<McpProtocolException>(() => stream.Completion.WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.Equal(EventProtocol.Unsupported, (int)refused.ErrorCode);
        Assert.Throws<InvalidOperationException>(
            () => host.Services.GetRequiredService<AgentEventHub>().Publish("recipe.cooked", new RecipeCooked("ramen", "x")));
        var listed = Assert.Single((await person.ListEventsAsync()).Events, e => e.Name == "recipe.cooked");
        Assert.Equal([EventProtocol.PollMode], listed.Delivery);
    }

    [Fact]
    public async Task A_person_who_may_not_subscribe_to_a_polled_event_type_is_forbidden()
    {
        using var host = Host();
        await using var person = await host.ConnectPersonAsync();
        host.Services.GetRequiredService<SampleWorld>().Cook("ramen", "someone");

        // Without the action, subscribing is forbidden before the upstream is asked.
        var forbidden = await Assert.ThrowsAsync<McpProtocolException>(() => person.PollEventAsync("recipe.cooked"));
        Assert.Equal(EventProtocol.Forbidden, (int)forbidden.ErrorCode);
    }

    // ---- the assistant's own token is exactly a client's ---------------------------------------

    private static async Task<HttpResponseMessage> DiscoverAsync(HttpClient http, string? token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"server/discover","params":{}}""", System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        if (token is not null)
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        return await http.SendAsync(request);
    }

    [Fact]
    public async Task A_client_token_carrying_more_than_the_assistants_is_refused()
    {
        using var host = Host();
        using var http = host.Http();
        var client = new Dictionary<string, string> { ["tks_principal"] = "client" };

        Assert.Equal(System.Net.HttpStatusCode.OK, (await DiscoverAsync(http, host.AssistantToken())).StatusCode);

        // Another client's id, a sub that is not the assistant, an actor, actions, or a principal that is not "client".
        var another = host.Issuer.Mint("assistant", clientId: "another-client", claims: client);
        var notAssistantSub = host.Issuer.Mint("someone", clientId: "assistant", claims: client);
        var withActor = host.Issuer.Mint("assistant", clientId: "assistant", actor: "assistant", claims: client);
        var withActions = host.Issuer.Mint("assistant", clientId: "assistant", actions: [SampleActions.Edit], claims: client);
        var otherPrincipal = host.Issuer.Mint("assistant", clientId: "assistant", claims: new Dictionary<string, string> { ["tks_principal"] = "person" });
        foreach (var token in new[] { another, notAssistantSub, withActor, withActions, otherPrincipal })
            Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await DiscoverAsync(http, token)).StatusCode);
    }

    [Fact]
    public async Task An_unauthenticated_call_is_answered_with_the_protected_resource_metadata_address()
    {
        using var host = Host();
        using var http = host.Http();

        var refused = await DiscoverAsync(http, null);

        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, refused.StatusCode);
        var challenge = Assert.Single(refused.Headers.WwwAuthenticate);
        Assert.Equal("Bearer", challenge.Scheme);
        Assert.Equal($"resource_metadata=\"http://localhost{AgentMcpExtensions.ResourceMetadataPath}\"", challenge.Parameter);
        Assert.Equal(System.Net.HttpStatusCode.OK, (await http.GetAsync(AgentMcpExtensions.ResourceMetadataPath)).StatusCode);
    }

    [Fact]
    public async Task The_assistants_own_token_lists_the_event_types()
    {
        using var host = Host();
        await using var assistant = await host.ConnectAssistantAsync();

        Assert.NotEmpty((await assistant.ListEventsAsync()).Events);
    }

    [Fact]
    public async Task An_agent_that_declares_no_tool_lists_none()
    {
        using var host = new AgentMcpHost<Program>("sample", "sample", "person-1", [], services =>
        {
            // The sample's own tools are registered one by one, so an agent without any is the sample without them.
            foreach (var tool in services.Where(d => d.ServiceType == typeof(ModelContextProtocol.Server.McpServerTool)).ToList())
                services.Remove(tool);
        });
        await using var assistant = await host.ConnectAssistantAsync();

        Assert.Empty(await assistant.ListToolsAsync());
    }
}
