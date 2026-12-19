using TheKrystalShip.Assistant.Front;
using TheKrystalShip.Assistant.Front.Identity;

var front = FrontHost.Build(args);
if (HeaderSourceHost.Build(front) is not { } source)
{
    await front.RunAsync();
    return;
}

// The header source lives and ends with the front.
front.Lifetime.ApplicationStopping.Register(() => source.StopAsync().GetAwaiter().GetResult());
await Task.WhenAll(front.RunAsync(), source.RunAsync());
