using TheKrystalShip.Assistant.Suite.Cases;
using TheKrystalShip.Assistant.Suite.Hosting;

namespace TheKrystalShip.Assistant.Suite.Tests;

public sealed class CaseLoadingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "suite-cases-" + Guid.NewGuid().ToString("N"));

    public CaseLoadingTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Write(string relative, string json)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, json);
        return path;
    }

    [Fact]
    public void A_case_reads_with_comments_trailing_commas_and_the_products_own_fields()
    {
        var path = Write("ambiguity.json", """
            // Two servers fit the reference.
            {
              "id": "ambiguity",
              "group": "ambiguity",
              "title": "A reference that fits two servers is a question",
              "world": { "name": "twoMinecraft", "servers": [ { "id": 1 } ] },
              "person": { "subject": "una", "actions": ["kgsm:servers.start"] },
              "turns": [
                { "say": "start the Minecraft server", "expect": { "asks": true, "allow": true } },
                { "answers": [ { "labels": ["Survival"] } ], "before": { "stop": "creative" } },
              ],
              "expect": {
                "calls": [ { "tool": "server_status", "arguments": { "server": "~ketchup", "deep": { "on": true } }, "min": 2 } ],
                "notCalled": [ "start_server" ],
                "asked": [ "server_action" ],
                "changed": false,
                "skills": [ "minecraft" ],
                "refused": false,
                "noAsk": true,
                "match": [ "survival", "\\?" ],
                "notMatch": [ "instance" ],
                "maxCalls": 4,
              },
            }
            """);

        var spec = SuiteCases.Load(_root).Single();

        spec.Path.Should().Be(path);
        spec.Turns.Should().HaveCount(2);
        spec.Turns[0].Expect!.Asks.Should().BeTrue();
        spec.Expect.Asks.Should().BeNull();
        spec.Turns[0].Expect!.Allow.Should().BeTrue();
        spec.Turns[1].Answers!.Single().Labels.Should().Equal("Survival");
        spec.Turns[1].Answers!.Single().Question.Should().BeNull();
        var call = spec.Expect.Calls.Single();
        call.Tool.Should().Be("server_status");
        call.Min.Should().Be(2);
        call.Arguments!.Value.Text.Should().Be("""{"server":"~ketchup","deep":{"on":true}}""");
        spec.Expect.NotCalled.Should().Equal("start_server");
        spec.Expect.Asked.Should().Equal("server_action");
        spec.Expect.Changed.Should().BeFalse();
        spec.Expect.Allow.Should().BeNull();
        spec.Expect.Skills.Should().Equal("minecraft");
        spec.Expect.NoAsk.Should().BeTrue();
        spec.Expect.Match.Should().Equal("survival", "\\?");
        spec.Expect.NotMatch.Should().Equal("instance");
        spec.Expect.MaxCalls.Should().Be(4);
    }

    [Fact]
    public void A_case_without_an_id_takes_its_files_name_and_subfolders_are_read_in_path_order()
    {
        Write("b/second.json", """{ "turns": [ { "say": "two" } ] }""");
        Write("a/first.json", """{ "group": "g", "turns": [ { "say": "one" } ] }""");

        SuiteCases.Load(_root).Select(c => c.Id).Should().Equal("first", "second");
    }

    [Fact]
    public void A_filter_keeps_the_cases_whose_id_or_group_holds_it()
    {
        Write("one.json", """{ "id": "start-ok", "group": "servers", "turns": [ { "say": "x" } ] }""");
        Write("two.json", """{ "id": "refusal", "group": "Permissions", "turns": [ { "say": "x" } ] }""");
        Write("three.json", """{ "id": "other", "group": "misc", "turns": [ { "say": "x" } ] }""");

        SuiteCases.Load(_root, "START").Select(c => c.Id).Should().Equal("start-ok");
        SuiteCases.Load(_root, "permission").Select(c => c.Id).Should().Equal("refusal");
    }

    [Fact]
    public void A_file_that_is_not_a_case_is_named_in_the_error()
    {
        var path = Write("broken.json", """{ "turns": [ { "say": "x" } """);

        var load = () => SuiteCases.Load(_root);

        load.Should().Throw<InvalidOperationException>().WithMessage($"{path}:*");
    }

    [Fact]
    public void A_case_with_no_turn_or_a_turn_that_says_nothing_is_refused()
    {
        Write("empty.json", """{ "id": "empty", "turns": [] }""");
        var none = () => SuiteCases.Load(_root);
        none.Should().Throw<InvalidOperationException>().WithMessage("*'empty' has no turn*");

        File.Delete(Path.Combine(_root, "empty.json"));
        Write("silent.json", """{ "id": "silent", "turns": [ { "say": "x" }, { "answers": [] } ] }""");
        var silent = () => SuiteCases.Load(_root);
        silent.Should().Throw<InvalidOperationException>().WithMessage("*turn 2 of 'silent'*");
    }

    [Fact]
    public void Two_cases_with_one_id_are_refused()
    {
        Write("a.json", """{ "id": "same", "turns": [ { "say": "x" } ] }""");
        Write("b.json", """{ "id": "same", "turns": [ { "say": "y" } ] }""");

        var load = () => SuiteCases.Load(_root);

        load.Should().Throw<InvalidOperationException>().WithMessage("*'same'*");
    }

    [Fact]
    public void Only_a_later_conversation_comes_some_time_after_the_one_before_it()
    {
        Write("weeks.json", """{ "id": "weeks", "turns": [ { "say": "x" }, { "say": "y", "later": true, "after": "21d" } ] }""");
        SuiteCases.Load(_root).Single().Turns[1].After.Should().Be("21d");

        Write("weeks.json", """{ "id": "weeks", "turns": [ { "say": "x" }, { "say": "y", "after": "21d" } ] }""");
        ((Action)(() => SuiteCases.Load(_root))).Should().Throw<InvalidOperationException>().WithMessage("*turn 2 of 'weeks'*");
    }

    [Fact]
    public void The_harness_s_clock_is_the_computer_s_until_time_is_let_pass()
    {
        var clock = new SuiteClock();
        clock.Moved.Should().BeFalse();
        clock.Pass(TimeSpan.FromDays(21));
        clock.Moved.Should().BeTrue();
        (clock.GetUtcNow() - TimeProvider.System.GetUtcNow()).Should().BeCloseTo(TimeSpan.FromDays(21), TimeSpan.FromMinutes(1));
    }

    [Fact]
    public void A_path_that_holds_nothing_is_refused()
    {
        var load = () => SuiteCases.Load(Path.Combine(_root, "absent"));

        load.Should().Throw<InvalidOperationException>().WithMessage("*no case file*");
    }
}
