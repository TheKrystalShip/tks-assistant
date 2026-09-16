using FluentAssertions;


using Xunit;

namespace TheKrystalShip.Discord.Voice.Tests;

/// <summary>
/// Telling a dead encrypted session from a quiet room.
/// </summary>
/// <remarks>
/// Calling this wrong in either direction is expensive: a false positive cycles a working voice
/// connection, and a false negative is the measured failure that left somebody talking to a bot that
/// could not hear a word for three minutes.
/// </remarks>
public class VoiceDecryptHealthTests
{
    private static readonly DateTimeOffset Start = new(2026, 8, 14, 17, 43, 0, TimeSpan.Zero);

    private readonly VoiceDecryptHealth _health = new();

    private void Fail(int times)
    {
        for (var i = 0; i < times; i++) _health.Failed();
    }

    private void Receive(int times)
    {
        for (var i = 0; i < times; i++) _health.Received();
    }

    /// <summary>Opens the first window, which no evidence can predate.</summary>
    private void Open() => _health.IsBroken(Start);

    private DateTimeOffset After(double seconds) => Start.AddSeconds(seconds);

    [Fact]
    public void AQuietRoomIsNotABrokenSession()
    {
        // Nobody talking is no failures and no frames, which is most of any voice channel's life.
        Open();

        _health.IsBroken(After(30)).Should().BeFalse();
    }

    [Fact]
    public void FramesArrivingIntactIsHealthyHoweverManyAlsoFailed()
    {
        // The documented baseline is a few percent lost, and a re-key loses a burst. What matters is
        // that something is getting through.
        Open();
        Fail(400);
        Receive(50);

        _health.IsBroken(After(11)).Should().BeFalse();
    }

    [Fact]
    public void FailuresWithNothingGettingThroughIsABrokenSession()
    {
        // The measured failure: fifty packets a second, every one refused, for minutes, with the
        // connection reporting itself healthy the whole time.
        Open();
        Fail(500);

        _health.IsBroken(After(11)).Should().BeTrue();
    }

    [Fact]
    public void AHandfulOfFailuresIsATransitionNotAFailure()
    {
        Open();
        Fail(20);

        _health.IsBroken(After(11)).Should().BeFalse();
    }

    [Fact]
    public void NothingIsDecidedBeforeTheWindowIsUp()
    {
        // Judging early would convict a re-key, whose failures come first and whose frames follow.
        Open();
        Fail(500);

        _health.IsBroken(After(3)).Should().BeFalse();
    }

    [Fact]
    public void EachWindowIsJudgedOnItsOwnEvidence()
    {
        // A session that lost a burst and then recovered is working. A running total would convict
        // it for the rest of its life.
        Open();
        Fail(500);
        _health.IsBroken(After(11)).Should().BeTrue();

        Receive(50);
        _health.IsBroken(After(22)).Should().BeFalse();
    }

    [Fact]
    public void AReconnectForgetsWhatTheOldConnectionDid()
    {
        // New handshake, new keys: nothing measured about the last session says anything about this
        // one, and carrying it over would re-cycle a connection that has just been rebuilt.
        Open();
        Fail(500);

        _health.Reset();

        _health.IsBroken(After(11)).Should().BeFalse();
    }

    [Fact]
    public void CountingIsSafeFromEveryStreamAtOnce()
    {
        // Failures arrive on Discord.Net's log thread and frames on one read loop per speaker.
        Open();
        Parallel.For(0, 1000, _ => _health.Failed());
        Parallel.For(0, 1000, _ => _health.Received());

        _health.IsBroken(After(11)).Should().BeFalse("a thousand frames got through");
    }

    [Fact]
    public void SilenceIsNotEvidenceTheKeysWork()
    {
        // The measured failure behind this: libdave passes the Opus silence packet through without
        // decrypting it, so a session refusing every frame of speech still delivers the silence each
        // client sends after talking. It decodes to zeros and must not count as getting through.
        Open();
        Fail(500);

        _health.Received(new byte[3840]).Should().BeFalse();

        _health.IsBroken(After(11)).Should().BeTrue();
    }

    [Fact]
    public void AFrameWithSoundInItIsEvidenceTheKeysWork()
    {
        Open();
        Fail(500);

        var pcm = new byte[3840];
        pcm[1917] = 0x12;
        _health.Received(pcm).Should().BeTrue();

        _health.IsBroken(After(11)).Should().BeFalse();
    }

    [Fact]
    public void ADecryptFailureOnTheLibraryLogIsCounted() =>
        _health.Observe(new global::Discord.LogMessage(
                global::Discord.LogSeverity.Warning, "Audio #1", "Failed to decrypt audio frame"))
            .Should().BeTrue();

    [Theory]
    [InlineData("Connected to voice")]
    [InlineData("Received a frame")]
    [InlineData("")]
    public void AnyOtherLibraryLineIsNot(string message) =>
        _health.Observe(new global::Discord.LogMessage(global::Discord.LogSeverity.Info, "Audio #1", message))
            .Should().BeFalse();

    [Fact]
    public void FailuresReadOffTheLogBreakASessionExactlyAsCountedOnesDo()
    {
        // Observing is how a host reports failures, so it has to carry the same weight as the counter
        // it feeds — otherwise a session read off the log never looks broken however dead it is.
        Open();
        for (var i = 0; i < 500; i++)
            _health.Observe(new global::Discord.LogMessage(
                global::Discord.LogSeverity.Warning, "Audio #1", "Failed to decrypt audio frame"));

        _health.IsBroken(After(11)).Should().BeTrue();
    }
}
