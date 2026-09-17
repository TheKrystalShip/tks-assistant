namespace TheKrystalShip.Discord.Voice;

/// <summary>
/// One stretch of one person talking, as 16 kHz mono signed 16-bit PCM: a window looked through for
/// the trigger, or a command captured after it.
/// </summary>
/// <remarks>
/// <para>
/// The speaker is a Discord account id because that is what the voice connection hands over —
/// received audio arrives on a stream keyed by user, so who said something is measured rather than
/// inferred. It is <em>not</em> authority: what that account may ask this host to do is the KGSM
/// account it is connected to, resolved the same way every other surface resolves it.
/// </para>
/// <para>
/// <see cref="Duration"/> is derived from how many bytes there are, never from the clock. Frames
/// arrive only while somebody is transmitting, so wall-clock time between the first and last frame
/// counts the pauses too and would describe a two-second sentence spoken across a ten-second stretch
/// as ten seconds of audio.
/// </para>
/// </remarks>
/// <param name="SpeakerId">The Discord account the audio came from.</param>
/// <param name="SpeakerName">That account's display name, for logs and transcripts.</param>
/// <param name="GuildId">The Discord server it was said in.</param>
/// <param name="ChannelId">The voice channel it was said in.</param>
/// <param name="Audio">16 kHz mono signed 16-bit little-endian PCM.</param>
/// <param name="Duration">How much audio <paramref name="Audio"/> holds.</param>
/// <param name="StartedAt">When the audio began, so that <c>StartedAt + Duration</c> is when it ended.</param>
/// <param name="Truncated">
/// Whether a command was cut at the ceiling while the speaker was still talking, rather than ended by
/// them going quiet. What follows is the rest of the same request, so a request read off a truncated
/// capture is a request missing its end — measured turning "stop minecraft" into "stop".
/// </param>
/// <param name="Partial">
/// Whether this is a copy of a command still being said, read to find out whether it is already
/// complete. <b>A partial capture decides nothing on its own</b>: it is acted on only when the host
/// calls the request complete and a second reading agrees.
/// </param>
/// <param name="Triggered">
/// Whether a scan found the trigger and this capture began because of it. The listening tone has
/// already played and the bot has already stopped talking, so the capture is addressed to the bot
/// even when its own reading spells the trigger some other way.
/// </param>
public sealed record VoiceUtterance(
    ulong SpeakerId,
    string SpeakerName,
    ulong GuildId,
    ulong ChannelId,
    byte[] Audio,
    TimeSpan Duration,
    DateTimeOffset StartedAt,
    bool Truncated = false,
    bool Partial = false,
    bool Triggered = false);

/// <summary>
/// The durations that decide what is looked through for the trigger and where a command ends.
/// </summary>
/// <param name="ScanWindow">How much of a speaker's most recent audio each scan reads.</param>
/// <param name="ScanStride">How much new audio a speaker has to say before they are scanned again.</param>
/// <param name="CommandQuiet">How long a speaker has to stop sounding before their command is finished.</param>
/// <param name="MaxCommand">The longest a command may run before it is cut and taken as it stands.</param>
public sealed record ListeningLimits(
    TimeSpan ScanWindow,
    TimeSpan ScanStride,
    TimeSpan CommandQuiet,
    TimeSpan MaxCommand);
