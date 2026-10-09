using System.Text.Json;

using TheKrystalShip.Agent.Service.Turns;

namespace TheKrystalShip.Agent.Service.Tests;

/// <summary>The frame a surface reads while a turn compacts its context.</summary>
public sealed class CompactingFrameTests
{
    [Theory]
    [InlineData("clearing")]
    [InlineData("summarizing")]
    public void ACompactingEvent_SerializesItsStage_UnderTheDocumentedFrameName(string stage)
    {
        TurnStream.Compacting.Should().Be("context.compacting");

        var json = JsonSerializer.Serialize(new CompactingEvent(stage), AssistantWire.Json);

        json.Should().Be($$"""{"stage":"{{stage}}"}""");
    }
}
