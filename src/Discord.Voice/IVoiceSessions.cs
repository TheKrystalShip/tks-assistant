
namespace TheKrystalShip.Discord.Voice;

/// <summary>
/// The bot's presence in voice channels: which one it is listening in, per Discord server.
/// </summary>
/// <remarks>
/// <para>
/// <b>One channel per guild.</b> A second join in the same guild moves the bot rather than holding
/// two connections — Discord allows a bot one voice connection per guild, and pretending otherwise
/// would produce a second session that silently replaces the first.
/// </para>
/// <para>
/// <b>Listening is never implicit.</b> Nothing joins on its own: the bot is in a voice channel
/// because somebody asked it to be, and it leaves when asked or when the channel empties. A bot that
/// rejoins by itself is a microphone in a room nobody invited it into.
/// </para>
/// </remarks>
public interface IVoiceSessions
{
    /// <summary>Whether this host has the voice surface switched on at all.</summary>
    bool IsEnabled { get; }

    /// <summary>Joins <paramref name="channelId"/> and starts listening.</summary>
    Task<VoiceResult<VoiceSession>> JoinAsync(ulong guildId, ulong channelId, CancellationToken ct = default);

    /// <summary>Leaves whatever channel the bot is in for this guild.</summary>
    Task<VoiceResult> LeaveAsync(ulong guildId, CancellationToken ct = default);

    /// <summary>What the bot is doing in this guild's voice, or null when it is in no channel.</summary>
    VoiceSession? Describe(ulong guildId);

    /// <summary>
    /// Says <paramref name="pcm"/> — 48 kHz stereo signed 16-bit — in this guild's voice channel.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Goes through the session because the session owns the connection. Two answers arriving at once
    /// are played one after the other rather than mixed into each other, which is what talking over
    /// yourself would sound like.
    /// </para>
    /// <para>
    /// It waits for whatever is already playing, however long that takes: an answer is worth having
    /// whenever it lands. And <see cref="StopSpeaking"/> ends it, because an answer is what somebody
    /// addressing the bot mid-sentence wants to stop.
    /// </para>
    /// </remarks>
    Task<VoiceResult> SpeakAsync(ulong guildId, byte[] pcm, CancellationToken ct = default);

    /// <summary>
    /// Plays a tone — 48 kHz stereo signed 16-bit — that nothing said in the channel cuts off.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>A tone is the bot's answer to being addressed, so being addressed must not stop it.</b> The
    /// trigger is read twice for one sentence, from its opening and from the whole, and the opening's
    /// reading is what plays the listening tone. A tone that <see cref="StopSpeaking"/> could end is
    /// ended by the second reading of the very trigger it is answering: measured, the listening tone
    /// cut off part-way through when "pause" was read in full. It is a second long, so letting it
    /// finish costs nothing anybody waits on.
    /// </para>
    /// <para>
    /// <paramref name="waitAtMost"/> caps how long it queues behind whatever is already playing, and
    /// giving up is reported as a failure. A tone's <em>meaning depends on when it arrives</em>: "your
    /// turn" coming out three seconds late describes a moment that has passed, and the person hears it
    /// against whatever is happening then instead.
    /// </para>
    /// </remarks>
    Task<VoiceResult> PlayToneAsync(
        ulong guildId, byte[] pcm, TimeSpan waitAtMost, CancellationToken ct = default);

    /// <summary>
    /// Opens a recital in this guild: one answer spoken in pieces as it is written. Null when the bot
    /// is in no voice channel here.
    /// </summary>
    /// <remarks>
    /// <b>Opening one makes it the current recital</b>, which abandons any that was still running —
    /// a guild has one voice connection and therefore one answer being spoken at a time.
    /// </remarks>
    IVoiceRecital? BeginRecital(ulong guildId);

    /// <summary>
    /// Drops the rest of whatever is being said out loud in this guild. Returns whether there was
    /// anything to drop.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>What is dropped is the sound, never the answer.</b> The reply is already in the chat and
    /// the turn that produced it has finished — this ends a recital, and nothing is undone by ending
    /// it. That is what makes cutting the bot off safe to get wrong: the worst case is somebody
    /// reading the rest instead of hearing it.
    /// </para>
    /// <para>
    /// <b>The whole of an answer goes, not the sentence in the air.</b> An answer spoken as it is
    /// written is a queue of pieces, and stopping only the one playing leaves the bot pausing and
    /// then talking over the person who cut in — which is worse than not letting them cut in at all.
    /// So the current recital is abandoned as well, and every piece still owed to it is refused.
    /// </para>
    /// <para>
    /// <b>Answered rather than requested, so the caller can tell.</b> A false return means the bot
    /// was neither talking nor part-way through a recital, which is a different thing from having
    /// been stopped, and only the session knows which.
    /// </para>
    /// </remarks>
    bool StopSpeaking(ulong guildId);
}

/// <summary>
/// One answer being spoken in pieces, held for as long as there are pieces still to come.
/// </summary>
/// <remarks>
/// <para>
/// <b>It exists so that cutting the bot off drops the whole answer.</b> A piece is spoken through the
/// recital it belongs to, so a stop that lands between two of them still refuses the rest — where a
/// per-piece call would find nothing playing, report nothing stopped, and then carry on talking.
/// </para>
/// <para>
/// <b>Disposing closes it and speaks nothing.</b> A recital that has said everything it had is over,
/// and leaving it open would have the next interruption report that it stopped something.
/// </para>
/// </remarks>
public interface IVoiceRecital : IDisposable
{
    /// <summary>Whether this is still the answer being spoken, or has been cut off.</summary>
    bool Current { get; }

    /// <summary>
    /// Says the next piece — 48 kHz stereo signed 16-bit — after everything queued before it.
    /// </summary>
    /// <remarks>
    /// Pieces play in the order they were handed over: each waits for the one before it to finish, so
    /// a caller that hands them over in order hears them in order. A piece handed to a recital that
    /// has been cut off is refused rather than played, and that is checked again after the wait — the
    /// interruption that matters most is the one that lands while a piece is queued behind another.
    /// </remarks>
    Task<VoiceResult> SayAsync(byte[] pcm, CancellationToken ct = default);
}

/// <summary>
/// A live voice connection, as a surface can report it.
/// </summary>
/// <param name="GuildId">The Discord server.</param>
/// <param name="ChannelId">The channel being listened to.</param>
/// <param name="ChannelName">That channel's name, for a message somebody reads.</param>
/// <param name="JoinedAt">When the bot joined.</param>
/// <param name="Speakers">How many people it currently has audio streams for.</param>
/// <param name="Captures">How many commands it has captured since joining.</param>
/// <param name="Frames">
/// How many audio frames have arrived. Zero, with people in the channel and time gone by, is the one
/// failure this surface cannot otherwise show: connected and receiving nothing looks identical to
/// hearing somebody and not understanding them.
/// </param>
/// <param name="Others">How many people other than the bot are in the channel.</param>
/// <param name="For">How long it has been in there.</param>
public sealed record VoiceSession(
    ulong GuildId,
    ulong ChannelId,
    string ChannelName,
    DateTimeOffset JoinedAt,
    int Speakers,
    long Captures,
    long Frames = 0,
    int Others = 0,
    TimeSpan For = default)
{
    /// <summary>
    /// Whether the bot is connected and has been sent nothing at all.
    /// </summary>
    /// <remarks>
    /// Only claimed once there has been long enough for silence to be surprising and somebody there
    /// to break it — a channel nobody is in, or one joined a second ago, is quiet for reasons that
    /// are not a fault. The causes are all outside this process: the bot server-deafened in the
    /// guild, a person's microphone muted or on push-to-talk, or a voice server that gave out a
    /// session and then routed no media.
    /// </remarks>
    public bool HearsNothing => Frames == 0 && Others > 0 && For > TimeSpan.FromSeconds(15);
}

/// <summary>
/// What the session hands audio to: windows to look through, commands to act on.
/// </summary>
/// <remarks>
/// <para>
/// The seam between capturing speech and understanding it. The session knows how audio is cut into
/// windows and commands and nothing about recognition, which is what lets the recogniser be replaced,
/// run elsewhere, or be absent entirely without the voice connection knowing.
/// </para>
/// <para>
/// Nothing here may throw. Everything is called off the loops draining live audio streams, but a
/// session reads one window at a time for the whole channel, so a slow answer is a slow channel.
/// </para>
/// </remarks>
public interface IVoiceUtteranceSink
{
    /// <summary>
    /// Reads a window of somebody talking for the trigger, and does what being addressed does at the
    /// moment it is heard — the tone, and stopping the bot mid-answer.
    /// </summary>
    ValueTask<VoiceScanResult> OnScanAsync(VoiceUtterance window, CancellationToken ct = default);

    /// <summary>
    /// Whether the bot is waiting on this speaker, so that the next thing they say is for it without
    /// the trigger. Asked for every voiced frame of a speaker not already being captured, so it reads
    /// state and nothing else.
    /// </summary>
    bool IsAttending(ulong speakerId, ulong channelId, DateTimeOffset now);

    /// <summary>
    /// Whether a command still being said is already a whole request, so it can be acted on without
    /// waiting for its speaker to go quiet. False at once when nothing could make it so.
    /// </summary>
    ValueTask<bool> IsCompleteAsync(VoiceUtterance soFar, CancellationToken ct = default);

    /// <summary>Takes one finished command.</summary>
    ValueTask OnUtteranceAsync(VoiceUtterance utterance, CancellationToken ct = default);
}
