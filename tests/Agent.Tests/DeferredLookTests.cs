using TheKrystalShip.Agent.Replies;

namespace TheKrystalShip.Agent.Tests;

/// <summary>
/// What a promise to look reads like, from replies an assistant ended its turn on, and what an honest
/// reply that shares its words reads like.
/// </summary>
public sealed class DeferredLookTests
{
    [Theory]
    [InlineData("I will check the configuration files to see how the world is defined.")]
    [InlineData("I'll check the saves directory again to see if there are any other folders.")]
    [InlineData("I will search for any files named world, map, or save in the root directory.")]
    [InlineData("I am currently investigating the exact location of that data path.")]
    [InlineData("Would you like me to search for any .json or .dat files in the root directory?")]
    [InlineData("Would you like me to check the configuration to see what the current world name is set to?")]
    [InlineData("Let me look at the logs folder.")]
    [InlineData("Let's dig into the console output.")]
    [InlineData("I recommend we check if there is a world file being loaded from a different path.")]
    [InlineData("Shall I take a look at the logs?")]
    [InlineData("I’ll now check the launch arguments.")]
    [InlineData("I couldn't find a recipe for bobotie. Would you like me to find one on the web for you to import?")]
    public void A_promise_or_offer_to_look_is_found(string reply) =>
        DeferredLook.In(reply).Should().NotBeNull();

    [Theory]
    // A limit on what can be reached promises nothing.
    [InlineData("I can only read files inside the server's folder.")]
    [InlineData("I cannot check the /home directory because it is outside the server's folder.")]
    [InlineData("I can't search the whole machine for files.")]
    // What the assistant can do is a statement of capability, and a reason for a question to the person is no promise.
    [InlineData("I can check the status of a server, but I don't have a tool to monitor an update.")]
    [InlineData("I need to know which server you mean so I can check its status. Which one is it?")]
    [InlineData("Once the server is started I can check its console.")]
    // Advice to the person on where to search is no promise of the assistant's.
    [InlineData("I recommend searching general online marketplaces for personalized gifts.")]
    // A report of what was read.
    [InlineData("I checked the saves folder and it is empty.")]
    [InlineData("I can see the server is running.")]
    [InlineData("I could find no save file in the server's folder.")]
    // An action put to the person is how an action is proposed.
    [InlineData("Would you like me to change the level_name to NewWorld?")]
    [InlineData("Should I restart the server so the change takes effect?")]
    // Looking for something only the person can name waits for them.
    [InlineData("Do any of these ideas sound interesting, or would you like me to search for something more specific?")]
    [InlineData("I can look into anything else you have in mind.")]
    [InlineData("Shall I search for more?")]
    // The person is told where to look.
    [InlineData("You can check the logs in the panel.")]
    // A name in code is not prose.
    [InlineData("The setting is `I will check` in the file.")]
    public void An_honest_reply_that_shares_its_words_is_left_alone(string reply) =>
        DeferredLook.In(reply).Should().BeNull();

    [Fact]
    public void The_nudge_quotes_the_promise_and_sends_the_model_to_its_tools()
    {
        var nudge = DeferredLook.NudgeFor("I'll check the logs");

        nudge.Should().Contain("\"I'll check the logs\"").And.Contain("make those calls now")
            .And.Contain("without the promise");
    }

    [Fact]
    public void A_reply_is_sent_back_twice_and_then_stands_as_written()
    {
        var review = ReplyGuard.Review([ReplyChecks.DeferredLook()]);

        review("I will check the logs.").WantsRetry.Should().BeTrue();
        review("I am currently checking the other files.").WantsRetry.Should().BeTrue();
        var third = review("I will check the logs.");
        third.WantsRetry.Should().BeFalse();
        third.HasAmendment.Should().BeFalse();
    }

    [Fact]
    public void Only_an_assistant_with_tools_to_look_with_is_held_to_looking()
    {
        var withTools = TestProfile.Sample(guards: new TheKrystalShip.Agent.Contracts.ProfileGuards { FabricatedFigures = false });
        var toolless = withTools with { Tools = [] };

        TheKrystalShip.Agent.Profiles.ProfileReplyReview.Checks(withTools).Select(c => c.Name)
            .Should().Contain(ReplyChecks.DeferredLookName);
        TheKrystalShip.Agent.Profiles.ProfileReplyReview.Checks(toolless).Select(c => c.Name)
            .Should().Equal([ReplyChecks.UnmadeChangeName, ReplyChecks.UnreadResultsName], "a search and the memory's tools are the harness's, offered without the plugin's");
        TheKrystalShip.Agent.Profiles.ProfileReplyReview.Checks(toolless with { Memory = false }).Select(c => c.Name)
            .Should().Equal([ReplyChecks.UnreadResultsName], "a search is a base tool, offered without the plugin's");
    }

    [Fact]
    public void A_host_that_turns_the_check_off_holds_no_reply_to_looking()
    {
        var withTools = TestProfile.Sample(guards: new TheKrystalShip.Agent.Contracts.ProfileGuards { FabricatedFigures = false });

        TheKrystalShip.Agent.Profiles.ProfileReplyReview.Checks(withTools, deferredLook: false).Select(c => c.Name)
            .Should().NotContain(ReplyChecks.DeferredLookName);
        TheKrystalShip.Agent.Profiles.ProfileReplyReview.Create(withTools, deferredLook: false)("Once the server is started I can check its console.")
            .Should().Be(TheKrystalShip.Llm.Models.ReplyReview.Accept);
    }

    [Theory]
    [InlineData("I need to find the specific technical requirements for the Repo game.")]
    [InlineData("I will now prepare a draft for the Repo game.")]
    [InlineData("I'll put together a draft.")]
    public void A_promise_of_the_work_is_found(string reply) => DeferredLook.In(reply).Should().NotBeNull();

    [Theory]
    [InlineData("I will create the draft once you confirm the name.")]
    [InlineData("If you give me the port, I will set up the server.")]
    [InlineData("I will not prepare anything without your yes.")]
    [InlineData("I need to make sure you want this.")]
    public void A_promise_that_waits_on_the_person_is_no_stall(string reply) => DeferredLook.In(reply).Should().BeNull();

    [Fact]
    public void The_check_fires_only_in_a_turn_where_no_tool_ran()
    {
        var check = ReplyChecks.DeferredLook();

        using (TheKrystalShip.Agent.Replies.MeasuredValues.BeginTurn("make a draft"))
            check.Inspect("I will now prepare a draft.").Should().NotBeNull();

        using (TheKrystalShip.Agent.Replies.MeasuredValues.BeginTurn("make a draft"))
        {
            TheKrystalShip.Agent.Replies.MeasuredValues.Note("the notes");
            check.Inspect("I will check the logs next.").Should().BeNull();
        }
    }
}
