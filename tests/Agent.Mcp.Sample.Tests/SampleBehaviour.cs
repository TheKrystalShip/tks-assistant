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
        new("sample", "person-1", actions);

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
}
