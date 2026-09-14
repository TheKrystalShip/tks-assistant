namespace TheKrystalShip.Discord.Voice;

/// <summary>
/// How this host wants the voice connection to behave.
/// </summary>
/// <remarks>
/// <para>
/// <b>Every value here is a transport decision</b> — when a sentence has ended, how long one may run,
/// what phrase addresses the bot, whether tones or words mark a state. What is done about a finished
/// utterance is the host's business and is configured wherever the host configures it.
/// </para>
/// <para>
/// <b>Plain properties, described by whoever hosts them.</b> A host that renders its settings for an
/// operator declares that surface on its own settings class and maps it onto this one, so the
/// description lives with the product it belongs to and this library carries no opinion about how
/// anybody's configuration page is built.
/// </para>
/// <para>
/// Nothing here can turn listening into recording: an utterance exists as bytes in memory for as long
/// as it takes to hand it on, and no value in this class changes that.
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
    /// How long somebody has to stop talking before their sentence counts as finished.
    /// </summary>
    /// <remarks>
    /// The largest single cost on the path between speaking and acting, and the cheapest one to
    /// change. Too short cuts people off mid-sentence; too long makes every answer wait.
    /// </remarks>
    public int SilenceGapMs { get; set; } = 800;

    /// <summary>The shortest sound worth passing on: below this it is a cough or a keyboard.</summary>
    public int MinUtteranceMs { get; set; } = 400;

    /// <summary>
    /// The longest one person may talk before the utterance is cut and taken as it stands.
    /// </summary>
    /// <remarks>
    /// Somebody talking without pausing is ordinary; a buffer that grows with them is not.
    /// </remarks>
    public int MaxUtteranceSeconds { get; set; } = 20;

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
    /// How much of an unfinished sentence to read while looking for the trigger. Zero waits for the end.
    /// </summary>
    /// <remarks>
    /// A speculative look that must never delay a finished sentence — it runs only while the
    /// recogniser is otherwise free, and what it buys is the tone marking "go ahead" landing while
    /// somebody is still talking instead of after they have stopped.
    /// </remarks>
    public int EarlyTriggerMs { get; set; } = 1500;

    /// <summary>
    /// How long the same speaker may carry on without repeating the trigger. Zero switches it off.
    /// </summary>
    /// <remarks>
    /// Covers a pause while somebody finds their words, so it is shorter than the wait for an answer
    /// to a question the bot asked. One utterance spends it.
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
    /// Whether somebody talking over the bot cuts off the rest of what it was saying.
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
    /// moment, and a voice channel is full of things nobody said to the bot.
    /// </remarks>
    public bool LogTranscripts { get; set; } = false;
}
