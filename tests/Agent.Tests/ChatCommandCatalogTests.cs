using TheKrystalShip.Agent.Commands;

namespace TheKrystalShip.Agent.Tests;

/// <summary>A deployment's command catalog: what it offers whom, and how it reads what was typed.</summary>
public sealed class ChatCommandCatalogTests
{
    private static ChatCommandCatalog Catalog() => new(
    [
        .. BaselineCommands.All("chat"),
        new ChatCommand("autorun", "Run without asking", "autorun", Mutates: true,
            Options: [ChatCommandCatalog.StateOption("auto-run")]),
    ]);

    [Fact]
    public void TheBaseline_IsTheSixCommandsEveryAssistantOffers_InTheOrderTheyAreShown()
    {
        BaselineCommands.All("chat").Select(c => c.Name)
            .Should().Equal("help", "tools", "compact", "new", "memory", "think");
        BaselineCommands.All("chat").Should().OnlyContain(c => c.Action == "chat");
    }

    [Fact]
    public void ACallerIsOfferedOnlyWhatTheyHold()
    {
        Catalog().For(action => action == "chat").Select(c => c.Name).Should().NotContain("autorun");
        Catalog().For(_ => true).Select(c => c.Name).Should().EndWith("autorun");
    }

    [Theory]
    [InlineData("help")]
    [InlineData("HELP")]
    [InlineData("  Help ")]
    public void FindingACommand_IgnoresCaseAndSpacing(string typed)
    {
        Catalog().Find(typed)!.Name.Should().Be("help");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("nope")]
    public void FindingNothing_IsNull(string? typed)
    {
        Catalog().Find(typed).Should().BeNull();
    }

    [Fact]
    public void TwoCommandsWithOneName_AreRefused()
    {
        var build = () => new ChatCommandCatalog(
        [
            .. BaselineCommands.All("chat"),
            new ChatCommand("Help", "Another help", "chat", Mutates: false, Options: []),
        ]);

        build.Should().Throw<ArgumentException>().WithMessage("Two commands are called /help*");
    }

    [Theory]
    [InlineData(null, true, null)]
    [InlineData("", true, null)]
    [InlineData("on", true, true)]
    [InlineData(" OFF ", true, false)]
    [InlineData("yes", false, null)]
    public void ASwitchArgument_IsOnOffOrToggle_AndNothingElse(string? argument, bool accepted, bool? state)
    {
        ChatCommandCatalog.TryReadState(argument, out var read).Should().Be(accepted);
        read.Should().Be(state);
    }
}
