using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Backends.Scheduling;
using TheKrystalShip.Llm.Interfaces;

namespace TheKrystalShip.Llm.Tests;

/// <summary>A scheduler over a fake client, for tests of what sits above it.</summary>
internal static class TestScheduler
{
    public static IBackendScheduler Over(ILlmClient client) => new BackendScheduler(
        client, new NoSlotsTopology(), Options.Create(new SchedulerOptions()), NullLogger<BackendScheduler>.Instance);
}
