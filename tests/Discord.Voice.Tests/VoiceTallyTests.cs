using FluentAssertions;

using Xunit;

namespace TheKrystalShip.Discord.Voice.Tests;

/// <summary>
/// The reading given to somebody whose only symptom is that the bot said nothing.
/// </summary>
public class VoiceTallyTests
{
    private readonly VoiceTally _tally = new();

    private static void Times(int n, Action count)
    {
        for (var i = 0; i < n; i++) count();
    }

    [Fact]
    public void AWorkingSurfaceIsNotDiagnosed()
    {
        // A diagnosis printed beside numbers that are fine is noise, and trains people to skip it.
        Times(40, _tally.Scanned);
        Times(6, _tally.ScanBusy);
        Times(3, () => { _tally.Triggered(); _tally.Captured(); _tally.Recognised(); _tally.Addressed(); _tally.Answered(); });

        _tally.Read().Diagnosis.Should().BeNull();
    }

    [Fact]
    public void TooLittleToGoOnIsNotDiagnosedEither()
    {
        // Two scans of a cough and a chair. Calling that a broken trigger sends somebody to tune a
        // phrase that is fine.
        Times(2, _tally.Scanned);

        _tally.Read().Diagnosis.Should().BeNull();
    }

    [Fact]
    public void ScansThatNeverGetReadPointAtTheDaemon()
    {
        Times(10, _tally.ScanBusy);
        Times(0, _tally.Scanned);

        _tally.Read().Diagnosis.Should().Contain("speech daemon");
    }

    [Fact]
    public void ARecogniserMostlyTooBusyToScanIsSaidSo()
    {
        Times(10, _tally.Scanned);
        Times(30, _tally.ScanBusy);

        _tally.Read().Diagnosis.Should().Contain("too busy");
    }

    [Fact]
    public void ScannedButNeverTriggeredPointsAtTheTriggerPhrase()
    {
        // The failure this tally exists for: whisper working perfectly, the trigger never matching,
        // and no way to tell the two apart from inside a voice channel.
        Times(50, _tally.Scanned);

        _tally.Read().Diagnosis.Should().Contain("trigger");
    }

    [Fact]
    public void CapturedButNeverAnsweredPointsAtPeopleBeingCutOff()
    {
        Times(50, _tally.Scanned);
        Times(5, () => { _tally.Triggered(); _tally.Captured(); _tally.Recognised(); _tally.Addressed(); });

        _tally.Read().Diagnosis.Should().Contain("cut off");
    }

    [Fact]
    public void EveryStageIsCountedSeparately()
    {
        _tally.Scanned();
        _tally.ScanBusy();
        _tally.Triggered();
        _tally.Captured();
        _tally.Recognised();
        _tally.Addressed();
        _tally.Answered();
        _tally.CompletedEarly();
        _tally.Echoed();

        _tally.Read().Should().Be(new VoiceCounts(1, 1, 1, 1, 1, 1, 1, 1, 1));
    }

    [Fact]
    public void CountingIsSafeFromEveryStreamAtOnce()
    {
        // Four people in a channel are four streams scanned and captured at the same moment.
        Parallel.For(0, 1000, _ => _tally.Scanned());

        _tally.Read().Scanned.Should().Be(1000);
    }
}
