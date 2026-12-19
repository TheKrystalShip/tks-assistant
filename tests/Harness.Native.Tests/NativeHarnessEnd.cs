using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Testing;

namespace TheKrystalShip.Harness.Native.Tests;

/// <summary>
/// The end of a test that built a harness in an app's process. Disposing the harness cancels its turns without waiting for
/// them, and a turn's work goes on past its last frame (what its end records, its report, its memory review), all of it in
/// the state directory. So the end waits for every turn the test opened to be over, its end's work included, before the
/// harness is disposed and the test's directory deleted.
/// </summary>
internal static class NativeHarnessEnd
{
    /// <summary>
    /// Waits for the turns of <paramref name="services"/>'s harness, disposes it and deletes <paramref name="root"/>. A turn
    /// the test left waiting on an answer, a gate or a settle fails the test at <see cref="Eventually.Ceiling"/>.
    /// </summary>
    public static async Task EndAsync(ServiceProvider services, string root)
    {
        var harness = services.GetRequiredService<LocalHarness>();
        await harness.TurnsIdleAsync().WaitAsync(Eventually.Ceiling);
        await harness.ReviewsIdleAsync().WaitAsync(Eventually.Ceiling);
        services.Dispose();
        Directory.Delete(root, recursive: true);
    }
}
