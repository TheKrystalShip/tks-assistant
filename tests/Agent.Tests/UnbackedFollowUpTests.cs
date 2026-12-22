using TheKrystalShip.Agent.Replies;

namespace TheKrystalShip.Agent.Tests;

/// <summary>
/// What a promise to come back to the person later reads like, from replies an assistant ended its turn on, and what a
/// reply that shares its words without promising reads like; and that the check asks only while nothing is watched.
/// </summary>
public sealed class UnbackedFollowUpTests
{
    [Theory]
    [InlineData("The Valheim server is starting. I'll let you know as soon as it's ready for people to join.")]
    [InlineData("I will monitor the startup process. Once it is fully running, I can check the network path.")]
    [InlineData("I'll keep an eye on Ketchup and tell you if it goes down.")]
    [InlineData("I will be sure to let you know when the backup has finished.")]
    [InlineData("I'm going to notify you once everyone has left.")]
    [InlineData("I'll remind you in two hours to restart it.")]
    [InlineData("I’ll tell you when Nuria replies.")]
    [InlineData("I'll check back in a few minutes.")]
    [InlineData("Bob is still online on Ketchup, so I'm still keeping an eye on it for you.")]
    [InlineData("I am now monitoring the server.")]
    [InlineData("I'll read out each step as you move to it. You are currently on step 1.")]
    [InlineData("I'll read out each new step for you. You're currently on step 1.")]
    [InlineData("I'll read out each step for you as you move through them.")]
    [InlineData("I'll wait for you to add a dinner to next Wednesday's plan and will then add those ingredients to your list.")]
    [InlineData("As soon as it's on the plan, I'll add those ingredients to your shopping list.")]
    [InlineData("I will restart it once everyone has left.")]
    public void A_promise_to_come_back_later_is_found(string reply) =>
        UnbackedFollowUp.In(reply).Should().NotBeNull();

    [Theory]
    // What the person may do is no promise of the assistant's.
    [InlineData("Let me know if you want me to restart it.")]
    [InlineData("You can ask me again later to check on it.")]
    // A report of what was done.
    [InlineData("I let them know the server is up.")]
    [InlineData("They are watching the film now, and I was monitoring it.")]
    // A promise refused.
    [InlineData("I'm not watching it any more.")]
    [InlineData("I will not keep watching it; ask me again later.")]
    // The person's next words start a turn.
    [InlineData("I'll import it once you confirm.")]
    [InlineData("Once you tell me which one, I'll add it to your list.")]
    [InlineData("When you're ready, I'll walk you through the next step.")]
    [InlineData("I'll wait for your answer.")]
    [InlineData("I'll leave the mushrooms out.")]
    [InlineData("I will not restart it once everyone has left.")]
    // A promise to look now is the deferred-look check's.
    [InlineData("I'll check the logs.")]
    public void A_reply_that_promises_no_later_message_is_left_alone(string reply) =>
        UnbackedFollowUp.In(reply).Should().BeNull();

    [Fact]
    public void The_check_asks_only_while_no_monitor_stands()
    {
        const string promise = "I'll let you know when it's ready.";
        var watching = false;
        var check = ReplyChecks.UnbackedFollowUpCheck(() => watching);

        check.Inspect(promise).Should().NotBeNull();
        watching = true;
        check.Inspect(promise).Should().BeNull("a monitor will bring the assistant back");
    }
}
