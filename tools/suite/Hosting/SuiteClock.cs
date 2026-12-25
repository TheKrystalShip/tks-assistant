namespace TheKrystalShip.Assistant.Suite.Hosting;

/// <summary>The harness's clock in a run: the computer's, moved on by the days a case lets pass between two of its conversations.</summary>
public sealed class SuiteClock : TimeProvider
{
    private long _passed;

    /// <summary>Whether any time was let pass, so that the harness no longer stands on today.</summary>
    public bool Moved => Interlocked.Read(ref _passed) > 0;

    /// <summary>Lets <paramref name="time"/> pass at once.</summary>
    public void Pass(TimeSpan time) => Interlocked.Add(ref _passed, time.Ticks);

    public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + TimeSpan.FromTicks(Interlocked.Read(ref _passed));
}
