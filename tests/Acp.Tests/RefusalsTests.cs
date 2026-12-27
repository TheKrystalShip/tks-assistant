using System.Reflection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Hosting;

namespace TheKrystalShip.Harness.Acp.Tests;

/// <summary>What a person is told when the harness refuses them, over the connection and on the front's routes alike.</summary>
public sealed class RefusalsTests
{
    [Fact]
    public void Every_refusal_a_person_can_meet_keeps_its_code_and_has_its_sentence()
    {
        // The harness answers these to its own work and to an app that runs its tools, never to a page.
        string[] elsewhere = [HarnessErrors.NothingToTell, HarnessErrors.ModelAway, HarnessErrors.CallUnknown, HarnessErrors.CallClosed];
        var codes = typeof(HarnessErrors).GetFields(BindingFlags.Public | BindingFlags.Static).Select(f => (string)f.GetRawConstantValue()!);

        codes.Where(code => PersonRefusals.Of(code) is (502, "The assistant could not do that.", _)).Should().BeEquivalentTo(elsewhere);
    }
}
