using System.Text.Json;
using System.Text.Json.Serialization;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Agent.Plugin.Testing;
using TheKrystalShip.Agent.Plugin.Tests.Notes;

namespace TheKrystalShip.Agent.Plugin.Tests;

/// <summary>What the asking tool keeps with its question.</summary>
public sealed record InstallResume(string Mod, string[] Candidates);

[JsonSerializable(typeof(InstallResume))]
public sealed partial class InstallJson : JsonSerializerContext;

/// <summary>A tool asks the person, and the person's answer goes to the tool.</summary>
public class ToolQuestionTests
{
    // Written by hand so the generated tool list the notes plugin registers stays as it is.
    private sealed class Install : AssistantTool<Install.Args, NotesPrincipal>
    {
        public sealed record Args;

        public override string Name => "install";

        protected override bool TryReadArguments(JsonElement json, out Args? args, out string? error)
        {
            args = new Args();
            error = null;
            return true;
        }

        protected override ValueTask<ToolResult> RunAsync(Args args, ToolCall<NotesPrincipal> call) =>
            ValueTask.FromResult(call.Ask(
                [
                    new AskedQuestion
                    {
                        Question = "Which mod?", Header = "Mod",
                        Options = [new QuestionOption { Label = "100" }, new QuestionOption { Label = "200" }],
                    },
                ],
                new InstallResume("pack", ["100", "200"])));

        protected override ValueTask<ToolResult> AnsweredAsync(
            ResumePayload resume, IReadOnlyList<QuestionAnswer> answers, ToolCall<NotesPrincipal> call)
        {
            var kept = resume.Read<InstallResume>();
            if (!call.Principal.CanWrite)
                throw new ToolRefusal("This person may not install.");

            var pick = answers.Single(a => a.Header == "Mod").Labels.Single();
            return ValueTask.FromResult(kept.Candidates.Contains(pick)
                ? ToolResult.Ok($"Installed {pick} of {kept.Mod} for {call.Person.Subject}.")
                : ToolResult.Error($"{pick} is not a candidate."));
        }
    }

    private sealed class Silent : AssistantTool<Install.Args, NotesPrincipal>
    {
        public override string Name => "silent";

        protected override bool TryReadArguments(JsonElement json, out Install.Args? args, out string? error)
        {
            args = new Install.Args();
            error = null;
            return true;
        }

        protected override ValueTask<ToolResult> RunAsync(Install.Args args, ToolCall<NotesPrincipal> call) =>
            ValueTask.FromResult(ToolResult.Ok("done"));
    }

    private static readonly ToolTestOptions Options = new() { Cards = [InstallJson.Default] };

    private static readonly QuestionAnswer[] Pick100 = [new() { Header = "Mod", Question = "Which mod?", Labels = ["100"] }];

    [Fact]
    public async Task A_tool_that_asks_returns_its_questions_and_no_result()
    {
        var asked = await ToolTest.RunAsync(new Install(), "{}", new NotesPrincipal(true), Options);

        asked.IsError.Should().BeFalse();
        asked.Questions.Should().ContainSingle().Which.Options.Select(o => o.Label).Should().Equal("100", "200");
        asked.Proposal.Should().BeNull();
    }

    [Fact]
    public async Task The_answer_reaches_the_tool_with_the_payload_it_attached()
    {
        var asked = await ToolTest.RunAsync(new Install(), "{}", new NotesPrincipal(true), Options);

        var answered = await asked.AnswerAsync(Pick100);

        answered.IsError.Should().BeFalse();
        answered.Text.Should().Be("Installed 100 of pack for test-user.");
    }

    [Fact]
    public async Task The_answer_runs_as_the_person_who_gave_it()
    {
        var asked = await ToolTest.RunAsync(new Install(), "{}", new NotesPrincipal(true), Options);

        var answered = await asked.AnswerAsync(Pick100, by: new PluginPerson("reader", "Reader", new NotesPrincipal(false)));

        answered.IsError.Should().BeTrue();
        answered.Text.Should().Be("This person may not install.");
    }

    [Fact]
    public async Task A_result_of_the_answer_handler_is_an_ordinary_result()
    {
        var asked = await ToolTest.RunAsync(new Install(), "{}", new NotesPrincipal(true), Options);

        var answered = await asked.AnswerAsync([new() { Header = "Mod", Question = "Which mod?", Labels = ["300"] }]);

        answered.IsError.Should().BeTrue();
        answered.Text.Should().Be("300 is not a candidate.");
    }

    [Fact]
    public async Task A_payload_that_is_missing_ends_the_answer_as_a_failure_that_does_nothing()
    {
        var context = PluginToolContext.ForTesting(
            new PluginPerson("u", "U", new NotesPrincipal(true)), cards: new CardSerializer([InstallJson.Default]));

        var result = await new Install().AnswerAsync(null, Pick100, context);

        result.IsError.Should().BeTrue();
        result.Text.Should().Be("What this question was asked for was not kept, so nothing was done.");
    }

    [Fact]
    public async Task A_tool_that_never_asks_refuses_an_answer()
    {
        var context = PluginToolContext.ForTesting(new PluginPerson("u", "U", new NotesPrincipal(true)));

        var result = await new Silent().AnswerAsync(null, Pick100, context);

        result.IsError.Should().BeTrue();
        result.Text.Should().Be("The silent tool asks no questions.");
    }

    [Fact]
    public async Task Answering_a_call_that_asked_nothing_is_a_test_mistake()
    {
        var ran = await ToolTest.RunAsync(new Silent(), "{}", new NotesPrincipal(true), Options);

        var act = () => ran.AnswerAsync(Pick100);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }
}
