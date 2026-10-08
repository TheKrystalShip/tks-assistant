using TheKrystalShip.Llm.Interfaces;

namespace TheKrystalShip.Llm.Backends.Scheduling;

/// <summary>
/// The topology of a backend that has no slots to address and no way to say it restarted (Ollama):
/// requests are admitted by concurrency alone, and nothing is warmed again.
/// </summary>
public sealed class NoSlotsTopology : IBackendTopology
{
    public int Slots => 0;

    public long Epoch => 0;

    public DateTimeOffset? LastRestartSeen => null;

    public Task RefreshAsync(bool force, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public void ReportUnreachable()
    {
    }
}
