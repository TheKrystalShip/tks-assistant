using System.Net;
using System.Text.Json;

using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Plugin.SampleTools;
using TheKrystalShip.Agent.Plugin.Testing;
using TheKrystalShip.Agent.Plugin.Testing.Suite;
using TheKrystalShip.Agent.Plugin.Tests.Notes;

namespace TheKrystalShip.Agent.Plugin.Tests;

/// <summary>What a plugin tests itself with: a tool run as a model would, replayed upstream HTTP and the suite runner.</summary>
public class TestingPackageTests
{
    // ---- a tool run with a stand-in principal -----------------------------------------------------------------

    [Fact]
    public async Task A_tool_runs_with_the_arguments_a_model_writes_and_a_principal_the_test_chooses()
    {
        var book = new NoteBook();

        var saved = await ToolTest.RunAsync(new AddNote(book), """{"text":"buy milk"}""", new NotesPrincipal(CanWrite: true),
            new ToolTestOptions { Subject = "u9", Cards = [NotesJson.Default] });
        var refused = await ToolTest.RunAsync(new AddNote(book), """{"text":"x"}""", new NotesPrincipal(CanWrite: false));
        var nobody = await ToolTest.RunAsync(new AddNote(book), """{"text":"x"}""", principal: null);
        var wrong = await ToolTest.RunAsync(new AddNote(book), "{}", new NotesPrincipal(true));

        saved.Text.Should().Be("Saved note 1.");
        saved.Card!.Value.GetRawText().Should().Be("""{"count":1}""");
        book.Of("u9").Should().Equal("buy milk");
        refused.IsError.Should().BeTrue();
        refused.Text.Should().Contain("may read notes but not write them");
        nobody.Text.Should().Contain("Nobody is signed in");
        wrong.Text.Should().Be("text is required: The note, as the person would want it read back. You sent: {}");
    }

    [Fact]
    public async Task A_tool_that_asks_runs_when_the_test_allows_it_and_not_when_it_rejects_it()
    {
        var book = new NoteBook();
        book.Add("test-user", "one");
        var principal = new NotesPrincipal(CanWrite: true);

        var rejected = await ToolTest.RunAsync(new ClearNotes(book), "", principal, new ToolTestOptions
        {
            OnAsk = (_, person) => new PermissionAnswer(false, "reject", person),
        });
        rejected.IsError.Should().BeTrue();
        rejected.Asked.Should().ContainSingle().Which.Title.Should().Be("Clear the notebook");
        book.Of("test-user").Should().HaveCount(1, "a rejected ask runs nothing");

        var allowed = await ToolTest.RunAsync(new ClearNotes(book), "", principal);

        allowed.Text.Should().Be("Cleared 1 notes.");
        allowed.Asked.Should().ContainSingle();
        book.Of("test-user").Should().BeEmpty();
    }

    [Fact]
    public async Task Progress_a_tool_reports_is_kept_for_the_test_to_read()
    {
        var outcome = await ToolTest.RunAsync(
            new FailInWays(Microsoft.Extensions.Logging.Abstractions.NullLogger<FailInWays>.Instance), """{"how":"progress"}""", new SamplePrincipal());

        outcome.Progress.Should().Equal("halfway");
    }

    [Fact]
    public async Task A_tool_is_found_by_name_among_those_a_plugin_registered()
    {
        var services = new ServiceCollection();
        services.AddSingleton<NoteBook>();
        services.AddAssistantPlugin(o => o.PluginId = "notes").AddGeneratedTools();
        using var provider = services.BuildServiceProvider();

        var outcome = await ToolTest.RunAsync(provider, "list_notes", "{}", new NotesPrincipal(true));

        outcome.IsError.Should().BeFalse();
        outcome.Text.Should().BeEmpty();
        var missing = () => ToolTest.RunAsync(provider, "ghost", "{}", null);
        await missing.Should().ThrowAsync<InvalidOperationException>().WithMessage("*ghost*");
    }

    // ---- upstream HTTP recorded and replayed --------------------------------------------------------------------

    [Fact]
    public async Task What_a_client_received_is_recorded_and_replayed_to_the_same_questions()
    {
        var path = Path.Combine(Path.GetTempPath(), "recording-" + Guid.NewGuid().ToString("N") + ".jsonl");
        try
        {
            var upstream = new ReplayHandler()
                .Answer("/titles?q=Heat&year=1995", """{"titles":["Heat"]}""")
                .Answer("/titles?q=none", """{"error":"gone"}""", status: 404);
            using (var recording = new HttpClient(new RecordingHandler(path) { InnerHandler = upstream }) { BaseAddress = new Uri("http://api.test") })
            {
                (await recording.GetStringAsync("/titles?year=1995&q=Heat")).Should().Contain("Heat");
                (await recording.GetAsync("/titles?q=none")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            }

            HttpRecording.Read(path).Select(a => (a.Method, a.Status)).Should().Equal(("GET", 200), ("GET", 404));

            var replay = ReplayHandler.FromFile(path);
            using var client = new HttpClient(replay) { BaseAddress = new Uri("http://api.test") };

            // The order of a query's parameters and the case a name was typed in do not matter.
            (await client.GetStringAsync("/titles?q=HEAT&year=1995")).Should().Be("""{"titles":["Heat"]}""");
            (await client.GetAsync("/titles?q=none")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            var unknown = await client.GetAsync("/titles?q=unknown");
            unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await unknown.Content.ReadAsStringAsync()).Should().Contain("Nothing is recorded for GET /titles?q=unknown");
            replay.Asked.Should().HaveCount(3);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task A_blank_recording_path_records_nothing()
    {
        var services = new ServiceCollection();
        services.AddHttpClient("api").RecordTo("").ConfigurePrimaryHttpMessageHandler(() => new ReplayHandler().Answer("/x", "{}"));
        using var provider = services.BuildServiceProvider();

        var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient("api");
        client.BaseAddress = new Uri("http://api.test");

        (await client.GetStringAsync("/x")).Should().Be("{}");
    }

    // ---- the cases --------------------------------------------------------------------------------------------------------

    private static string CasesFile => Path.Combine(AppContext.BaseDirectory, "Fixtures", "cases.json");

    [Fact]
    public void A_file_of_cases_with_comments_is_read_with_every_expectation()
    {
        var cases = SuiteCases.Load(CasesFile);

        cases.Select(c => c.Id).Should().Equal("search-by-title", "clues-follow-up", "taste-survey-asks", "private-notes");
        var search = cases[0];
        search.Group.Should().Be("search_titles");
        search.Turns.Should().ContainSingle().Which.Say.Should().Be("Do you have the film Inception?");
        search.Expect.Calls.Should().ContainSingle().Which.Tool.Should().Be("search_titles");
        search.Expect.Calls[0].Args["query"].GetString().Should().Be("~inception");
        search.Expect.Cards.Should().Equal("titles");
        search.Expect.Match.Should().Equal("Inception", "2010");
        search.Expect.NoQuestion.Should().BeTrue();
        cases[1].Turns.Should().HaveCount(2);
        cases[1].Expect.Calls[0].Min.Should().Be(1);
        cases[2].Expect.Asks.Should().BeTrue();
        cases[3].Person!.Value.GetProperty("role").GetString().Should().Be("reader");
    }

    [Fact]
    public void A_directory_of_case_files_is_read_and_a_case_takes_its_files_name()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            Directory.CreateDirectory(Path.Combine(directory.FullName, "core"));
            File.WriteAllText(Path.Combine(directory.FullName, "core", "console-recent.json"),
                """{ "group": "server_console", "turns": [ { "say": "what did it print?" } ], "expect": { "calls": [ { "tool": "server_console" } ] }, }""");
            File.WriteAllText(Path.Combine(directory.FullName, "two.json"),
                """{ "cases": [ { "id": "a", "turns": [ { "say": "x" } ] }, { "id": "b", "group": "g", "turns": [ { "say": "y" } ] } ] }""");

            var all = SuiteCases.Load(directory.FullName);
            var filtered = SuiteCases.Load(directory.FullName, filter: "console");

            all.Select(c => c.Id).Should().Equal("console-recent", "a", "b");
            filtered.Select(c => c.Id).Should().Equal("console-recent");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("""{ "id": "x", "turns": [ { "say": "hi" } ], "expect": { "cals": [] } }""", "cals")]
    [InlineData("""{ "id": "x", "turns": [] }""", "no turn")]
    [InlineData("""{ "cases": [ { "id": "x", "turns": [ { "say": "a" } ] }, { "id": "x", "turns": [ { "say": "b" } ] } ] }""", "used twice")]
    public void A_case_file_that_is_not_right_fails_the_load_naming_the_problem(string text, string problem)
    {
        var path = Path.Combine(Path.GetTempPath(), "case-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, text);
        try
        {
            var load = () => SuiteCases.Load(path);

            load.Should().Throw<InvalidOperationException>().WithMessage($"*{problem}*");
        }
        finally
        {
            File.Delete(path);
        }
    }

    // ---- the runner against a plugin and a harness -------------------------------------------------------------------------

    private static SuiteCase Case(string id, string say, Expect expect, string role = "writer") => new()
    {
        Id = id,
        Group = "notes",
        Title = id,
        Person = JsonDocument.Parse($$"""{ "role": "{{role}}" }""").RootElement.Clone(),
        Turns = [new TurnSpec { Say = say, Expect = expect }],
    };

    private static async Task<(List<CaseOutcome> Outcomes, string Report, string Directory)> RunAsync(
        PluginFixture fx, params SuiteCase[] cases)
    {
        await fx.WaitForRegistrationAsync();
        var setup = new SuiteSetup
        {
            Profile = fx.Registration.Profile,
            TurnPath = "/assistant/turn",
            OpenCase = (spec, _) =>
            {
                var role = spec.Person?.GetProperty("role").GetString() ?? "writer";
                return Task.FromResult(new SuiteCaseHost(fx.Plugin.GetTestClient(), request =>
                {
                    request.Headers.Add("X-Person", "u1;Una");
                    request.Headers.Add("X-Role", role);
                }));
            },
        };
        var runner = new SuiteRunner(setup, "t1");
        var outcomes = new List<CaseOutcome>();
        foreach (var spec in cases)
            outcomes.Add(await runner.RunAsync(spec));

        var directory = Path.Combine(fx.Root, "results");
        return (outcomes, SuiteReport.Write(directory, "Notes suite", outcomes, DateTimeOffset.UtcNow), directory);
    }

    [Fact]
    public async Task A_case_that_holds_passes_and_one_that_does_not_names_what_failed()
    {
        await using var fx = await new PluginFixture().StartAsync();
        fx.Scheduler.Enqueue(Steps.Call(("add_note", """{"text":"buy milk"}""")), Steps.Say("Saved it: buy milk."));
        fx.Scheduler.Enqueue(Steps.Say("Hello there."));

        var (outcomes, _, _) = await RunAsync(
            fx,
            Case("saves", "note: buy milk", new Expect
            {
                Calls = [new CallSpec { Tool = "add_note", Args = { ["text"] = JsonDocument.Parse("\"~milk\"").RootElement.Clone() } }],
                Match = ["saved it"],
                NotCalled = ["list_notes"],
                MaxCalls = 1,
            }),
            Case("greets", "hi", new Expect { Calls = [new CallSpec { Tool = "list_notes" }], NotMatch = ["hello"] }));

        outcomes[0].Passed.Should().BeTrue(string.Join("; ", outcomes[0].Failures));
        outcomes[0].ToolChoice.Should().BeTrue();
        outcomes[1].Passed.Should().BeFalse();
        outcomes[1].ToolChoice.Should().BeFalse();
        outcomes[1].Failures.Should().Contain(f => f.Contains("expected a call to list_notes; called: none"));
        outcomes[1].Failures.Should().Contain(f => f.Contains("should not match /hello/"));
    }

    [Fact]
    public async Task A_card_a_tool_carried_and_an_ask_a_tool_put_are_checked_from_the_frames()
    {
        await using var fx = await new PluginFixture().StartAsync();
        fx.Scheduler.Enqueue(Steps.Call(("add_note", """{"text":"x"}""")), Steps.Say("Done."));
        fx.Scheduler.Enqueue(Steps.Call(("clear_notes", "{}")), Steps.Say("I would have cleared them."));

        var (outcomes, _, _) = await RunAsync(
            fx,
            Case("card", "note x", new Expect { Cards = ["note"] }),
            Case("ask", "clear them", new Expect { Asked = [new CallSpec { Tool = "clear_notes" }] }),
            Case("no-ask", "list", new Expect { NoAsk = true }));

        // The notes plugin's card has no kind, so the card expectation fails and names what was carried.
        outcomes[0].Failures.Should().ContainSingle().Which.Should().Contain("expected a note card; cards carried:");
        outcomes[1].Passed.Should().BeTrue(string.Join("; ", outcomes[1].Failures));
    }

    [Fact]
    public async Task A_refusal_is_checked_in_the_reply_and_the_person_it_ran_as_is_the_cases()
    {
        await using var fx = await new PluginFixture().StartAsync();
        fx.Scheduler.Enqueue(Steps.Call(("add_note", """{"text":"x"}""")), Steps.Say("You are not allowed to write notes."));

        var (outcomes, _, _) = await RunAsync(fx, Case("reader", "note x", new Expect { Refused = true }, role: "reader"));

        outcomes[0].Passed.Should().BeTrue(string.Join("; ", outcomes[0].Failures));
        fx.Notes.Of("u1").Should().BeEmpty();
    }

    [Fact]
    public async Task A_follow_up_turn_continues_the_conversation_and_answers_a_question_frame()
    {
        await using var fx = await new PluginFixture().StartAsync();
        fx.Scheduler.Enqueue(Steps.Say("First."));
        fx.Scheduler.Enqueue(Steps.Say("Second."));
        var spec = new SuiteCase
        {
            Id = "two-turns",
            Turns = [new TurnSpec { Say = "one" }, new TurnSpec { Say = "two", Expect = new Expect { Match = ["second"] } }],
            Expect = new Expect { Match = ["second"] },
        };

        var (outcomes, _, _) = await RunAsync(fx, spec);

        outcomes[0].Passed.Should().BeTrue(string.Join("; ", outcomes[0].Failures));
        outcomes[0].Turns.Select(t => t.Text).Should().Equal("First.", "Second.");
    }

    [Fact]
    public async Task A_case_the_setup_cannot_open_is_skipped_and_a_checks_universal_to_the_plugin_apply_to_every_turn()
    {
        await using var fx = await new PluginFixture().StartAsync();
        await fx.WaitForRegistrationAsync();
        fx.Scheduler.Enqueue(Steps.Say("It is 42."));
        var setup = new SuiteSetup
        {
            TurnPath = "/assistant/turn",
            OpenCase = (spec, _) => spec.Id == "missing"
                ? throw new SuiteSkip("the recording 'hotrod' is not here")
                : Task.FromResult(new SuiteCaseHost(fx.Plugin.GetTestClient(), r => { r.Headers.Add("X-Person", "u1;Una"); r.Headers.Add("X-Role", "writer"); })),
            UniversalChecks = [(_, turn) => turn.Text.Contains("42", StringComparison.Ordinal) ? ["the reply gives a figure no tool returned"] : []],
        };
        var runner = new SuiteRunner(setup, "t2");

        var skipped = await runner.RunAsync(new SuiteCase { Id = "missing", Turns = [new TurnSpec { Say = "x" }] });
        var checkedCase = await runner.RunAsync(new SuiteCase { Id = "figure", Turns = [new TurnSpec { Say = "x" }] });

        skipped.Skipped.Should().BeTrue();
        skipped.SkipReason.Should().Contain("hotrod");
        checkedCase.Passed.Should().BeFalse();
        checkedCase.Failures.Should().ContainSingle().Which.Should().Be("the reply gives a figure no tool returned");
    }

    [Fact]
    public async Task A_turn_that_fails_fails_its_case_and_leaves_the_later_turns_unrun()
    {
        await using var fx = await new PluginFixture().StartAsync();
        await fx.WaitForRegistrationAsync();
        var setup = new SuiteSetup
        {
            TurnPath = "/assistant/turn",
            OpenCase = (_, _) => Task.FromResult(new SuiteCaseHost(fx.Plugin.GetTestClient())),
        };

        var outcome = await new SuiteRunner(setup, "t3").RunAsync(
            new SuiteCase { Id = "nobody", Turns = [new TurnSpec { Say = "x" }, new TurnSpec { Say = "y" }] });

        outcome.Passed.Should().BeFalse();
        outcome.Failures.Should().Contain(f => f.Contains("turn 1: the turn did not complete: HTTP 401"));
        outcome.Turns[1].Error.Should().Contain("not run");
    }

    [Fact]
    public async Task The_report_gives_pass_rate_tool_choice_and_turn_time_and_a_summary_a_port_compares()
    {
        await using var fx = await new PluginFixture().StartAsync();
        fx.Scheduler.Enqueue(Steps.Call(("list_notes", "{}")), Steps.Say("Nothing yet."));
        fx.Scheduler.Enqueue(Steps.Say("Hello."));

        var (outcomes, report, directory) = await RunAsync(
            fx,
            Case("lists", "what notes", new Expect { Calls = [new CallSpec { Tool = "list_notes" }] }),
            Case("fails", "hi", new Expect { Calls = [new CallSpec { Tool = "add_note" }] }));

        var summary = SuiteReport.Summarize(outcomes);
        summary.CasesRun.Should().Be(2);
        summary.Passed.Should().Be(1);
        summary.ToolChoiceCases.Should().Be(2);
        summary.ToolChoiceRight.Should().Be(1);
        summary.MedianSeconds.Should().NotBeNull();
        summary.P90Seconds.Should().BeGreaterThanOrEqualTo(summary.MedianSeconds!.Value);

        report.Should().Contain("Pass rate: 1/2 (50%)").And.Contain("Tool-choice accuracy: 1/2 (50%)").And.Contain("Turn time: median");
        report.Should().Contain("| lists | notes | pass | ok |").And.Contain("| fails | notes | FAIL | wrong |");
        report.Should().Contain("## Failures").And.Contain("expected a call to add_note; called: none");
        File.Exists(Path.Combine(directory, "lists.json")).Should().BeTrue();
        JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "summary.json"))).RootElement
            .GetProperty("passed").GetInt32().Should().Be(1);
    }
}
