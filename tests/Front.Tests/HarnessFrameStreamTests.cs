using System.Reflection;
using System.Runtime.CompilerServices;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Assistant.Front.Harness;
using TheKrystalShip.Hosting;

namespace TheKrystalShip.Assistant.Front.Tests;

/// <summary>Nothing the harness says is lost at the front for a name nobody wrote down here: what it sends, and what it refuses.</summary>
public class HarnessFrameStreamTests
{
    // What the harness sends an app that runs it in its own process, on a turn's stream alone.
    private static readonly string[] InProcess = [FrameTypes.ToolCalled, FrameTypes.MemoryOpen];

    [Fact]
    public void Every_frame_of_the_contract_is_read_as_the_type_that_bears_its_name()
    {
        var frames = typeof(HarnessFrame).Assembly.GetTypes().Where(t => t.IsSubclassOf(typeof(HarnessFrame)) && !t.IsAbstract)
            .ToDictionary(t => ((HarnessFrame)RuntimeHelpers.GetUninitializedObject(t)).Type);

        var unread = frames.Where(f => HarnessFrameStream.Decode(f.Key, "{}")?.GetType() != f.Value).Select(f => f.Key);

        unread.Should().BeEquivalentTo(InProcess);
    }

    [Fact]
    public void Every_refusal_a_person_can_meet_keeps_its_code()
    {
        // The harness answers these to its own work and to an app that runs its tools, never to a page.
        string[] elsewhere = [HarnessErrors.NothingToTell, HarnessErrors.ModelAway, HarnessErrors.CallUnknown, HarnessErrors.CallClosed];
        // The front answers these itself (FrontRelay), with what became of the change.
        string[] ownWords = [HarnessErrors.ConfirmationUnknown, HarnessErrors.ConfirmationHandled];
        var codes = typeof(HarnessErrors).GetFields(BindingFlags.Public | BindingFlags.Static).Select(f => (string)f.GetRawConstantValue()!);

        codes.Where(code => PersonRefusals.Of(code) is (502, "The assistant could not do that.", _)).Should().BeEquivalentTo([.. elsewhere, .. ownWords]);
    }
}
