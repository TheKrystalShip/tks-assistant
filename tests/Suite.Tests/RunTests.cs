using TheKrystalShip.Assistant.Suite;
using TheKrystalShip.Assistant.Suite.Cases;
using TheKrystalShip.Assistant.Suite.Report;
using TheKrystalShip.Assistant.Suite.World;

using static TheKrystalShip.Assistant.Suite.Tests.Recorded;

namespace TheKrystalShip.Assistant.Suite.Tests;

public sealed class RunTests
{
    [Fact]
    public void An_answer_that_names_no_question_takes_the_one_at_its_place_in_the_previous_turn()
    {
        var previous = Turn(
            Frame("question", """{"type":"question","seq":1,"callId":"c1","questions":[{"question":"Which cuisine?","header":"Cuisine","multiple":false,"custom":false,"options":[{"label":"Japanese"}]},{"question":"Anything else?","multiple":false,"custom":true,"options":[]}]}"""),
            Final(""));

        var answers = SuiteRun.Answers(
            [new AnswerSpec { Labels = ["Japanese"] }, new AnswerSpec { Question = "Own words", Text = "spicy" }, new AnswerSpec { Text = "more" }],
            previous);

        answers.Select(a => (a.Header, a.Question, string.Join(",", a.Labels), a.Text)).Should().Equal(
            ("Cuisine", "Which cuisine?", "Japanese", null),
            (null, "Own words", "", "spicy"),
            (null, "", "", "more"));
    }

    [Fact]
    public void The_command_line_needs_the_world_the_cases_and_the_agent()
    {
        var parsed = SuiteArguments.Parse(["--world", "http://127.0.0.1:5000", "--cases", "cases", "--agent", "kgsm", "--filter", "start", "--family", "qwen3.5", "--variant", "9b", "--out", "results", "--timeout", "90"]);

        (parsed.World, parsed.Cases, parsed.Agent, parsed.Filter, parsed.Family, parsed.Variant, parsed.Out, parsed.TimeoutSeconds)
            .Should().Be(("http://127.0.0.1:5000", "cases", "kgsm", "start", "qwen3.5", "9b", "results", 90));
        SuiteArguments.Parse(["--world", "http://w", "--cases", "c", "--agent", "a"]).Should().BeEquivalentTo(new { Family = "gemma4", Variant = "12b", TimeoutSeconds = 300 });
        SuiteArguments.Parse(["--world", "http://w", "--cases", "c", "--agent", "a", "--knowledge", "k", "--embedding", "embeddinggemma-2-q8_0"])
            .Should().BeEquivalentTo(new { Knowledge = "k", Embedding = "embeddinggemma-2-q8_0" });
        SuiteArguments.Parse(["--world", "http://w", "--cases", "c", "--agent", "a"]).Should().BeEquivalentTo(new { Knowledge = (string?)null, Embedding = (string?)null });
        SuiteArguments.Parse(["--world", "http://w", "--cases", "c", "--agent", "a", "--directory", "rules=/srv/rules", "--directory", "notes=/srv/a=b"])
            .Directories.Should().Equal(new Dictionary<string, string> { ["rules"] = "/srv/rules", ["notes"] = "/srv/a=b" });
        foreach (var wrong in new[] { "rules", "=/srv", "rules=" })
            ((Action)(() => SuiteArguments.Parse(["--world", "http://w", "--cases", "c", "--agent", "a", "--directory", wrong]))).Should().Throw<ArgumentException>();

        foreach (var wrong in new[] { new[] { "--world", "http://w", "--cases", "c" }, ["--world", "w", "--cases", "c", "--agent", "a"], ["--agent"], ["--bogus"], ["--world", "http://w", "--cases", "c", "--agent", "a", "--timeout", "0"] })
            ((Action)(() => SuiteArguments.Parse(wrong))).Should().Throw<ArgumentException>();
    }

    [Fact]
    public void A_run_switches_each_tool_it_names_and_the_last_switch_of_a_tool_holds()
    {
        var parsed = SuiteArguments.Parse(
            ["--world", "http://w", "--cases", "c", "--agent", "a", "--tool", "monitor=on", "--tool", "cron_create=off", "--tool", "monitor=off"]);

        parsed.Tools.Should().BeEquivalentTo(new Dictionary<string, bool> { ["monitor"] = false, ["cron_create"] = false });
        SuiteArguments.Parse(["--world", "http://w", "--cases", "c", "--agent", "a"]).Tools.Should().BeEmpty();
        foreach (var wrong in new[] { "monitor", "monitor=yes", "=on", "monitor=" })
            ((Action)(() => SuiteArguments.Parse(["--world", "http://w", "--cases", "c", "--agent", "a", "--tool", wrong])))
                .Should().Throw<ArgumentException>().WithMessage($"*{wrong}*");
    }

    [Fact]
    public void A_case_expects_the_tools_its_expectations_and_its_turns_name_to_call_or_ask_for_each_once()
    {
        var spec = new SuiteCase
        {
            Id = "join",
            Expect = new Expect { Calls = [new CallSpec { Tool = "server_status" }], Asked = ["monitor"] },
            Turns =
            [
                new TurnSpec { Say = "Tell me when someone joins.", Expect = new Expect { Calls = [new CallSpec { Tool = "monitor" }] } },
                new TurnSpec { Wake = new WakeSpec { After = "10m" } },
            ],
        };

        SuiteCases.ExpectedTools(spec).Should().Equal("server_status", "monitor");
    }

    [Fact]
    public void A_run_writes_its_report_and_a_record_of_each_case()
    {
        var directory = Path.Combine(Path.GetTempPath(), "suite-report-" + Guid.NewGuid().ToString("N"));
        var passed = new CaseOutcome { Id = "search", Group = "list", Title = "Searches", ToolChoice = true, Turns = [Turn([.. Call("c1", "list_recipes", """{"query":"ramen"}"""), Final("You have Ramen.")])] };
        passed.Turns[0].Seconds = 4;
        var failed = new CaseOutcome
        {
            Id = "delete/declined", Group = "delete", Title = "Declines", ToolChoice = false, Failures = ["expected a call to delete_recipe; called: none"],
            Changes = [new WorldChange("deleted", "Carbonara")], Turns = [Turn(Final("Done."))],
        };
        failed.Turns[0].Seconds = 10;
        var unoffered = new CaseOutcome { Id = "watch", Group = "monitor", Title = "Watches", NotOffered = ["monitor"] };

        try
        {
            var report = SuiteReport.Write(directory, "sample", "gemma4 12b", [passed, failed, unoffered], new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.Zero),
                new Dictionary<string, bool> { ["monitor"] = false, ["cron_create"] = true });

            report.Should().Contain("Tools the run switched: cron_create on, monitor off.")
                .And.Contain("- Not offered: 1 cases did not run").And.Contain("| watch | monitor | not offered |")
                .And.Contain("## Not offered").And.Contain("- watch (monitor): expects monitor");
            report.Should().NotContain("### watch", "a case not offered is no failure");
            File.ReadAllText(Path.Combine(directory, "watch.json")).Should().Contain("\"notOffered\": [").And.Contain("\"passed\": false");
            report.Should().Contain("model profile gemma4 12b").And.Contain("Pass rate: 1/2 (50%)").And.Contain("Tool-choice accuracy: 1/2 (50%)")
                .And.Contain("median 4.0 s, p90 10.0 s, over 2 turns").And.Contain("| search | list | pass | right | 1 | 4.0 |")
                .And.Contain("### delete/declined (delete): Declines").And.Contain("changed deleted: Carbonara");
            File.ReadAllText(Path.Combine(directory, "report.md")).Should().Be(report);
            var record = File.ReadAllText(Path.Combine(directory, "search.json"));
            record.Should().Contain("\"arguments\": \"{\\\"query\\\":\\\"ramen\\\"}\"").And.Contain("\"event\": \"turn.final\"").And.Contain("\"data\": {\"type\":\"turn.final\"");
            File.Exists(Path.Combine(directory, "delete_declined.json")).Should().BeTrue();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task A_knowledge_directory_gives_its_markdown_documents_with_a_folder_naming_the_subject_and_a_knowledge_list_is_made_into_documents_as_the_move_makes_them()
    {
        var directory = Path.Combine(Path.GetTempPath(), "suite-knowledge-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(directory, "Valheim"));
        File.WriteAllText(Path.Combine(directory, "Valheim", "join.md"), "# Join\n\n## Ports\n\nUDP.\n");
        File.WriteAllText(Path.Combine(directory, "general.md"), "# General\n");
        File.WriteAllText(Path.Combine(directory, "ignored.txt"), "not markdown");
        var list = Path.Combine(directory, "knowledge.json");
        File.WriteAllText(list, """
            {"sections":[
              {"key":"kn-a","heading":"Valheim: ports","text":"UDP 2456.","subject":"Valheim","group":"Valheim guide","kind":"trouble","source":{"title":"Valheim guide","attribution":"From the wiki"}},
              {"key":"kn-b","heading":"Valheim: world","text":"An argument.","subject":"Valheim","group":"Valheim guide","kind":"settings"}
            ]}
            """);

        try
        {
            var documents = await SuiteCommand.ReadKnowledgeAsync(directory);
            documents.Select(d => (d.Folder, d.Name, d.Subject)).Should().Equal(("valheim", "join", "Valheim"), ("", "general", ""));

            var converted = await SuiteCommand.ReadKnowledgeAsync(list);
            converted.Select(d => (d.Folder, d.Name, d.Subject, d.Kind)).Should().Equal(
                ("valheim", "Valheim guide settings", "Valheim", "settings"), ("valheim", "Valheim guide trouble", "Valheim", "trouble"));
            converted[1].Text.Should().Be("# Valheim guide\n\n## Valheim: ports\n\nUDP 2456.\n");
            converted[1].Attribution!.Credit.Should().Be("From the wiki");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
