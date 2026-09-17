namespace TheKrystalShip.Discord.Voice;

/// <summary>
/// How this host wants the voice connection to behave.
/// </summary>
/// <remarks>
/// <para>
/// <b>Every value here is a transport decision</b> — what is looked through for the trigger, where a
/// command ends, what phrase addresses the bot, whether tones or words mark a state. What is done
/// about a finished command is the host's business and is configured wherever the host configures it.
/// </para>
/// <para>
/// <b>Plain properties, described by whoever hosts them.</b> A host that renders its settings for an
/// operator declares that surface on its own settings class and maps it onto this one, so the
/// description lives with the product it belongs to and this library carries no opinion about how
/// anybody's configuration page is built.
/// </para>
/// <para>
/// Nothing here can turn listening into recording: audio exists as bytes in memory for as long as a
/// command could still need it, and no value in this class changes that.
/// </para>
/// </remarks>
public class DiscordVoiceOptions
{
    /// <summary>
    /// Whether the bot may join a voice channel and listen at all.
    /// </summary>
    /// <remarks>
    /// Off by default, and deliberately: everyone in a channel the bot is in is heard, not only
    /// whoever invited it, and somebody who walks in later cannot see that it is listening. That is a
    /// decision to make on purpose rather than inherit from a default.
    /// </remarks>
    public bool Enabled { get; set; } = false;

    /// <summary>
    /// How much of each speaker's most recent audio is read at a time, looking for the trigger.
    /// </summary>
    /// <remarks>
    /// Long enough to hold the trigger whole wherever it falls, and short enough to read quickly.
    /// Measured with whisper-small: three seconds reads the trigger in every window that holds it,
    /// while a second and a half misreads it. The speech daemon's scan window has to be longer than
    /// this, or reads run away.
    /// </remarks>
    public int ScanWindowMs { get; set; } = 3000;

    /// <summary>
    /// How much new speech a speaker has to say before they are scanned again.
    /// </summary>
    /// <remarks>
    /// The latency between saying the trigger and the tone, and the number of reads a room costs: a
    /// room of people all talking costs one read per speaker per stride, and the recogniser turns away
    /// what it cannot keep up with.
    /// </remarks>
    public int ScanStrideMs { get; set; } = 500;

    /// <summary>
    /// How long somebody has to stop sounding before their command counts as finished.
    /// </summary>
    /// <remarks>
    /// Measured in the audio rather than in a gap between frames, so it works with an open microphone.
    /// Too short cuts people off mid-request; too long leaves every answer waiting.
    /// </remarks>
    public int CommandQuietMs { get; set; } = 600;

    /// <summary>
    /// The longest a command may run before it is cut and taken as it stands.
    /// </summary>
    /// <remarks>
    /// Never longer than the recogniser can read at once: audio past its window is not read at all.
    /// A command cut here is held, and what the speaker says next completes it.
    /// </remarks>
    public int MaxCommandSeconds { get; set; } = 8;

    /// <summary>Whether the bot leaves once it is the only one left in the channel.</summary>
    public bool LeaveWhenAlone { get; set; } = true;

    /// <summary>
    /// What somebody says to address the bot. Several, comma-separated, all equal.
    /// </summary>
    /// <remarks>
    /// A list because this is matched against a transcript rather than against sound: whichever way
    /// the recogniser renders the phrase is what has to be matched, and an operator who sees a variant
    /// in the log adds it here with nothing to retrain.
    /// </remarks>
    public string Triggers { get; set; } = "hey assistant";

    /// <summary>
    /// How long the same speaker may carry on without repeating the trigger. Zero switches it off.
    /// </summary>
    /// <remarks>
    /// Covers a pause while somebody finds their words, so it is shorter than the wait for an answer
    /// to a question the bot asked. One command spends it.
    /// </remarks>
    public int FollowUpSeconds { get; set; } = 10;

    /// <summary>
    /// Whether the two listening states are marked with a tone rather than a spoken phrase.
    /// </summary>
    /// <remarks>
    /// A tone says the same thing in a fifth of the time and does not wear out with repetition, which
    /// a fixed phrase does. Off, those moments are spoken instead — the state still has to be
    /// reported, since a bot waiting on somebody who does not know it is waiting eventually gets
    /// nothing.
    /// </remarks>
    public bool Chimes { get; set; } = true;

    /// <summary>Whether the bot answers out loud as well as in the chat channel.</summary>
    public bool Speak { get; set; } = true;

    /// <summary>
    /// Whether saying the trigger over the bot cuts off the rest of what it was saying.
    /// </summary>
    /// <remarks>
    /// What is dropped is the sound and never the answer: the reply is already in the chat and the
    /// turn that produced it has finished. That is what makes interrupting safe to get wrong — the
    /// worst case is reading the rest instead of hearing it.
    /// </remarks>
    public bool Interruptible { get; set; } = true;

    /// <summary>
    /// Whether recognised text is written to the log.
    /// </summary>
    /// <remarks>
    /// Off by default. It is the one setting here that turns speech into a record that outlives the
    /// moment. Commands are written at information level; what every scan read — everything anybody
    /// in the channel said — only at debug.
    /// </remarks>
    public bool LogTranscripts { get; set; } = false;
}
