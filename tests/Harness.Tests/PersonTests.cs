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

    private static async Task<HttpResponseMessage> NoteAsync(HarnessFixture fx, string key, PersonSituationWrite write)
    {
        using var client = fx.Client();
        return await client.PutAsJsonAsync(HarnessRoutes.Situation(Una, key), write, AgentContractsJsonContext.Default.PersonSituationWrite);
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
        using var client = fx.Client();

        var response = await client.PutAsync(
            HarnessRoutes.Profile("kgsm"), JsonContent.Create(profile, AgentContractsJsonContext.Default.PluginProfile));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problems = (await response.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.HarnessError))!.Problems!;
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

    [Fact]
    public async Task Situations_past_the_bound_are_refused_and_a_passed_end_date_is_refused()
    {
        await using var fx = new HarnessFixture(new Dictionary<string, string?> { ["Person:MaxSituations"] = "1" });

        (await NoteAsync(fx, "car", new PersonSituationWrite { Text = "The car is in the garage." })).StatusCode.Should().Be(HttpStatusCode.OK);
        var full = await NoteAsync(fx, "holiday", new PersonSituationWrite { Text = "On holiday." });
        var rewrite = await NoteAsync(fx, "car", new PersonSituationWrite { Text = "Still in the garage.", CheckBack = "2026-10-20" });
        var passed = await NoteAsync(fx, "car", new PersonSituationWrite { Text = "Gone.", Ends = "2026-10-01" });

        full.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await full.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.HarnessError))!.Error.Should().Be(HarnessErrors.SituationsFull);
        rewrite.StatusCode.Should().Be(HttpStatusCode.OK);
        passed.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ReadAsync(fx)).Situations.Single().Should().Match<PersonSituation>(s => s.Text == "Still in the garage." && s.CheckBack == "2026-10-20");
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

    [Fact]
    public async Task Remember_with_a_fields_key_sets_the_fact_and_updates_an_entry_without_losing_what_it_left_out()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Reading("people"));
        fx.Scheduler.Enqueue(
            Steps.Call(("remember", """{"key":"name","summary":"Heisen"}""")),
            Steps.Call(("remember", """{"key":"people","summary":"Ana","relation":"sister"}""")),
            Steps.Call(("remember", """{"key":"people","summary":"ana","birthday":"1990-05-02"}""")),
            Steps.Call(("remember", """{"key":"units","summary":"furlongs"}""")),
            Steps.Say("Noted."));

        var frames = await TurnAsync(fx, hash);

        var results = frames.Where(f => f.Type is "tool.success" or "tool.failed").ToList();
        results[0].Str("text").Should().Contain("name is Heisen");
        results[3].Type.Should().Be("tool.failed");
        results[3].Str("text").Should().Contain("metric, imperial");
        var card = results[0].Data.GetProperty("card");
        card.GetProperty("kind").GetString().Should().Be("memory");
        card.GetProperty("summary").GetString().Should().Be("Name: Heisen");

        var ana = (await ReadAsync(fx)).Facts.Single(f => f.Key == "people").Entries!.Single();
        ana.Should().Match<PersonEntry>(e => e.Name == "Ana" && e.Relation == "sister" && e.Birthday == "1990-05-02");
        (await fx.Services.GetRequiredService<IMemoryStore>().ListAsync(Una)).Should().BeEmpty();
    }

    [Fact]
    public async Task Remember_with_any_other_key_writes_a_note_and_a_write_already_known_changes_nothing()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await SetAsync(fx, "name", new PersonFactWrite { Value = "Heisen" });
        fx.Scheduler.Enqueue(
            Steps.Call(("remember", """{"key":"Test Game","summary":"Prefers Terraria for tests."}""")),
            Steps.Call(("remember", """{"key":"test-game","summary":"Prefers Terraria for tests."}""")),
            Steps.Call(("remember", """{"key":"name","summary":"Heisen"}""")),
            Steps.Say("Noted."));

        var frames = await TurnAsync(fx, hash);

        var results = frames.Where(f => f.Type == "tool.success").ToList();
        results[0].Str("text").Should().Contain("Remembered, under the key 'test-game'");
        results[1].Str("text").Should().StartWith("Already known");
        (results[1].Data.TryGetProperty("card", out var card) && card.ValueKind == System.Text.Json.JsonValueKind.Object).Should().BeFalse();
        results[2].Str("text").Should().StartWith("Already known: name is Heisen");
        (await fx.Services.GetRequiredService<IMemoryStore>().ListAsync(Una)).Single().Key.Should().Be("test-game");
    }

    [Fact]
    public async Task A_place_takes_the_address_the_model_writes_it_as()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Reading("places"));
        fx.Scheduler.Enqueue(
            Steps.Call(("remember", """{"key":"home","summary":"","address":"Carrer Major 3, Girona"}""")),
            Steps.Say("Saved."));

        await TurnAsync(fx, hash);

        (await ReadAsync(fx)).Facts.Single().Should().Match<PersonFact>(f => f.Key == "home" && f.Value == "Carrer Major 3, Girona");
    }

    [Fact]
    public async Task Forget_removes_an_entry_clears_a_fact_and_lists_the_keys_there_are_for_one_there_is_not()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Reading("pets"));
        await SetAsync(fx, "name", new PersonFactWrite { Value = "Heisen" });
        await SetAsync(fx, "pets", new PersonFactWrite { Entries = [new PersonEntry { Name = "Luna", Kind = "dog" }] });
        fx.Scheduler.Enqueue(
            Steps.Call(("forget", """{"key":"pets","name":"Luna"}""")),
            Steps.Call(("forget", """{"key":"name"}""")),
            Steps.Call(("forget", """{"key":"missing"}""")),
            Steps.Say("Done."));

        var frames = await TurnAsync(fx, hash);

        (await ReadAsync(fx)).Facts.Should().BeEmpty();
        frames.Where(f => f.Type == "tool.success").Last().Str("text").Should().Contain("Nothing is known about this person");
    }

    [Fact]
    public async Task Remember_with_until_is_true_for_now_read_with_the_facts_and_forget_keeps_it_as_a_note()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(
            Steps.Call(("remember", """{"key":"car","summary":"The car is in the garage.","check_back":"2026-10-09"}""")),
            Steps.Say("Noted."));
        await TurnAsync(fx, hash);

        fx.Scheduler.Enqueue(Steps.Call(("forget", """{"key":"car"}""")), Steps.Say("Good."));
        await TurnAsync(fx, hash, "m2");

        var request = fx.Scheduler.Requests.ElementAt(2).Messages;
        request[1].Content.Should().Contain("True for now, each until the day it ends; plan around them:\n")
            .And.Contain("- car: The car is in the garage. (since 9 October 2026; ask whether it still holds)");
        request[^1].Content.Should().NotContain("garage");
        (await ReadAsync(fx)).Situations.Should().BeEmpty();
        var memory = (await fx.Services.GetRequiredService<IMemoryStore>().GetAsync(Una, "situation-car"))!;
        memory.Summary.Should().Be("The car is in the garage. (2026-10-09 to 2026-10-09)");
    }

    [Fact]
    public async Task Recall_reads_a_fact_and_a_situation_as_well_as_a_note()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await SetAsync(fx, "name", new PersonFactWrite { Value = "Heisen" });
        await NoteAsync(fx, "car", new PersonSituationWrite { Text = "The car is in the garage.", Ends = "2026-10-20" });
        fx.Scheduler.Enqueue(
            Steps.Call(("recall", """{"key":"name"}"""), ("recall", """{"key":"car"}""")),
            Steps.Say("Yes."));

        var frames = await TurnAsync(fx, hash);

        var results = frames.Where(f => f.Type == "tool.success").Select(f => f.Str("text")).ToList();
        results.Should().Contain("'name': Heisen").And.Contain("'car', true for now: The car is in the garage., until 20 October 2026.");
    }

    [Fact]
    public async Task A_situation_past_its_end_date_stops_holding_and_is_kept_as_a_memory()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var store = fx.Services.GetRequiredService<IPersonStore>();
        await store.WriteSituationAsync(Una, new SituationRecord(
            "holiday", "On holiday.", new DateTimeOffset(2026, 10, 1, 9, 0, 0, TimeSpan.Zero), new DateOnly(2026, 10, 8), null, null, "kgsm"));

        await TurnAsync(fx, hash);

        fx.Scheduler.Requests.Single().Messages[1].Content.Should().NotContain("True for now");
        (await fx.Services.GetRequiredService<IMemoryStore>().GetAsync(Una, "situation-holiday"))!.Summary
            .Should().Be("On holiday. (2026-10-01 to 2026-10-08)");
    }

    // ---- the command --------------------------------------------------------------------------

    [Fact]
    public async Task The_memory_command_lists_the_facts_what_holds_and_the_notes()
    {
        await using var fx = new HarnessFixture();
        await fx.RegisterAsync(Reading("places"));
        await SetAsync(fx, "home", new PersonFactWrite { Value = "Girona" });
        await NoteAsync(fx, "car", new PersonSituationWrite { Text = "The car is in the garage.", Ends = "2026-10-20" });
        using var client = fx.Client();

        var response = await client.PostAsJsonAsync(
            HarnessRoutes.Command("memory"), new CommandRequest { Subject = Una }, AgentContractsJsonContext.Default.CommandRequest);
        var result = (await response.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.CommandResult))!;

        result.Message.Should().Contain("- Home: Girona").And.Contain("- The car is in the garage. (until 20 October 2026)");
        result.Profile!.Facts.Should().ContainSingle(f => f.Key == "home");
    }
}
