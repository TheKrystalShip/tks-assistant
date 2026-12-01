using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Mcp.Testing;

namespace TheKrystalShip.Agent.Mcp.Sample.Tests;

/// <summary>The sample's event type that is read from the kitchen log when a person polls, held to the events cases.</summary>
public sealed class SamplePolledConformance : SampleConformance
{
    protected override EventCase? Events => new(
        "recipe.cooked",
        ToolArguments.Of(("recipe", "ramen")),
        services => services.GetRequiredService<SampleWorld>().Cook("ramen", "person-1"),
        EventDelivery.Poll,
        OutsiderActions: []);
}
