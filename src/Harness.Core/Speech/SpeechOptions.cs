namespace TheKrystalShip.Harness.Speech;

/// <summary>The harness's speech configuration. Bound from <c>Speech</c>.</summary>
public sealed class SpeechOptions
{
    public const string Section = "Speech";

    /// <summary>Whether the harness uses a speech daemon at all; off answers every speech path as a host without one.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// The unix socket of the speech daemon, such as <c>/run/tks-voice/voice.sock</c>. The harness is its one client. Empty
    /// serves the harness without speech.
    /// </summary>
    public string SocketPath { get; set; } = "";
}
