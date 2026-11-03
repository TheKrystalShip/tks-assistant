using System.Text.Json;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Agent.Plugin.SampleTools;

namespace TheKrystalShip.Agent.Plugin.Tests.Generated;

public class GeneratedToolTests
{
    private static readonly SamplePrincipal Writer = new();

    private static async Task<PluginToolResult> RunAsync(
        IPluginTool tool, string arguments, SamplePrincipal? principal = null, CardSerializer? cards = null,
        Func<string, Task>? onProgress = null)
    {
        var person = new PluginPerson("u1", "Una", principal);
        var context = PluginToolContext.ForTesting(person, tool.Name, cards: cards, onProgress: onProgress);
        return await tool.ExecuteAsync(JsonDocument.Parse(arguments).RootElement, context);
    }

    // ---- the schema -------------------------------------------------------------------------------------

    [Fact]
    public void The_schema_is_written_from_the_argument_record()
    {
        var tool = SampleCatalog.Search;

        tool.Name.Should().Be("search_things");
        tool.Class.Should().Be("search");
        tool.Deferred.Should().BeTrue();
        tool.ResultLimit.Should().Be(8000);
        tool.TimeoutSeconds.Should().Be(30);
        tool.Parallel.Should().BeTrue();
        tool.Description.Should().Be("Finds things by name.\n- Use when the person names one, even partly.\n- Not for \"things like X\".");
        tool.Parameters.GetRawText().Should().Be(
            """
            {"type":"object","properties":{
            "query":{"type":"string","description":"The name."},
            "sort":{"type":"string","enum":["popular","rating","newest_first"],"description":"How to order."},
            "limit":{"type":"integer","minimum":1,"maximum":20},
            "min_rating":{"type":"number"},
            "good_only":{"type":"boolean"},
            "genres":{"type":"array","items":{"type":"string"}},
            "years":{"type":"array","items":{"type":"integer"}},
            "raw":{"type":"string"}},
            "required":["query"]}
            """.ReplaceLineEndings("").Replace("\n", ""));
    }

    [Fact]
    public void A_class_of_settable_members_is_a_schema_too_and_only_required_members_are_required()
    {
        var tool = SampleCatalog.Tag;

        tool.Class.Should().Be("write");
        tool.Parallel.Should().BeFalse();
        tool.Replay.Should().BeFalse();
        tool.ResultLimit.Should().BeNull();
        tool.Parameters.GetRawText().Should().Be(
            """{"type":"object","properties":{"tag":{"type":"string","description":"The tag."},"note_to_self":{"type":"string"},"weight":{"type":"integer"}},"required":["tag"]}""");
    }

    [Fact]
    public void A_bound_the_type_already_holds_is_left_out_of_the_schema_and_a_map_is_an_object_of_text()
    {
        SampleCatalog.Bound.Parameters.GetRawText().Should().Be(
            """{"type":"object","properties":{"offset":{"type":"integer","minimum":1},"run":{"type":"integer","minimum":0},"below":{"type":"integer","maximum":10},"rate":{"type":"number","minimum":0.5},"sources":{"type":"object","additionalProperties":{"type":"string"},"description":"Where each value was found."}}}""");
    }

    [Fact]
    public async Task A_one_sided_range_is_enforced_on_the_side_it_names_and_a_map_is_read_as_text()
    {
        var read = await RunAsync(
            new BoundThing(),
            """{"offset":"3","run":0,"sources":{" ports ":" https://x.test ","max_players":8,"blank":"  ","gone":null}}""",
            Writer);

        read.IsError.Should().BeFalse();
        read.Text.Should().Be("offset=3;run=0;below=-;rate=-;sources=max_players=8|ports=https://x.test");

        (await RunAsync(new BoundThing(), """{"offset":0}""", Writer)).Text.Should().Be("""offset takes a whole number of at least 1; got '0'. You sent: {"offset":0}""");
        (await RunAsync(new BoundThing(), """{"below":11}""", Writer)).Text.Should().StartWith("below takes a whole number of at most 10; got '11'. You sent: ");
        (await RunAsync(new BoundThing(), """{"sources":"none"}""", Writer)).Text.Should().StartWith("sources takes an object of text values; got \"none\". You sent: ");
        (await RunAsync(new BoundThing(), """{"sources":{"ports":["a"]}}""", Writer)).Text.Should().StartWith("sources takes an object of text values; 'ports' is a list. You sent: ");
    }

    [Fact]
    public void A_tool_that_takes_nothing_has_an_object_schema_with_no_properties()
    {
        SampleCatalog.Inner.Parameters.GetRawText().Should().Be("""{"type":"object","properties":{}}""");
    }

    [Fact]
    public void A_tool_nested_in_a_type_is_registered_with_its_name()
    {
        new Wrapper.InnerThing().Name.Should().Be("inner_thing");
    }

    [Fact]
    public void A_generated_schema_passes_the_harnesss_own_validation()
    {
        var profile = new PluginProfile
        {
            Id = "notes",
            Tools =
            [
                SampleCatalog.Search, SampleCatalog.Tag,
                SampleCatalog.Inner, SampleCatalog.Fail,
            ],
        };

        Agent.Profiles.ProfileValidator.Validate(profile, new HashSet<string>()).Should().BeEmpty();
    }

    // ---- the reader ---------------------------------------------------------------------------------------

    [Fact]
    public async Task Arguments_as_a_model_writes_them_are_read_leniently()
    {
        var result = await RunAsync(
            new SearchThings(),
            """
            {"query":"  heat ","limit":"5","sort":"NEWEST-first","good_only":"false","min_rating":"7.5",
             "genres":"horror, thriller","years":["1995","2000.0"]}
            """,
            Writer);

        result.IsError.Should().BeFalse();
        result.Text.Should().Be("query=heat;sort=NewestFirst;limit=5;min=7.5;good=False;genres=horror|thriller;years=1995|2000;raw=-");
    }

    [Fact]
    public async Task A_blank_string_is_absent_unless_the_argument_is_verbatim()
    {
        var result = await RunAsync(new SearchThings(), """{"query":"x","sort":"  ","raw":"  keep  "}""", Writer);

        result.Text.Should().Be("query=x;sort=-;limit=10;min=-;good=True;genres=-;years=-;raw=[  keep  ]");
    }

    [Fact]
    public async Task A_name_matches_however_the_model_cases_it()
    {
        var result = await RunAsync(new SearchThings(), """{"Query":"x","goodOnly":false,"MIN_RATING":3}""", Writer);

        result.Text.Should().Be("query=x;sort=-;limit=10;min=3;good=False;genres=-;years=-;raw=-");
    }

    [Fact]
    public async Task A_missing_required_argument_is_answered_naming_it_and_its_description()
    {
        var result = await RunAsync(new SearchThings(), "{}", Writer);

        result.IsError.Should().BeTrue();
        result.Text.Should().Be("query is required: The name. You sent: {}");
    }

    [Fact]
    public async Task A_wrong_argument_shows_the_arguments_that_were_sent_compact_and_clipped()
    {
        var spaced = await RunAsync(new SearchThings(), """{ "query": "x",  "limit": "many" }""", Writer);
        spaced.Text.Should().EndWith("""You sent: {"limit":"many","query":"x"}""");

        var clipped = await RunAsync(new SearchThings(), $$"""{"query":"{{new string('a', 900)}}","limit":"many"}""", Writer);
        clipped.Text.Should().EndWith("…").And.HaveLength(clipped.Text.IndexOf("You sent: ", StringComparison.Ordinal) + "You sent: ".Length + 301);
    }

    [Theory]
    [InlineData("""{"query":"x","limit":"many"}""", "limit takes a whole number from 1 to 20; got 'many'.")]
    [InlineData("""{"query":"x","limit":50}""", "limit takes a whole number from 1 to 20; got '50'.")]
    [InlineData("""{"query":"x","limit":2.5}""", "limit takes a whole number from 1 to 20; got '2.5'.")]
    [InlineData("""{"query":"x","sort":"sideways"}""", "sort is 'sideways'; it has to be one of popular, rating, newest_first.")]
    [InlineData("""{"query":"x","good_only":"maybe"}""", "good_only takes true or false; got 'maybe'.")]
    [InlineData("""{"query":"x","min_rating":"high"}""", "min_rating takes a number; got 'high'.")]
    [InlineData("""{"query":"x","years":["1995","soon"]}""", "years takes a whole number; got 'soon'.")]
    [InlineData("""{"query":{"a":1}}""", "query takes a single value; got an object.")]
    public async Task A_wrong_argument_is_answered_naming_it_and_what_it_takes(string arguments, string expected)
    {
        var result = await RunAsync(new SearchThings(), arguments, Writer);

        result.IsError.Should().BeTrue();
        result.Text.Should().StartWith(expected + " You sent: ");
    }

    [Fact]
    public async Task The_first_wrong_argument_is_the_one_named()
    {
        var result = await RunAsync(new SearchThings(), """{"query":"x","limit":"many","sort":"sideways"}""", Writer);

        // Arguments are read in the order the record declares them.
        result.Text.Should().StartWith("sort is 'sideways'");
    }

    [Fact]
    public async Task Null_is_absent_and_arguments_the_tool_does_not_take_are_ignored()
    {
        var result = await RunAsync(new SearchThings(), """{"query":"x","sort":null,"limit":null,"surprise":1}""", Writer);

        result.IsError.Should().BeFalse();
        result.Text.Should().StartWith("query=x;sort=-;limit=10");
    }

    [Fact]
    public async Task A_member_of_a_class_that_is_not_required_is_zero_when_the_model_gives_none()
    {
        var result = await RunAsync(new TagThing(), """{"tag":"a","note_to_self":"b","weight":"4"}""", Writer);
        var bare = await RunAsync(new TagThing(), """{"tag":"a"}""", Writer);

        result.Text.Should().Be("tag=a;note=b;weight=4");
        bare.Text.Should().Be("tag=a;note=-;weight=0");
    }

    // ---- what a tool runs under -------------------------------------------------------------------------------

    [Fact]
    public async Task A_turn_with_nobody_signed_in_is_refused_before_the_handler()
    {
        var result = await RunAsync(new SearchThings(), """{"query":"x"}""", principal: null);

        result.IsError.Should().BeTrue();
        result.Text.Should().Be("Nobody is signed in for this turn, so nothing was done.");
    }

    [Fact]
    public async Task A_refusal_becomes_its_text_and_any_other_exception_a_call_that_could_not_finish()
    {
        var tool = new FailInWays(NullLogger<FailInWays>.Instance);

        var refused = await RunAsync(tool, """{"how":"refuse"}""", Writer);
        var thrown = await RunAsync(tool, """{"how":"throw"}""", Writer);

        refused.IsError.Should().BeTrue();
        refused.Text.Should().Be("That note does not exist.");
        thrown.IsError.Should().BeTrue();
        thrown.Text.Should().Be("fail_in_ways could not finish.").And.NotContain("secret");
    }

    [Fact]
    public async Task A_card_is_written_through_the_context_registered_for_cards()
    {
        var tool = new FailInWays(NullLogger<FailInWays>.Instance);
        var cards = new CardSerializer([SampleJson.Default]);

        var result = await RunAsync(tool, """{"how":"card"}""", Writer, cards);

        result.IsError.Should().BeFalse();
        result.Card!.Value.GetRawText().Should().Be("""{"count":3}""");
    }

    [Fact]
    public async Task A_card_no_context_knows_is_answered_as_a_call_that_could_not_finish()
    {
        var tool = new FailInWays(NullLogger<FailInWays>.Instance);

        var result = await RunAsync(tool, """{"how":"card"}""", Writer, cards: null);

        result.IsError.Should().BeTrue();
        result.Text.Should().Be("fail_in_ways could not finish.");
    }

    [Fact]
    public async Task Progress_reaches_the_context_the_tool_runs_in()
    {
        var steps = new List<string>();

        await RunAsync(new FailInWays(NullLogger<FailInWays>.Instance), """{"how":"progress"}""", Writer,
            onProgress: text => { steps.Add(text); return Task.CompletedTask; });

        steps.Should().Equal("halfway");
    }

    [Fact]
    public async Task Facts_write_an_unmeasured_value_as_unknown_and_never_as_zero()
    {
        var result = await RunAsync(new FailInWays(NullLogger<FailInWays>.Instance), """{"how":"facts"}""", Writer);

        result.Text.Should().Be("CPU: unknown\nPlayers: 4\nRunning: unknown\nPorts: unknown");
    }

    [Fact]
    public void Facts_write_each_kind_of_value_the_same_way_every_time()
    {
        var facts = new Facts()
            .Line("CPU", 12.5, "%")
            .Line("Memory", 1024L, " MB")
            .Line("Up", true)
            .Line("Since", new DateTimeOffset(2026, 10, 9, 16, 3, 0, TimeSpan.FromHours(2)))
            .Line("Ports", ["25565", "25575"])
            .Line("Backups", Array.Empty<string>())
            .Line("Note", "  ")
            .Blank()
            .Text("Done.");

        facts.ToString().Should().Be(
            "CPU: 12.5%\nMemory: 1024 MB\nUp: yes\nSince: 2026-10-09 16:03 +02:00\nPorts: 25565, 25575\nBackups: none\nNote: unknown\n\nDone.");
    }

    // ---- the registry ---------------------------------------------------------------------------------------------

    [Fact]
    public void The_registry_declares_every_tool_of_the_assembly_in_catalog_order()
    {
        var services = new ServiceCollection();
        SampleCatalog.Register(services.AddAssistantPlugin(o => o.PluginId = "samples"));

        var provider = services.BuildServiceProvider();
        var declared = provider.GetRequiredService<ProfileDeclarations>().Tools.Select(t => t.Name).ToList();

        // The tools' Order first, then their file path, then their position in the file.
        declared.Should().Equal("tag_thing", "inner_thing", "fail_in_ways", "bound_thing", "search_things");
        provider.GetServices<IPluginTool>().Select(t => t.Name).Should().BeEquivalentTo(declared);
    }
}
