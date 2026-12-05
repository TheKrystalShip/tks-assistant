using System.Net;
using System.Net.Http.Json;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Person;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// What the assistant knows about a person beside its memories: the profile's typed fields, read before every turn's
/// conversation, and the situations, read in every turn's reminder; written by the model's tools and the person routes.
/// </summary>
public class PersonTests
{
    private const string Una = "user-1";

    private static PluginProfile Reading(params string[] groups) => Profiles.Kgsm() with { PersonGroups = groups };

    private static async Task<HttpResponseMessage> SetAsync(
        HarnessFixture fx, string key, PersonFactWrite write, string? plugin = HarnessFixture.KgsmKey)
    {
        using var client = fx.Client(plugin);
        return await client.PutAsJsonAsync(HarnessRoutes.PersonFact(Una, key), write, AgentContractsJsonContext.Default.PersonFactWrite);
    }

    private static async Task<PersonProfile> ReadAsync(HarnessFixture fx, string? plugin = HarnessFixture.KgsmKey)
    {
        using var client = fx.Client(plugin);
        return (await client.GetFromJsonAsync(HarnessRoutes.Person(Una), AgentContractsJsonContext.Default.PersonProfile))!;
    }

    private static async Task<IReadOnlyList<Frame>> TurnAsync(HarnessFixture fx, string hash, string messageId = "m1")
    {
        await using var stream = await fx.OpenTurnAsync(hash, messageId);
        return await stream.ReadToEndAsync();
    }

    // ---- the fields ---------------------------------------------------------------------------

    [Fact]
    public void The_base_fields_are_sound_and_every_plugin_reads_the_core_group()
    {
        PersonFieldCatalog.Base.SelectMany(PersonFieldCatalog.FieldProblems).Should().BeEmpty();
        PersonFieldCatalog.Base.Select(f => f.Key).Should().OnlyHaveUniqueItems();
        PersonFieldCatalog.Base.Should().OnlyContain(f => f.Question.Length > 0);
        PersonFieldCatalog.Base.Where(f => f.Group == "health").Should().NotBeEmpty().And.OnlyContain(f => f.DeviceOnly == true);

        PersonFieldCatalog.For(Profiles.Kgsm()).Select(f => f.Field.Group).Should().OnlyContain(g => g == PersonGroups.Core);

        // Quiet hours hold what every agent tells the person, so every agent reads them and every site's form shows them.
        PersonFieldCatalog.For(Profiles.Kgsm()).Select(f => f.Key).Should().Contain(TheKrystalShip.Harness.Turns.QuietHours.Field);
        PersonFieldCatalog.Base.Single(f => f.Key == TheKrystalShip.Harness.Turns.QuietHours.Field).Group.Should().Be(PersonGroups.Core);
        PersonFieldCatalog.For(Reading("places")).Select(f => f.Key).Should().Contain(["name", "home", "places"]);
    }

    [Fact]
    public void A_plugins_own_fields_follow_the_base_ones_filed_under_its_id()
    {
        var profile = Profiles.Kgsm() with
        {
            PersonFields = [new PersonField { Key = "games", Label = "Plays", Type = PersonFieldTypes.Text }],
        };

        var fields = PersonFieldCatalog.For(profile);

        fields[^1].Should().Match<ReadField>(f => f.Key == "games" && f.StoreKey == "kgsm.games");
        fields.Where(f => f.Key == "name").Should().ContainSingle().Which.StoreKey.Should().Be("name");
    }

    [Fact]
    public async Task A_profile_with_unsound_person_fields_is_refused_naming_each()
    {
        await using var fx = new HarnessFixture();
        var profile = Profiles.Kgsm() with
        {
            PersonGroups = ["hobbies"],
            PersonFields =
            [
                new PersonField { Key = "name", Label = "Name" },
                new PersonField { Key = "level", Label = "Level", Type = PersonFieldTypes.Choice, Options = ["one"] },
                new PersonField { Key = "Bad Key", Label = "" },
            ],
        };

        var refused = (await fx.Services.GetRequiredService<LocalHarness>().RegisterProfileAsync("kgsm", profile, CancellationToken.None)).Refusal!;

        refused.Error.Should().Be(HarnessErrors.ProfileInvalid);
        var problems = refused.Problems!;
        problems.Should().Contain(p => p.Contains("'hobbies'"))
            .And.Contain(p => p.Contains("personFields[0]") && p.Contains("base field"))
            .And.Contain(p => p.Contains("personFields[1]") && p.Contains("2 to"))
            .And.Contain(p => p.Contains("personFields[2]") && p.Contains("key 'Bad Key'"))
            .And.Contain(p => p.Contains("personFields[2] label"));
    }

    [Fact]
    public void A_profile_that_declares_no_person_fields_hashes_as_one_written_before_them()
    {
        var profile = Profiles.Kgsm();

        profile.ToJson().Should().NotContain("person");
    }

    // ---- the routes ---------------------------------------------------------------------------

    [Fact]
    public async Task A_field_set_through_one_plugin_is_read_through_another_in_its_stored_form()
    {
        await using var fx = new HarnessFixture();
        await fx.RegisterAsync(Profiles.Kgsm());

        (await SetAsync(fx, "name", new PersonFactWrite { Value = "  Heisen " })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await SetAsync(fx, "units", new PersonFactWrite { Value = "Metric" })).StatusCode.Should().Be(HttpStatusCode.OK);

        var read = await ReadAsync(fx, HarnessFixture.MoviesKey);
        read.Facts.Select(f => (f.Key, f.Value)).Should().Equal(("name", "Heisen"), ("units", "metric"));
        read.Facts[0].Plugin.Should().Be("kgsm");
        read.Fields.Should().Contain(f => f.Key == "call-them");
    }

    [Fact]
    public async Task A_field_outside_what_the_plugin_reads_is_not_found_and_a_value_of_the_wrong_form_says_the_form()
    {
        await using var fx = new HarnessFixture();
        await fx.RegisterAsync(Profiles.Kgsm());

        var home = await SetAsync(fx, "home", new PersonFactWrite { Value = "Girona" });
        var units = await SetAsync(fx, "units", new PersonFactWrite { Value = "furlongs" });

        home.StatusCode.Should().Be(HttpStatusCode.NotFound);
        units.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await units.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.HarnessError))!.Message
            .Should().Contain("metric, imperial");
    }

    [Fact]
    public async Task A_list_is_written_whole_and_cleared_when_written_empty()
    {
        await using var fx = new HarnessFixture();
        await fx.RegisterAsync(Reading("people"));

        var people = await SetAsync(fx, "people", new PersonFactWrite
        {
            Entries = [new PersonEntry { Name = "Ana", Relation = "sister", Birthday = "05-02" }, new PersonEntry { Name = "Marc", Relation = "boss" }],
        });
        people.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadAsync(fx)).Facts.Single().Entries!.Select(e => e.Name).Should().Equal("Ana", "Marc");

        await SetAsync(fx, "people", new PersonFactWrite { Entries = [] });
        (await ReadAsync(fx)).Facts.Should().BeEmpty();
    }

    [Fact]
    public async Task Clearing_a_field_is_idempotent()
    {
        await using var fx = new HarnessFixture();
        await fx.RegisterAsync(Profiles.Kgsm());
        await SetAsync(fx, "name", new PersonFactWrite { Value = "Heisen" });
        using var client = fx.Client();

        (await client.DeleteAsync(HarnessRoutes.PersonFact(Una, "name"))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.DeleteAsync(HarnessRoutes.PersonFact(Una, "name"))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await ReadAsync(fx)).Facts.Should().BeEmpty();
    }

    [Fact]
    public async Task A_plugins_own_field_is_read_by_that_plugin_alone()
    {
        await using var fx = new HarnessFixture();
        await fx.RegisterAsync(Profiles.Kgsm() with
        {
            PersonFields = [new PersonField { Key = "games", Label = "Plays", Type = PersonFieldTypes.Text }],
        });

        (await SetAsync(fx, "games", new PersonFactWrite { Value = "Terraria" })).StatusCode.Should().Be(HttpStatusCode.OK);

        (await ReadAsync(fx)).Facts.Single().Should().Match<PersonFact>(f => f.Key == "games" && f.Value == "Terraria");
        (await ReadAsync(fx, HarnessFixture.MoviesKey)).Facts.Should().BeEmpty();
    }

    // ---- in a turn ----------------------------------------------------------------------------

    [Fact]
    public async Task The_profile_stands_between_the_system_prompt_and_the_conversation_and_never_in_the_system_prompt()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Reading("places"));
        await SetAsync(fx, "name", new PersonFactWrite { Value = "Heisen" });
        await SetAsync(fx, "home", new PersonFactWrite { Value = "Carrer Major 3, Girona" });

        await TurnAsync(fx, hash);

        var messages = fx.Scheduler.Requests.Single().Messages;
        messages[0].Role.Should().Be(LlmRole.System);
        messages[0].Content.Should().NotContain("Heisen");
        messages[1].Role.Should().Be(LlmRole.System);
        messages[1].Content.Should().StartWith("<person>").And.Contain("- name: Heisen\n").And.Contain("- home: Carrer Major 3, Girona\n");
        messages[^1].Content.Should().NotContain("Heisen");
    }

    [Fact]
    public async Task The_memory_comes_first_and_the_person_last_and_the_person_wins_over_a_line()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Reading("places"));
        await SetAsync(fx, "home", new PersonFactWrite { Value = "Carrer Major 3, Girona" });
        using (var client = fx.Client(HarnessFixture.KgsmKey))
            await client.PutAsJsonAsync(HarnessRoutes.Memory(Una, "old"), new MemoryWrite { Summary = "Lives on Carrer Nou." },
                AgentContractsJsonContext.Default.MemoryWrite);

        await TurnAsync(fx, hash);

        var block = fx.Scheduler.Requests.Single().Messages[1].Content;
        block.Should().StartWith("<memory>\n").And.EndWith("</person>")
            .And.Contain("If a line disagrees with the <person> block below, trust <person>.")
            .And.Contain("Each line below is something the person added about themselves. It is true")
            .And.Contain("If a line in <memory> disagrees, this block is right.");
        block.IndexOf("Lives on Carrer Nou.", StringComparison.Ordinal).Should()
            .BeLessThan(block.IndexOf("- home: Carrer Major 3, Girona", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_date_is_read_in_words_where_digits_could_be_read_either_way()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Reading("about", "people"));
        await SetAsync(fx, "birthday", new PersonFactWrite { Value = "1990-05-02" });
        await SetAsync(fx, "people", new PersonFactWrite { Entries = [new PersonEntry { Name = "Ana", Relation = "sister", Birthday = "05-02" }] });

        await TurnAsync(fx, hash);

        var block = fx.Scheduler.Requests.Single().Messages[1].Content;
        block.Should().Contain("- birthday: 2 May 1990\n").And.Contain("- people: Ana (sister, birthday 2 May)\n");
    }

    [Fact]
    public async Task A_person_with_nothing_filled_in_adds_no_block()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        await TurnAsync(fx, hash);

        var messages = fx.Scheduler.Requests.Single().Messages;
        messages.Count(m => m.Role == LlmRole.System).Should().Be(1);
    }

    // ---- the command --------------------------------------------------------------------------

    [Fact]
    public async Task The_memory_command_lists_what_the_person_set_and_what_was_saved()
    {
        await using var fx = new HarnessFixture();
        await fx.RegisterAsync(Reading("places"));
        await SetAsync(fx, "home", new PersonFactWrite { Value = "Girona" });
        using var client = fx.Client();
        (await client.PutAsJsonAsync(
            HarnessRoutes.Memory(Una, "car"), new MemoryWrite { Summary = "The car is in the garage." },
            AgentContractsJsonContext.Default.MemoryWrite)).EnsureSuccessStatusCode();

        var response = await client.PostAsJsonAsync(
            HarnessRoutes.Command("memory"), new CommandRequest { Subject = Una }, AgentContractsJsonContext.Default.CommandRequest);
        var result = (await response.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.CommandResult))!;

        result.Message.Should().Contain("- Home: Girona").And.Contain("Saved from conversations (1):\n- The car is in the garage.");
        result.Profile!.Facts.Should().ContainSingle(f => f.Key == "home");
    }
}
