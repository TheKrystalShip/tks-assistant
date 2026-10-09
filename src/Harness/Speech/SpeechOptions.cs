namespace TheKrystalShip.Harness.Speech;

/// <summary>The harness's speech configuration. Bound from <c>Speech</c>.</summary>
public sealed class SpeechOptions
{
    public const string Section = "Speech";

    /// <summary>Whether the harness uses a speech daemon at all; off answers every speech path as a host without one.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>The unix socket of the speech daemon. The harness is its one client.</summary>
    public string SocketPath { get; set; } = "/run/tks-speech/speech.sock";
}
