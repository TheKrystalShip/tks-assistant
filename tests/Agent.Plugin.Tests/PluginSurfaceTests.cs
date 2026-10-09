using System.Net;
using System.Text.Json;

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;

using TheKrystalShip.Agent.Plugin.Tests.Notes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace TheKrystalShip.Agent.Plugin.Tests;

/// <summary>What a plugin needs of the package beyond the happy path: its own tool tests, its sign-in's refusals, a profile the harness rejects.</summary>
public class PluginSurfaceTests
{
    // ---- a context for a plugin's own tests ---------------------------------------------------

    [Fact]
    public async Task A_tool_can_be_run_in_a_test_context_with_progress_captured()
    {
        var steps = new List<string>();
        var context = PluginToolContext.ForTesting(
            new PluginPerson("u9", "Una", new NotesPrincipal(CanWrite: true)), tool: "add_note",
            onProgress: text =>
            {
                steps.Add(text);
                return Task.CompletedTask;
            });
        var tool = new TestTool("import", async (_, ctx) =>
        {
            await ctx.ReportProgressAsync("reading");
            return PluginToolResult.Ok($"{ctx.Person.Subject} {ctx.Tool} {ctx.PrincipalAs<NotesPrincipal>()!.CanWrite}");
        });

        var result = await tool.ExecuteAsync(JsonDocument.Parse("{}").RootElement, context);

        result.Text.Should().Be("u9 add_note True");
        steps.Should().Equal("reading");
    }

    [Fact]
    public void A_test_context_stages_an_action_without_a_harness()
    {
        var context = PluginToolContext.ForTesting();

        var staged = context.Stage("clear", "notes", "Clear all notes?", _ => Task.FromResult(new StagedResult { Text = "done" }));

        staged.Pending.Should().NotBeNull();
        staged.Text.Should().Contain("has not run");
    }

    [Fact]
    public async Task A_test_context_without_a_progress_sink_drops_reports()
    {
        var context = PluginToolContext.ForTesting();

        var report = () => context.ReportProgressAsync("anything");

        await report.Should().NotThrowAsync();
    }

    // ---- the sign-in's refusals ---------------------------------------------------------------

    private sealed class ModalPeople : IPluginPeople
    {
        public ValueTask<PluginPerson?> ResolveAsync(HttpContext http) => http.Request.Headers["X-Mode"].ToString() switch
        {
            "forbidden" => throw PluginSignInException.Forbidden("Your account may not use the assistant."),
            "upstream" => throw PluginSignInException.UpstreamUnavailable("The sign-in service did not answer."),
            _ => ValueTask.FromResult<PluginPerson?>(new PluginPerson("u1", "Una")),
        };
    }

    private static Action<IServiceCollection> Modal => services =>
    {
        services.RemoveAll<IPluginPeople>();
        services.AddSingleton<IPluginPeople, ModalPeople>();
    };

    [Theory]
    [InlineData("forbidden", HttpStatusCode.Forbidden, "forbidden", "Your account may not use the assistant.")]
    [InlineData("upstream", HttpStatusCode.BadGateway, "upstream-unavailable", "The sign-in service did not answer.")]
    public async Task A_sign_in_that_refuses_is_a_403_or_a_502_with_its_own_sentence(
        string mode, HttpStatusCode status, string code, string sentence)
    {
        await using var fx = await new PluginFixture(services: Modal).StartAsync();
        using var browser = fx.Plugin.GetTestClient();
        browser.DefaultRequestHeaders.Add("X-Mode", mode);

        var response = await browser.GetAsync("/assistant/conversations");

        response.StatusCode.Should().Be(status);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        body.GetProperty("code").GetString().Should().Be(code);
        body.GetProperty("error").GetString().Should().Be(sentence);
    }

    [Fact]
    public async Task A_sign_in_that_vouches_still_reaches_the_route()
    {
        await using var fx = await new PluginFixture(services: Modal).StartAsync();
        using var browser = fx.Plugin.GetTestClient();

        var response = await browser.GetAsync("/assistant/conversations");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    // ---- a profile the harness rejects --------------------------------------------------------

    [Fact]
    public async Task A_profile_the_harness_rejects_stops_the_plugin_starting_and_says_why()
    {
        await using var fx = new PluginFixture(services: s =>
        {
            s.AddSingleton<IPluginTool>(new TestTool("remember", (_, _) => ValueTask.FromResult(PluginToolResult.Ok("x"))));
            s.PostConfigure<AssistantPluginOptions>(o =>
            {
                var loaded = PluginProfileLoader.Load(o.Directory, o.PluginId, o.Version);
                var clash = loaded.Tools[0] with { Name = "remember" };
                o.Profile = loaded with { Tools = [.. loaded.Tools, clash] };
            });
        });

        var start = () => fx.StartAsync();

        var thrown = await start.Should().ThrowAsync<InvalidOperationException>();
        thrown.Which.Message.Should().Contain("refused the profile of plugin 'notes'").And.Contain("remember");
    }
}
