using FluentAssertions;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using TheKrystalShip.Harness.Knowledge;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

using Xunit;

namespace TheKrystalShip.Harness.Tests;

/// <summary>One reading of a picture: the request made, the answer split, and a loop or a failure given nothing wrong.</summary>
public sealed class PictureDescriberTests
{
    private sealed class ReaderAgent(Result<AgentRunResult> answer) : ILlmAgent
    {
        public List<AgentTurn> Turns { get; } = [];

        public bool Ready => true;

        public Task<Result<AgentRunResult>> RunAsync(AgentTurn turn, CancellationToken cancellationToken = default)
        {
            Turns.Add(turn);
            return Task.FromResult(answer);
        }

        public IAsyncEnumerable<AgentEvent> RunStreamAsync(AgentTurn turn, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<AgentRequestView> PreviewAsync(AgentTurn turn, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public AgentRequestView? Working(string plugin, string conversationId) => null;
    }

    private static PictureDescriber DescriberOf(ReaderAgent agent) =>
        new(agent, Options.Create(new HarnessOptions { FileDescriptionTokens = 321 }), NullLogger<PictureDescriber>.Instance);

    private static Task<PictureDescription?> DescribeAsync(PictureDescriber describer) =>
        describer.DescribeAsync("kgsm", "una", "boarding.png", "image/png", [1, 2, 3], "gemma", new DateOnly(2026, 12, 13), CancellationToken.None);

    [Fact]
    public async Task One_request_carries_the_picture_with_no_tools_and_no_conversation_and_the_answer_is_split_into_what_it_is_and_its_text()
    {
        var agent = new ReaderAgent(Result.Success(new AgentRunResult("Gate B12\nBooking 4721\nIt is: a boarding pass", null)));

        var described = await DescribeAsync(DescriberOf(agent));

        described.Should().Be(new PictureDescription("a boarding pass", "Gate B12\nBooking 4721"));
        var turn = agent.Turns.Single();
        turn.Tools.Should().BeEmpty();
        turn.Ephemeral.Should().BeTrue();
        turn.MaxReplyTokens.Should().Be(321);
        turn.PromptFamily.Should().Be("gemma");
        turn.UserPrompt.Should().Contain("2026-12-13");
        var picture = turn.Attachments!.Single();
        (picture.Attachment.Name, picture.Attachment.MimeType).Should().Be(("boarding.png", "image/png"));
        picture.Bytes.Should().Equal(1, 2, 3);
    }

    [Fact]
    public async Task An_answer_that_marks_nothing_is_all_text_and_a_reading_that_loops_is_cut_where_it_began_to()
    {
        var plain = await DescribeAsync(DescriberOf(new ReaderAgent(Result.Success(new AgentRunResult("Total 12.40", null)))));
        var looped = await DescribeAsync(DescriberOf(new ReaderAgent(Result.Success(
            new AgentRunResult("Receipt\n" + string.Concat(Enumerable.Repeat("Total 12.40 Total 12.40 ", 80)), null)))));

        plain.Should().Be(new PictureDescription(null, "Total 12.40"));
        looped!.Text.Length.Should().BeLessThan(600);
    }

    [Fact]
    public async Task A_reading_that_fails_describes_nothing()
    {
        var failed = await DescribeAsync(DescriberOf(new ReaderAgent(Result.Failure<AgentRunResult>("the backend is down"))));

        failed.Should().BeNull();
    }
}
