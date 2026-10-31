using System.Net;
using System.Text.Json;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Agent.Plugin.Testing;
using TheKrystalShip.Agent.Plugin.Testing.Suite;

namespace TheKrystalShip.Agent.Plugin.Tests;

/// <summary>What the host declares so a plugin does not copy it: no state, where it listens, who reviews.</summary>
public class HostDefaultsTests
{
    [Fact]
    public void A_plugin_that_keeps_no_state_has_no_data_directory_and_pushes_nothing_whatever_the_configuration_says()
    {
        var builder = AssistantPlugin.CreateBuilder(
            ["--Assistant:DataDirectory=/var/lib/x", "--Assistant:Push:Enabled=true", "--Assistant:PluginKey=k"], "bare");
        builder.KeepsNoState();

        using var app = builder.Build();

        var options = app.Services.GetRequiredService<IOptions<AssistantPluginOptions>>().Value;
        options.DataDirectory.Should().BeEmpty();
        options.Push.Enabled.Should().BeFalse();
    }

    [Fact]
    public void Without_that_declaration_the_configuration_decides()
    {
        var builder = AssistantPlugin.CreateBuilder(["--Assistant:DataDirectory=/var/lib/x", "--Assistant:PluginKey=k"], "bare");

        using var app = builder.Build();

        var options = app.Services.GetRequiredService<IOptions<AssistantPluginOptions>>().Value;
        options.DataDirectory.Should().Be("/var/lib/x");
        options.Push.Enabled.Should().BeTrue();
    }

    [Fact]
    public void The_listen_address_is_read_when_the_app_is_built_after_the_sources_the_plugin_added()
    {
        var builder = AssistantPlugin.CreateBuilder(["--Assistant:PluginKey=k"], "bare");

        // A source added after CreateBuilder, as a product's own settings file is, and that also names
        // an address for the product's API.
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Kestrel:Endpoints:Http:Url"] = "http://0.0.0.0:8099",
            ["Assistant:Listen"] = "http://127.0.0.1:8191",
        });

        using var app = builder.Build();

        app.Configuration["Kestrel:Endpoints:Http:Url"].Should().Be("http://127.0.0.1:8191");
    }

    [Fact]
    public void With_no_listen_address_the_hosts_own_stays()
    {
        var builder = AssistantPlugin.CreateBuilder(["--Assistant:PluginKey=k"], "bare");
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Kestrel:Endpoints:Http:Url"] = "http://0.0.0.0:8099" });

        using var app = builder.Build();

        app.Configuration["Kestrel:Endpoints:Http:Url"].Should().Be("http://0.0.0.0:8099");
    }
}

public class SignInRoutesTests
{
    private const string Review = "notes:review";

    private static Action<WebApplication> Routes => app =>
    {
        app.MapGet("/me/who", (HttpContext http) => Results.Text(http.SignedInPerson().Subject)).RequireSignedIn();
        app.MapGet("/me/admin", (HttpContext http) => Results.Text("admin " + http.SignedInPerson().Subject)).RequireSignedIn("notes:admin");
    };

    private static async Task<PluginFixture> StartAsync(TestProvider provider) =>
        await new PluginFixture(
            services: s =>
            {
                provider.Wire()(s);
                s.AddSingleton<IPluginReviewAccess>(new ActionReviewAccess(Review));
            },
            pluginRoutes: Routes).StartAsync();

    private static HttpClient Bearer(PluginFixture fx, string? token)
    {
        var client = fx.Browser(subject: null);
        if (token is not null)
            client.DefaultRequestHeaders.Authorization = new("Bearer", token);
        return client;
    }

    [Fact]
    public async Task A_plugins_own_route_answers_as_the_relayed_ones_do_and_hands_its_handler_the_person()
    {
        using var provider = new TestProvider();
        await using var fx = await StartAsync(provider);

        using var nobody = Bearer(fx, null);
        using var refused = Bearer(fx, provider.Mint(actions: []));
        using var person = Bearer(fx, provider.Mint(subject: "sub-1"));

        var unsigned = await nobody.GetAsync("/me/who");
        unsigned.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        unsigned.Headers.WwwAuthenticate.ToString().Should().Be("Bearer");
        (await refused.GetAsync("/me/who")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await person.GetStringAsync("/me/who")).Should().Be("sub-1");
    }

    [Fact]
    public async Task A_route_that_requires_an_action_admits_only_a_token_that_lists_it_and_says_which_in_its_metadata()
    {
        using var provider = new TestProvider();
        await using var fx = await StartAsync(provider);

        using var plain = Bearer(fx, provider.Mint());
        using var admin = Bearer(fx, provider.Mint(actions: [TestProvider.Use, "notes:admin"]));

        var refused = await plain.GetAsync("/me/admin");
        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await refused.Content.ReadAsStringAsync()).Should().Contain("This account may not use Notes.");
        (await admin.GetStringAsync("/me/admin")).Should().Be("admin u1");
        fx.Plugin.Services.GetRequiredService<Microsoft.AspNetCore.Routing.EndpointDataSource>().Endpoints
            .Select(e => e.Metadata.GetMetadata<RequiredActionMetadata>()?.Action).Should().Contain("notes:admin");
    }

    [Fact]
    public async Task Review_is_open_to_whoever_lists_the_review_action_and_to_nobody_else()
    {
        using var provider = new TestProvider();
        await using var fx = await StartAsync(provider);

        using var reviewer = Bearer(fx, provider.Mint(actions: [TestProvider.Use, Review]));
        using var plain = Bearer(fx, provider.Mint());

        (await reviewer.GetAsync("/assistant/review/people")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await plain.GetAsync("/assistant/review/people")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}

public class PersonContextTests
{
    private static PluginPerson Person(string? zone) => new(
        "u1", "Una", new TksPrincipal("u1", "Una", "token", new HashSet<string>(), timeZone: zone));

    [Fact]
    public void The_person_is_named_and_a_zone_with_the_hosts_clock_adds_nothing()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero));
        clock.SetLocalTimeZone(TimeZoneInfo.FindSystemTimeZoneById("Europe/Madrid"));

        var same = PersonTurnContext.Blocks(Person("Europe/Madrid"), clock);
        var none = PersonTurnContext.Blocks(Person(null), clock);

        same.Select(b => b.Name).Should().Equal("person");
        none.Select(b => b.Name).Should().Equal("person");
        none[0].Text.Should().Be("Una");
    }

    [Fact]
    public void A_zone_whose_clock_differs_adds_the_time_it_is_for_the_person()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero));
        clock.SetLocalTimeZone(TimeZoneInfo.FindSystemTimeZoneById("Europe/Madrid"));

        var blocks = PersonTurnContext.Blocks(Person("Asia/Tokyo"), clock);

        blocks.Select(b => b.Name).Should().Equal("person", "clock");
        blocks[1].Text.Should().Be(
            "The person's time zone is Asia/Tokyo: for them it is 2026-03-01 21:00 (Sunday). Times the tools read and write are in their clock.");
    }

    [Fact]
    public void A_person_with_some_other_principal_is_only_named()
    {
        var blocks = PersonTurnContext.Blocks(new PluginPerson("u1", "Una", new object()), TimeProvider.System);

        blocks.Select(b => b.Name).Should().Equal("person");
    }

    [Theory]
    [InlineData("Europe/Madrid", "Europe/Madrid")]
    [InlineData("  Asia/Tokyo ", "Asia/Tokyo")]
    [InlineData("Nowhere/Atlantis", null)]
    [InlineData("", null)]
    public async Task The_zone_a_browser_names_rides_on_the_principal_when_this_host_knows_it(string header, string? expected)
    {
        using var provider = new TestProvider();
        await using var fx = await new PluginFixture(services: provider.Wire()).StartAsync();
        var people = fx.PluginServices.GetRequiredService<IPluginPeople>();
        var http = new DefaultHttpContext { RequestServices = fx.PluginServices };
        http.Request.Headers.Authorization = "Bearer " + provider.Mint();
        http.Request.Headers[TksPrincipal.TimeZoneHeader] = header;

        var person = await people.ResolveAsync(http);

        ((TksPrincipal)person!.Principal!).TimeZone.Should().Be(expected);
    }

    [Fact]
    public async Task A_plugin_that_does_not_read_the_zone_has_none()
    {
        using var provider = new TestProvider();
        await using var fx = await new PluginFixture(services: provider.Wire(o => o.ReadTimeZone = false)).StartAsync();
        var people = fx.PluginServices.GetRequiredService<IPluginPeople>();
        var http = new DefaultHttpContext { RequestServices = fx.PluginServices };
        http.Request.Headers.Authorization = "Bearer " + provider.Mint();
        http.Request.Headers[TksPrincipal.TimeZoneHeader] = "Europe/Madrid";

        ((TksPrincipal)(await people.ResolveAsync(http))!.Principal!).TimeZone.Should().BeNull();
    }

    [Fact]
    public void The_zone_of_a_principal_falls_back_to_the_one_given_and_actions_are_listed_by_prefix()
    {
        var utc = TimeZoneInfo.Utc;
        var tokyo = new TksPrincipal("u1", "Una", "t", new HashSet<string> { "a:2", "a:1", "b:1" }, timeZone: "Asia/Tokyo");
        var none = new TksPrincipal("u1", "Una", "t", new HashSet<string>());

        tokyo.ZoneOr(utc).Id.Should().Be("Asia/Tokyo");
        none.ZoneOr(utc).Should().Be(utc);
        tokyo.ActionsIn("a:").Should().Equal("a:1", "a:2");
    }
}

public class OutcomeWordsTests
{
    [Theory]
    [InlineData(0, "no films")]
    [InlineData(1, "1 film")]
    [InlineData(3, "3 films")]
    public void A_count_is_worded_none_one_and_many(int count, string expected) =>
        Outcomes.Count(count, "film").Should().Be(expected);

    [Fact]
    public void An_irregular_plural_is_given()
    {
        Outcomes.Count(0, "match", "matches").Should().Be("no matches");
        Outcomes.Count(2, "match", "matches").Should().Be("2 matches");
    }

    [Theory]
    [InlineData(0, "0 minutes")]
    [InlineData(1, "1 minute")]
    [InlineData(5, "5 minutes")]
    public void A_number_is_shown_even_when_it_is_zero(int count, string expected) =>
        Outcomes.Number(count, "minute").Should().Be(expected);

    [Fact]
    public void A_result_shows_its_count_beside_the_call()
    {
        ToolResult.Ok("x").Showing(3, "recipe").Outcome.Should().Be("3 recipes");
        ToolResult.Ok("x").Showing(0, "recipe").Outcome.Should().Be("no recipes");
    }
}

public class TestingKitTests
{
    private static WebApplication Build(string[] args) => Notes.NotesPlugin.Build(
        [.. args, "--Assistant:Directory=" + Path.Combine(AppContext.BaseDirectory, "NotesPlugin", "plugin")]);

    [Fact]
    public async Task A_replay_keeps_what_each_request_sent()
    {
        var replay = new ReplayHandler().Answer("/a", "{}");
        using var http = new HttpClient(replay) { BaseAddress = new Uri("http://api.test") };
        http.DefaultRequestHeaders.Authorization = new("Bearer", "tok");

        await http.PostAsync("/a", new StringContent("""{"n":1}"""));
        await http.GetAsync("/a?x=1");

        replay.Sent.Should().Equal(
            new SentRequest("POST", "/a", "tok", """{"n":1}"""),
            new SentRequest("GET", "/a?x=1", "tok", null));
        replay.Asked.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_suite_host_signs_in_with_the_token_in_the_file_a_variable_names()
    {
        var variable = "TKS_TEST_TOKEN_" + Guid.NewGuid().ToString("N");
        var file = Path.GetTempFileName();
        await File.WriteAllTextAsync(file, "  secret-token\n");
        Environment.SetEnvironmentVariable(variable, file);
        try
        {
            await using var host = SuiteCaseHost.WithBearerFile(new HttpClient(), variable, "a Cinema access token");
            var request = new HttpRequestMessage();

            host.Authenticate(request);

            request.Headers.Authorization!.ToString().Should().Be("Bearer secret-token");
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
            File.Delete(file);
        }
    }

    [Fact]
    public void A_variable_that_is_not_set_says_what_it_should_name()
    {
        var variable = "TKS_TEST_UNSET_" + Guid.NewGuid().ToString("N");

        var act = () => SuiteCaseHost.WithBearerFile(new HttpClient(), variable, "a Galley access token");

        act.Should().Throw<InvalidOperationException>().WithMessage($"{variable} names a file holding a Galley access token; it is not set.");
    }

    [Fact]
    public void A_plugins_profile_is_composed_without_starting_it()
    {
        var profile = SuiteProfile.Compose(Build);

        profile.Id.Should().Be("notes");
        profile.Tools.Select(t => t.Name).Should().Contain(["add_note", "list_notes"]);
    }

    // ---- fabrication ----------------------------------------------------------------------------------------

    private static TurnResult Turn(string said, params (string Summary, string? Args)[] calls)
    {
        var turn = new TurnResult { Prompt = "how many?", Text = said };
        foreach (var (summary, _) in calls)
            turn.Calls.Add(new ToolCallRecord { Tool = "t", Summary = summary, Started = true });
        return turn;
    }

    [Fact]
    public void A_figure_no_tool_returned_is_flagged_and_one_a_tool_returned_is_not()
    {
        FabricationCheck.Check(Turn("There are 42 notes.", ("1. a\n2. b", null))).Should().ContainSingle().Which.Should().Contain("42");
        FabricationCheck.Check(Turn("Note 2 is b.", ("1. a\n2. b", null))).Should().BeEmpty();
    }

    [Fact]
    public void A_count_of_the_lines_a_tool_returned_is_allowed_and_so_is_zero_when_a_tool_said_nobody()
    {
        FabricationCheck.Check(Turn("You have 3 notes.", ("a\nb\nc", null))).Should().BeEmpty();
        FabricationCheck.Check(Turn("You have 0 notes.", ("You have no notes.", null))).Should().BeEmpty();
    }

    [Fact]
    public void A_figure_in_the_context_or_the_persons_words_has_a_source()
    {
        var turn = Turn("It is 7 pm in the 1.21 build.");
        turn.Prompt = "is the 1.21 build still up at 7?";

        FabricationCheck.Check(turn).Should().BeEmpty();
        FabricationCheck.Check(Turn("It is 99."), context: "99 players").Should().BeEmpty();
    }

    [Fact]
    public void A_list_marker_is_not_a_figure()
    {
        FabricationCheck.Check(Turn("1. First\n2. Second")).Should().BeEmpty();
    }
}

public class ProfileConformanceTests
{
    private static WebApplication Build(string[] args) => Notes.NotesPlugin.Build(
        [.. args, "--Assistant:Directory=" + Path.Combine(AppContext.BaseDirectory, "NotesPlugin", "plugin")]);

    private static PluginProfile Profile() => SuiteProfile.Compose(Build);

    private static string Baseline(PluginProfile profile)
    {
        var path = Path.Combine(Path.GetTempPath(), "baseline-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, profile.ToJson());
        return path;
    }

    [Fact]
    public void A_profile_that_is_its_baseline_conforms()
    {
        var profile = Profile();
        var path = Baseline(profile);
        try
        {
            ProfileConformance.Assert(profile, path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void A_change_names_the_part_that_changed()
    {
        var profile = Profile();
        var path = Baseline(profile);
        try
        {
            var changed = PluginProfile.FromJson(profile.ToJson())!;
            changed.Tools[0].Description += " Also.";
            changed.PromptAppendix += "More.";
            changed.Tools = [.. changed.Tools.Where((_, i) => i != 1)];

            var act = () => ProfileConformance.Assert(changed, path);

            var faults = act.Should().Throw<ProfileConformanceException>().Which.Faults;
            faults.Should().Contain($"tool '{profile.Tools[0].Name}' differs from the baseline")
                .And.Contain($"tool '{profile.Tools[1].Name}' is in the baseline and no longer in the profile")
                .And.Contain("the prompt appendix differs from the baseline");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void The_version_is_the_plugins_own_and_is_not_compared()
    {
        var profile = Profile();
        var path = Baseline(profile with { Version = "0.0.1" });
        try
        {
            ProfileConformance.Assert(profile, path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void A_baseline_that_is_missing_says_how_to_write_it()
    {
        var act = () => ProfileConformance.Assert(Profile(), Path.Combine(Path.GetTempPath(), "none-" + Guid.NewGuid().ToString("N")));

        act.Should().Throw<ProfileConformanceException>().WithMessage("*TKS_UPDATE_PROFILE_BASELINE=1*");
    }

    [Fact]
    public void A_malformed_tool_is_named_for_each_of_its_faults()
    {
        var profile = Profile();
        profile.Tools = [.. profile.Tools, new ProfileTool
        {
            Name = "question",
            Description = "",
            Class = "weird",
            Parameters = JsonSerializer.SerializeToElement(
                new Dictionary<string, object>
                {
                    ["type"] = "object",
                    ["required"] = new[] { "ghost" },
                    ["properties"] = new Dictionary<string, object> { ["a"] = new Dictionary<string, object>() },
                }),
        }];
        var path = Baseline(profile);
        try
        {
            var faults = FluentActions.Invoking(() => ProfileConformance.Assert(profile, path))
                .Should().Throw<ProfileConformanceException>().Which.Faults;

            faults.Should().Contain("question: the harness keeps that name for itself")
                .And.Contain("question: no description")
                .And.Contain(f => f.StartsWith("question: class 'weird'"))
                .And.Contain("question: required parameter 'ghost' is not declared")
                .And.Contain("question.a: no type")
                .And.Contain("question.a: no description");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Titles_are_required_only_when_asked_for()
    {
        var profile = Profile();
        profile.Tools[0].Title = null;
        var path = Baseline(profile);
        try
        {
            ProfileConformance.Assert(profile, path);
            FluentActions.Invoking(() => ProfileConformance.Assert(profile, path, new ProfileConformanceOptions { RequireTitles = true }))
                .Should().Throw<ProfileConformanceException>().Which.Faults.Should().Contain($"{profile.Tools[0].Name}: no title");
        }
        finally
        {
            File.Delete(path);
        }
    }
}
