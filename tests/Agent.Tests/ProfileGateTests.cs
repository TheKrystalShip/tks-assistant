using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Agent.Profiles;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Agent.Tests;

public sealed class ProfileGateTests
{
    private static LlmToolCall Call(string tool, string? query = null) =>
        LlmToolCall.Create(new Tool(tool), query is null ? null : new Dictionary<string, string?> { ["query"] = query });

    private static ProfileGate Gate(params (string Class, int Limit)[] limits) =>
        new(TestProfile.Sample(guards: new ProfileGuards
        {
            PerMessageLimits = limits.ToDictionary(l => l.Class, l => l.Limit),
        }));

    [Fact]
    public void ACallPastItsClassLimit_IsRefused_WithAReasonTheModelCanRead()
    {
        var gate = Gate((ToolClasses.Staged, 2));

        gate.Evaluate(Call("stop_server", "a")).Allowed.Should().BeTrue();
        gate.Evaluate(Call("stop_server", "b")).Allowed.Should().BeTrue();
        var refused = gate.Evaluate(Call("stop_server", "c"));

        refused.Allowed.Should().BeFalse();
        refused.RefusalMessage.Should().Contain("at most 2 action proposals per message").And.Contain("separately");
    }

    [Fact]
    public void TheLimit_IsPerClass_NotPerTool()
    {
        var profile = TestProfile.Sample(
            tools: [TestProfile.Tool("stop_server", ToolClasses.Staged), TestProfile.Tool("start_server", ToolClasses.Staged), TestProfile.Tool("get_status")],
            guards: new ProfileGuards { PerMessageLimits = new Dictionary<string, int> { ["staged"] = 1 } });
        var gate = new ProfileGate(profile);

        gate.Evaluate(Call("stop_server")).Allowed.Should().BeTrue();
        gate.Evaluate(Call("start_server")).Allowed.Should().BeFalse();
        gate.Evaluate(Call("get_status")).Allowed.Should().BeTrue();
    }

    [Fact]
    public void AClassWithoutALimit_IsUnlimited()
    {
        var gate = Gate((ToolClasses.Staged, 1));

        for (var i = 0; i < 20; i++)
            gate.Evaluate(Call("get_status", $"{i}")).Allowed.Should().BeTrue();
    }

    [Fact]
    public void ALimitOfZero_RefusesTheClass()
    {
        var refused = Gate((ToolClasses.Fetch, 0)).Evaluate(Call("fetch_url", "https://example.org"));

        refused.Allowed.Should().BeFalse();
        refused.RefusalMessage.Should().Contain("not available");
    }

    [Fact]
    public void ARepeatedSearch_IsRefused_WithoutBeingCounted()
    {
        var gate = Gate((ToolClasses.Search, 2));

        gate.Evaluate(Call("search_docs", "port forwarding")).Allowed.Should().BeTrue();
        var repeat = gate.Evaluate(Call("search_docs", "  Port   FORWARDING "));
        repeat.Allowed.Should().BeFalse();
        repeat.RefusalMessage.Should().Contain("already made this exact search");

        // The refused repeat spent nothing: a different query is still within the limit.
        gate.Count(ToolClasses.Search).Should().Be(1);
        gate.Evaluate(Call("search_docs", "firewall")).Allowed.Should().BeTrue();
        gate.Evaluate(Call("search_docs", "third")).Allowed.Should().BeFalse();
    }

    [Fact]
    public void ARepeatedFetch_IsRefused()
    {
        var gate = Gate();

        gate.Evaluate(Call("fetch_url", "https://example.org/a")).Allowed.Should().BeTrue();
        gate.Evaluate(Call("fetch_url", "https://example.org/a")).Allowed.Should().BeFalse();
        gate.Evaluate(Call("fetch_url", "https://example.org/b")).Allowed.Should().BeTrue();
    }

    [Fact]
    public void TheSameWords_AskedWithADifferentScope_AreADifferentQuestion()
    {
        var gate = Gate();
        LlmToolCall Scoped(string scope) => LlmToolCall.Create(
            new Tool("search_docs"), new Dictionary<string, string?> { ["query"] = "ports", ["scope"] = scope });

        gate.Evaluate(Scoped("docs")).Allowed.Should().BeTrue();
        gate.Evaluate(Scoped("web")).Allowed.Should().BeTrue();
        gate.Evaluate(Scoped("web")).Allowed.Should().BeFalse();
    }

    [Fact]
    public void ARepeatedRead_IsNotRefused()
    {
        var gate = Gate();

        gate.Evaluate(Call("get_status", "x")).Allowed.Should().BeTrue();
        gate.Evaluate(Call("get_status", "x")).Allowed.Should().BeTrue();
    }

    [Fact]
    public void AToolTheProfileDoesNotDeclare_Passes()
    {
        Gate((ToolClasses.Read, 0)).Evaluate(Call("remember", "x")).Allowed.Should().BeTrue();
    }

    [Fact]
    public void Acted_IsTrueOnlyOnceACallSucceedsAndLeavesSomethingWaiting()
    {
        var gate = new ProfileGate(TestProfile.Sample());

        gate.Evaluate(Call("stop_server", "x")).Allowed.Should().BeTrue();
        gate.Acted.Should().BeFalse("a call let through has not acted until its result says so");

        gate.Observe("stop_server", isError: true, pending: false);
        gate.Acted.Should().BeFalse("a call that failed acted on nothing");

        gate.Observe("stop_server", isError: false, pending: false);
        gate.Acted.Should().BeFalse("a call that proposed nothing acted on nothing");

        gate.Observe("get_status", isError: false, pending: true);
        gate.Acted.Should().BeFalse("a read never acts");

        gate.Observe("stop_server", isError: false, pending: true);
        gate.Acted.Should().BeTrue();
    }

    [Fact]
    public void EachTurnsGate_HoldsItsOwnCounts()
    {
        var profile = TestProfile.Sample(guards: new ProfileGuards { PerMessageLimits = new Dictionary<string, int> { ["staged"] = 1 } });

        new ProfileGate(profile).Evaluate(Call("stop_server")).Allowed.Should().BeTrue();
        new ProfileGate(profile).Evaluate(Call("stop_server")).Allowed.Should().BeTrue();
    }
}
