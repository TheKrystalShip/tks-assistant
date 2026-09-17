using FluentAssertions;

using Xunit;

namespace TheKrystalShip.Discord.Voice.Tests;

/// <summary>
/// One speaker's audio, from the frame that arrives to the command handed on. Every rule here is a
/// duration or a loudness, so each is driven at its edge with a clock that is passed in rather than
/// waited on.
/// </summary>
public class SpeakerListenerTests
{
    private static readonly DateTimeOffset T0 = new(2026, 9, 17, 20, 0, 0, TimeSpan.Zero);

    private static readonly ListeningLimits Limits = new(
        ScanWindow: TimeSpan.FromSeconds(3),
        ScanStride: TimeSpan.FromMilliseconds(500),
        CommandQuiet: TimeSpan.FromMilliseconds(600),
        MaxCommand: TimeSpan.FromSeconds(8));

    private readonly SpeakerListener _listener = new(1, "speaker1", 7, 9, Limits);
    private DateTimeOffset _now = T0;
    private bool _attending;

    /// <summary>20 ms of 16 kHz mono at a fixed amplitude: a square wave, whose RMS is the amplitude.</summary>
    private static byte[] Frame(short amplitude)
    {
        var frame = new byte[640];
        for (int i = 0; i < 320; i++)
        {
            short sample = (short)(i % 2 == 0 ? amplitude : -amplitude);
            frame[i * 2] = (byte)(sample & 0xFF);
            frame[i * 2 + 1] = (byte)((sample >> 8) & 0xFF);
        }
        return frame;
    }

    private static readonly byte[] Voiced = Frame(3000);
    private static readonly byte[] Quiet = Frame(20);

    /// <summary>Feeds <paramref name="ms"/> of frames, advancing the clock with each.</summary>
    private List<VoiceUtterance> Feed(int ms, byte[] frame)
    {
        var handed = new List<VoiceUtterance>();
        for (int at = 0; at < ms; at += 20)
        {
            _now += TimeSpan.FromMilliseconds(20);
            if (_listener.Append(frame, _now, () => _attending) is { } full) handed.Add(full);
        }
        return handed;
    }

    private static VoiceScanResult Read => new(VoiceScanOutcome.Read);

    [Fact]
    public void LoudnessIsMeasuredAsRootMeanSquare()
    {
        SpeakerListener.Rms(Voiced).Should().BeApproximately(3000, 1);
        SpeakerListener.Rms(Quiet).Should().BeLessThan(SpeakerListener.VoicedRms);
        SpeakerListener.Rms([]).Should().Be(0);
    }

    [Fact]
    public void NothingIsScannedUntilThereIsAWindowWorthReading()
    {
        // A second of speech is the least worth reading: shorter windows misread the trigger.
        Feed(900, Voiced);
        _listener.TakeScan().Should().BeNull();

        Feed(200, Voiced);
        _listener.TakeScan().Should().NotBeNull();
    }

    [Fact]
    public void SilenceIsNeverScanned()
    {
        // An open microphone in a quiet room sends frames all evening; reading them would spend the
        // recogniser on nothing.
        Feed(5000, Quiet);

        _listener.TakeScan().Should().BeNull();
        _listener.UnscannedSince.Should().BeNull();
    }

    [Fact]
    public void AWindowIsTheMostRecentAudioAndNoMore()
    {
        Feed(10_000, Voiced);

        ScanTicket ticket = _listener.TakeScan()!;

        ticket.Window.Duration.Should().Be(TimeSpan.FromSeconds(3));
        (ticket.To - ticket.From).Should().Be(96_000);
    }

    [Fact]
    public void TheNextScanWaitsForAStrideOfNewSpeech()
    {
        Feed(3000, Voiced);
        ScanTicket first = _listener.TakeScan()!;
        _listener.Scanned(first, Read, _now);

        Feed(480, Voiced);
        _listener.TakeScan().Should().BeNull();

        Feed(20, Voiced);
        _listener.TakeScan().Should().NotBeNull();
    }

    [Fact]
    public void OneWindowIsOutAtATime()
    {
        Feed(3000, Voiced);
        _listener.TakeScan().Should().NotBeNull();

        Feed(1000, Voiced);
        _listener.TakeScan().Should().BeNull("the first has not come back");
    }

    [Fact]
    public void AWindowTheRecogniserWasTooBusyForIsOfferedAgainWithMoreInIt()
    {
        // A busy recogniser is ordinary in a room of people talking. Treating a busy scan as read would
        // skip the half second the trigger was in.
        Feed(3000, Voiced);
        ScanTicket busy = _listener.TakeScan()!;
        _listener.Scanned(busy, new VoiceScanResult(VoiceScanOutcome.Busy), _now);

        Feed(20, Voiced);
        ScanTicket again = _listener.TakeScan()!;

        again.To.Should().BeGreaterThan(busy.To);
    }

    [Fact]
    public void FindingTheTriggerCapturesFromJustBeforeWhereTheScanSaidTheCommandStarts()
    {
        Feed(3000, Voiced);
        ScanTicket ticket = _listener.TakeScan()!;

        _listener.Scanned(ticket, new VoiceScanResult(VoiceScanOutcome.Triggered, TimeSpan.FromMilliseconds(1780)), _now);
        _listener.IsCapturing.Should().BeTrue();

        Feed(500, Voiced);
        _now += TimeSpan.FromMilliseconds(600);
        VoiceUtterance command = _listener.Close(_now)!;

        // 1780 ms into the window, less a 200 ms lead, to the end of what was said.
        command.Duration.Should().Be(TimeSpan.FromMilliseconds(3000 - 1580 + 500));
        command.Triggered.Should().BeTrue();
    }

    [Fact]
    public void ACommandEndsOnQuietEvenWhileFramesKeepArriving()
    {
        // The open microphone: frames never stop, and the end of a command is heard in the audio.
        Trigger();
        Feed(1000, Voiced);

        Feed(580, Quiet);
        _listener.Close(_now).Should().BeNull("not quiet for long enough");

        Feed(20, Quiet);
        VoiceUtterance command = _listener.Close(_now)!;

        command.Should().NotBeNull();
        _listener.IsCapturing.Should().BeFalse();
    }

    [Fact]
    public void ACommandEndsWhenFramesStopArriving()
    {
        Trigger();
        Feed(1000, Voiced);

        _now += TimeSpan.FromMilliseconds(599);
        _listener.Close(_now).Should().BeNull();

        _now += TimeSpan.FromMilliseconds(1);
        _listener.Close(_now).Should().NotBeNull();
    }

    [Fact]
    public void ACommandSaysItEndedWhenTheSpeakerLastSounded()
    {
        // The zero a person waits from, not the quiet interval after it.
        Trigger();
        Feed(1000, Voiced);
        DateTimeOffset lastSound = _now;
        _now += TimeSpan.FromSeconds(2);

        VoiceUtterance command = _listener.Close(_now)!;

        (command.StartedAt + command.Duration).Should().Be(lastSound);
    }

    [Fact]
    public void ACommandThatRunsToTheCeilingIsCutAndMarkedTruncated()
    {
        Trigger();

        List<VoiceUtterance> handed = Feed(10_000, Voiced);

        handed.Should().ContainSingle();
        handed[0].Truncated.Should().BeTrue();
        handed[0].Duration.Should().Be(TimeSpan.FromSeconds(8));
    }

    [Fact]
    public void WhatACommandHeldIsNeverScannedAgain()
    {
        // The trigger that started a command is still in the last three seconds when the command ends
        // a second later. Scanning it again would start the same command twice.
        Trigger();
        Feed(800, Voiced);
        _now += TimeSpan.FromMilliseconds(600);
        _listener.Close(_now).Should().NotBeNull();

        Feed(1000, Voiced);
        ScanTicket next = _listener.TakeScan()!;

        next.Window.Duration.Should().Be(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void ASpeakerTheBotIsWaitingOnIsCapturedFromTheirFirstSound()
    {
        _attending = true;
        Feed(2000, Quiet);
        _listener.IsCapturing.Should().BeFalse("nothing has been said");

        Feed(20, Voiced);
        _listener.IsCapturing.Should().BeTrue();
        _listener.TakeScan().Should().BeNull("a capture is not scanned");
    }

    [Fact]
    public void ACoughIntoAnOpenWindowIsNotHandedOn()
    {
        // It would spend the window the bot opened on a sound that was not an answer.
        _attending = true;
        Feed(100, Voiced);
        Feed(700, Quiet);

        _listener.Close(_now).Should().BeNull();
        _listener.IsCapturing.Should().BeFalse();
    }

    [Fact]
    public void ACompletedCommandEndsWhereTheReadingThatCompletedItEnded()
    {
        // "pause", then more talk to the room. The talk is the room's again, not part of the command.
        Trigger();
        Feed(600, Voiced);

        CompletionTicket ticket = _listener.TakeCompletion(_now, TimeSpan.FromMilliseconds(400))!;
        Feed(1000, Voiced);

        VoiceUtterance command = _listener.Completed(ticket, complete: true, _now)!;

        command.Audio.Length.Should().Be(ticket.SoFar.Audio.Length);
        _listener.IsCapturing.Should().BeFalse();
    }

    [Fact]
    public void CompletionIsReadAtMostOnceEachInterval()
    {
        Trigger();
        Feed(600, Voiced);

        CompletionTicket first = _listener.TakeCompletion(_now, TimeSpan.FromMilliseconds(400))!;
        _listener.Completed(first, complete: false, _now);

        Feed(200, Voiced);
        _listener.TakeCompletion(_now, TimeSpan.FromMilliseconds(400)).Should().BeNull();

        Feed(200, Voiced);
        _listener.TakeCompletion(_now, TimeSpan.FromMilliseconds(400)).Should().NotBeNull();
    }

    [Fact]
    public void ALateCompletionCannotEndTheNextCommand()
    {
        Trigger();
        Feed(600, Voiced);
        CompletionTicket stale = _listener.TakeCompletion(_now, TimeSpan.FromMilliseconds(400))!;

        _now += TimeSpan.FromMilliseconds(600);
        _listener.Close(_now).Should().NotBeNull();

        Feed(3000, Voiced);
        Trigger();
        Feed(600, Voiced);

        _listener.Completed(stale, complete: true, _now).Should().BeNull();
        _listener.IsCapturing.Should().BeTrue();
    }

    [Fact]
    public void LeavingTakesTheCommandBeingSaid()
    {
        Trigger();
        Feed(400, Voiced);

        _listener.Close(_now, force: true).Should().NotBeNull();
    }

    /// <summary>Scans whatever is due and reports the trigger at the start of the window.</summary>
    private void Trigger()
    {
        if (_listener.TakeScan() is not { } ticket)
        {
            Feed(1000, Voiced);
            ticket = _listener.TakeScan()!;
        }

        _listener.Scanned(ticket, new VoiceScanResult(VoiceScanOutcome.Triggered, TimeSpan.FromMilliseconds(200)), _now);
        _listener.IsCapturing.Should().BeTrue();
    }
}
