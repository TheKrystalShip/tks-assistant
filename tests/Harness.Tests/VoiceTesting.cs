using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Harness.Tests;

/// <summary>The person speaking on the page they have open (<see cref="HarnessFixture.MineAsync"/>).</summary>
internal static class VoiceTesting
{
    public static async Task<VoiceSession> OpenVoiceAsync(
        this HarnessFixture fx, string conversation = "c1", string opener = VoiceOpeners.Button, bool speak = false, string? endpointing = null) =>
        await (await fx.MineAsync()).Surface.OpenVoiceAsync(
            new VoiceOpen { ConversationId = conversation, Opener = opener, Speak = speak, Endpointing = endpointing }, CancellationToken.None);

    public static async Task CloseVoiceAsync(this HarnessFixture fx) => await (await fx.MineAsync()).Surface.CloseVoiceAsync(CancellationToken.None);

    public static async Task<VoiceOutcome> HearAsync(this HarnessFixture fx, VoiceUtterance said) =>
        await (await fx.MineAsync()).Surface.HearAsync(said, CancellationToken.None);

    /// <summary>A turn of the person's that their speaking opened.</summary>
    public static async Task<Turn> SpokenAsync(this HarnessFixture fx, VoiceOutcome outcome) =>
        await (await fx.MineAsync()).ShowAsync(outcome.TurnId!);

    /// <summary>A recording, as it is sent: the protocol's sound.</summary>
    public static SpokenAudio Sound(byte[] pcm, string type = "audio/L16; rate=16000") => new() { Data = pcm, MimeType = type };
}
