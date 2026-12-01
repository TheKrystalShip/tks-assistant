namespace TheKrystalShip.Harness.Turns;

/// <summary>
/// The reply of an unattended run that has nothing to tell the person. Matched as the whole reply: the run is recorded and
/// nothing is delivered or notified.
/// </summary>
public static class SilentReply
{
    /// <summary>The whole reply that says there is nothing to tell.</summary>
    public const string Marker = "[SILENT]";

    /// <summary>What a run nobody started is told, in its reminder.</summary>
    public const string Note =
        "Nobody started this turn and nobody is watching it. If there is nothing to tell the person, reply with exactly "
        + Marker + " and nothing else: it is recorded and tells no one. Anything else you write is sent to them.";

    /// <summary>Whether <paramref name="reply"/> is the marker and nothing besides it.</summary>
    public static bool Is(string? reply) => string.Equals(reply?.Trim(), Marker, StringComparison.Ordinal);
}
