using TheKrystalShip.Assistant.Front;
using TheKrystalShip.Assistant.Front.Identity;

var front = FrontHost.Build(args);

// The header source starts first: a source that cannot listen stops the front before it serves anybody, since the
// harness could then call no product's agent.
var source = HeaderSourceHost.Build(front);
if (source is not null)
    await source.StartAsync();

try
{
    await front.RunAsync();
}
finally
{
    if (source is not null)
    {
        await source.StopAsync();
        await source.DisposeAsync();
    }
}
