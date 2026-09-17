using FluentAssertions;


using Xunit;

namespace TheKrystalShip.Discord.Voice.Tests;

/// <summary>
/// The two tones, as a waveform.
/// </summary>
/// <remarks>
/// Everything asserted here is audible when it is wrong: a buffer in the wrong format is noise, one
/// that starts or ends on a non-zero sample clicks, one that clips tears, and one that opens on
/// silence arrives late. None of it is catchable by reading the arithmetic.
/// </remarks>
public class VoiceChimesTests
{
    private const int BytesPerFrame = 4; // stereo, 16-bit

    /// <summary>Reads the left channel back as one mono track.</summary>
    private static short[] Samples(VoiceChime chime)
    {
        byte[] pcm = VoiceChimes.Pcm(chime);
        var samples = new short[pcm.Length / BytesPerFrame];

        for (var i = 0; i < samples.Length; i++)
            samples[i] = BitConverter.ToInt16(pcm, i * BytesPerFrame);

        return samples;
    }

    [Theory]
    [InlineData(VoiceChime.Listening)]
    [InlineData(VoiceChime.Working)]
    public void IsWrittenInTheFormatAVoiceConnectionReads(VoiceChime chime)
    {
        // 48 kHz stereo signed 16-bit. A buffer whose length is not a whole number of frames is
        // written to the stream one byte out of alignment and every sample after it is garbage.
        byte[] pcm = VoiceChimes.Pcm(chime);

        pcm.Length.Should().BeGreaterThan(0);
        (pcm.Length % BytesPerFrame).Should().Be(0);
    }

    [Fact]
    public void TheWorkingToneRingsForExactlyWhatTheStreamWillSend()
    {
        // Anything shorter is padded out to this length before it goes anywhere, so a shorter tone
        // would occupy the connection for the same time and spend the difference on silence.
        VoiceChimes.Pcm(VoiceChime.Working).Length.Should().Be(SendableAudio.PreloadBytes);
    }

    [Fact]
    public void TheListeningToneIsHeardInItsFirstFrame()
    {
        // It tells somebody mid-sentence that they were heard, so silence at its front is delay on
        // the one signal whose value is arriving early. One 20 ms frame is the finest the stream
        // sends anything at.
        short[] samples = Samples(VoiceChime.Listening);

        int audible = Array.FindIndex(samples, s => Math.Abs((int)s) > short.MaxValue / 100);

        audible.Should().BeInRange(0, At(0.02));
    }

    [Fact]
    public void TheWorkingNoteMellowsAsItRings()
    {
        // The one property that separates a struck note from a beep: the upper partials die away
        // faster than the fundamental, so the sound is brighter at the start than in the tail. Equal
        // envelopes give a shape that never changes, which is heard as electronic. Measured early,
        // while the bend has barely moved the pitch, so the pitch cannot stand in for the decay.
        short[] samples = Samples(VoiceChime.Working);

        double early = Brightness(samples, At(0.03), At(0.08));
        double late = Brightness(samples, At(0.13), At(0.18));

        early.Should().BeGreaterThan(late, "the partials on top should fade first");
    }

    private static int At(double seconds) => (int)(seconds * VoiceChimes.SampleRate);

    /// <summary>
    /// How much of a stretch's energy is in its upper partials.
    /// </summary>
    /// <remarks>
    /// The energy of the sample-to-sample difference against the energy of the signal — a crude
    /// high-pass, which is all that is needed to tell a bright stretch from a mellow one. Counting
    /// zero crossings does not work here: the fundamental dominates them, so a note whose overtones
    /// have completely died away still crosses zero exactly as often.
    /// </remarks>
    private static double Brightness(short[] samples, int from, int to)
    {
        double energy = 0;
        double difference = 0;

        for (int i = from + 1; i < to; i++)
        {
            double x = samples[i];
            double d = samples[i] - samples[i - 1];
            energy += x * x;
            difference += d * d;
        }

        return energy <= 0 ? 0 : difference / energy;
    }

    [Theory]
    [InlineData(VoiceChime.Listening)]
    [InlineData(VoiceChime.Working)]
    public void StartsAndEndsOnSilence(VoiceChime chime)
    {
        // A buffer that begins or ends part-way up the waveform is a step change, which is heard as a
        // click on the front or back of every single tone.
        short[] samples = Samples(chime);

        samples[0].Should().Be(0);
        samples[^1].Should().Be(0);
    }

    [Theory]
    [InlineData(VoiceChime.Listening)]
    [InlineData(VoiceChime.Working)]
    public void NeverClipsAndStaysUnderSpeech(VoiceChime chime)
    {
        // Clipping tears; merely being loud trains people to turn down the volume the answers come
        // out of.
        short peak = Samples(chime).Max(Math.Abs);

        peak.Should().BeLessThan((short)(short.MaxValue * 0.5),
            "a marker must not arrive louder than the answer it introduces");
        peak.Should().BeGreaterThan((short)(short.MaxValue * 0.05),
            "a tone nobody can hear reports nothing");
    }

    [Fact]
    public void IsRenderedOnceAndHandedOutByReference()
    {
        // The whole point of a tone over a spoken phrase is that it costs nothing at the moment it is
        // needed. Re-rendering per play would put arithmetic back on the one path that exists to be
        // immediate.
        VoiceChimes.Pcm(VoiceChime.Listening)
            .Should().BeSameAs(VoiceChimes.Pcm(VoiceChime.Listening));
    }

    [Fact]
    public void TheTwoTonesAreDifferentBuffers()
    {
        VoiceChimes.Pcm(VoiceChime.Listening)
            .Should().NotBeSameAs(VoiceChimes.Pcm(VoiceChime.Working));
    }
}
