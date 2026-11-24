using TheKrystalShip.Agent.Replies;

namespace TheKrystalShip.Agent.Tests;

public sealed class UnreadResultsTests
{
    private static readonly string FirstPage =
        UnreadResults.Opening("girona half marathon winner", 1) + "\n1. Route\n</search_results>\nResults 1-3 of 6. "
        + UnreadResults.PointerFor("girona half marathon winner", 2, 3);

    [Theory]
    [InlineData("I couldn't find the winner of the women's race.")]
    [InlineData("I was unable to find who won.")]
    [InlineData("There is no information about the winner in the results.")]
    [InlineData("I don't know who won it.")]
    public void A_reply_that_gives_up_with_the_next_page_unread_is_found(string reply) =>
        UnreadResults.In(reply, FirstPage).Should().Be(("girona half marathon winner", 2));

    [Fact]
    public void A_reply_that_answers_is_left_alone() =>
        UnreadResults.In("Marta Puig won the women's race in 1:12:04.", FirstPage).Should().BeNull();

    [Fact]
    public void Once_the_page_was_read_a_reply_that_gives_up_stands()
    {
        var both = FirstPage + "\n" + UnreadResults.Opening("girona half marathon winner", 2) + "\n4. Shoes\n</search_results>\nResults 4-6 of 6: that is all of them.";

        UnreadResults.In("I couldn't find the winner.", both).Should().BeNull();
    }

    [Fact]
    public void A_turn_with_no_paged_search_is_left_alone() =>
        UnreadResults.In("I couldn't find the file.", "No such file.").Should().BeNull();

    [Fact]
    public void The_nudge_names_the_call_to_make() =>
        UnreadResults.NudgeFor(("girona half marathon winner", 2))
            .Should().Contain("Call web_search with query \"girona half marathon winner\" and page 2 now");
}
