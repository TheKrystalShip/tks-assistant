namespace TheKrystalShip.Harness.Voice;

/// <summary>
/// The short line said the moment a request is heard, while the answer is still being worked out. Silence reads as not
/// heard, and the natural thing to do then is to say it again. It is said alongside the work, never before it, and varied,
/// because words that never change stop being heard as a reply.
/// </summary>
public static class SpokenAcknowledgement
{
    /// <summary>The lines, in no order that matters.</summary>
    public static IReadOnlyList<string> Lines { get; } =
    [
        "Looking into it.",
        "One moment.",
        "Let me check.",
        "Checking now.",
        "On it.",
        "Give me a second.",
    ];

    /// <summary>One of the lines, at random: a rotation through a short list is a pattern people notice and start predicting.</summary>
    public static string WhileThinking() => Lines[Random.Shared.Next(Lines.Count)];
}
