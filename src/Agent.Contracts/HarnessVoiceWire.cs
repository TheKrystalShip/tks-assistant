using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TheKrystalShip.Agent.Contracts;

// A hands-free voice session: one open session per person and agent, on one conversation. The client owns the microphone,
// voice activity and playback; the harness decides where a spoken turn ends and what each utterance means (a quick command, an
// answer to an ask, a new turn, a steer, a cancel, a close) and says what it did. docs/harness-protocol.md is the prose. These types
// follow the compatibility rule of PluginProfile.

/// <summary>How a session came to be opened, in <see cref="VoiceOpen.Opener"/>.</summary>
public static class VoiceOpeners
{
    /// <summary>The person pressed the button.</summary>
    public const string Button = "button";

    /// <summary>The trigger phrase was found while the chat listened; the request it captured is the session's first utterance.</summary>
    public const string Trigger = "trigger";

    /// <summary>Whether <paramref name="opener"/> is one of the openers.</summary>
    public static bool IsKnown(string? opener) => opener is Button or Trigger;
}

/// <summary>What an utterance became, in <see cref="VoiceOutcome.Became"/>, in the order the harness decides it.</summary>
public static class VoiceBecame
{
    /// <summary>
    /// No words: a quiet room, or what the recogniser writes for one; or speech heard with no words
    /// (<see cref="VoiceUtterance.Unheard"/>) where no answer is awaited.
    /// </summary>
    public const string Empty = "empty";

    /// <summary>A close phrase was the whole utterance; the session ended.</summary>
    public const string Close = "close";

    /// <summary><c>stop</c>: the conversation's running turn was cancelled.</summary>
    public const string Stop = "stop";

    /// <summary><c>repeat that</c>: the client reads the last answer again.</summary>
    public const string Repeat = "repeat";

    /// <summary><c>cancel</c>: the newest message the inbox held was withdrawn.</summary>
    public const string Cancel = "cancel";

    /// <summary>One of the agent's commands; the page carries it out.</summary>
    public const string Command = "command";

    /// <summary>A clear yes or no answered the ask that waited.</summary>
    public const string Answer = "answer";

    /// <summary>
    /// An answer is awaited and was not given: an ask waits and the utterance was neither a yes nor a no, or was
    /// <see cref="VoiceUtterance.Unheard"/>; or the conversation's last turn ended with a question and the utterance was unheard.
    /// <see cref="VoiceOutcome.Say"/> asks again, at most twice for each ask or question.
    /// </summary>
    public const string Unclear = "unclear";

    /// <summary>The conversation's last turn ended with a question, and the utterance answered it.</summary>
    public const string Question = "question";

    /// <summary>A turn runs, and the utterance went into it.</summary>
    public const string Steer = "steer";

    /// <summary>The utterance opened a turn.</summary>
    public const string Turn = "turn";

    /// <summary>
    /// What was heard so far is not a finished turn: nothing opened, and the harness holds it for the segment that continues
    /// it. <see cref="VoiceOutcome.Heard"/> is the words so far.
    /// </summary>
    public const string Pending = "pending";

    /// <summary>A settle made the provisional turn of the utterance it names final; what waited on it ran.</summary>
    public const string Settled = "settled";

    /// <summary>
    /// <c>mute</c>: the client goes on listening for <c>unmute</c> alone, and sends what it hears with
    /// <see cref="VoiceUtterance.Muted"/>. The harness changes nothing: whether a session is muted is the client's to know.
    /// </summary>
    public const string Mute = "mute";

    /// <summary><c>unmute</c>: the client is muted no longer. In a session that was not muted it changes nothing.</summary>
    public const string Unmute = "unmute";

    /// <summary>The person wants no voice, and what is written goes on (<see cref="VoiceOpen.Words"/>). The client's to act on.</summary>
    public const string Quiet = "quiet";

    /// <summary>They want the voice back. The client's to act on.</summary>
    public const string Speak = "speak";

    /// <summary>
    /// Something else than <c>unmute</c> was said while the client was muted. It was read and thrown away:
    /// <see cref="VoiceOutcome.Heard"/> is empty and no other surface is told.
    /// </summary>
    public const string Muted = "muted";
}

/// <summary>
/// How the harness judges where a turn ends, in <see cref="VoiceOpen.Endpointing"/>. The harness applies every rule in both; they
/// differ only in who measures the end-of-turn verdict. The client sends segments and settles, and never says whether a turn is over.
/// </summary>
public static class VoiceEndpointing
{
    /// <summary>The harness judges on its speech daemon's verdict, on the audio of the recordings it holds.</summary>
    public const string Harness = "harness";

    /// <summary>
    /// The harness judges on the client's verdict: the client hears with its own recogniser, runs the end-of-turn model on its own
    /// audio, and sends each segment as text with <see cref="VoiceUtterance.EndOfTurn"/> and <see cref="VoiceUtterance.AudioMs"/>.
    /// </summary>
    public const string ClientVerdict = "client-verdict";

    /// <summary>Whether <paramref name="endpointing"/> is one of the choices.</summary>
    public static bool IsKnown(string? endpointing) => endpointing is Harness or ClientVerdict;
}

/// <summary>Why a session ended, in <see cref="VoiceClosedEvent.Reason"/>.</summary>
public static class VoiceCloseReasons
{
    /// <summary>The person closed it: the button.</summary>
    public const string Button = "button";

    /// <summary>The person said a close phrase.</summary>
    public const string Spoken = "spoken";

    /// <summary>The person opened a session on another conversation or surface.</summary>
    public const string Moved = "moved";

    /// <summary>The page that held it has been gone for longer than one takes to come back.</summary>
    public const string Gone = "gone";
}

/// <summary>
/// One thing the person may say beside a request: the harness's own quick commands, and an agent's, declared in its
/// definition as <c>voiceCommands</c> (<c>com.thekrystalship/agent</c>). A phrase is a pattern of words with typed slots,
/// <c>{minutes:number}</c> or <c>{what:text}</c>; it matches only as the whole utterance.
/// </summary>
public sealed record VoiceCommand
{
    /// <summary>What the command is called; what a match returns as <see cref="VoiceCommandCall.Name"/>.</summary>
    public string Name { get; set; } = "";

    /// <summary>The phrases that say it.</summary>
    public IReadOnlyList<string> Phrases { get; set; } = [];
}

/// <summary>The kinds of slot a phrase holds.</summary>
public static class VoiceSlotKinds
{
    /// <summary>A number, as digits or as words.</summary>
    public const string Number = "number";

    /// <summary>One or more words.</summary>
    public const string Text = "text";
}

/// <summary>The parameters of <see cref="AcpExtensions.VoiceOpen"/>: the session to open or move.</summary>
public sealed record VoiceOpen
{
    /// <summary>The conversation the session talks in.</summary>
    public string ConversationId { get; set; } = "";

    /// <summary>One of <see cref="VoiceOpeners"/>.</summary>
    public string Opener { get; set; } = "";

    /// <summary>Whether the turns the session starts are read aloud (<see cref="TurnRequest.Speak"/>); absent: no.</summary>
    public bool? Speak { get; set; }

    /// <summary>The format spoken audio is sent in, one of <see cref="SpeechFormats"/>; absent: <c>wav</c>.</summary>
    public string? SpeechFormat { get; set; }

    /// <summary>
    /// One of <see cref="VoiceEndpointing"/>: the client sends segments and settles, and the harness judges where a turn ends, on
    /// its speech daemon's verdict or on the client's. Absent: the client cuts whole utterances. The session answers
    /// <see cref="VoiceSession.Endpointing"/> when the harness does judge.
    /// </summary>
    public string? Endpointing { get; set; }

    /// <summary>
    /// What the person says for a common command, by the command's name, in place of the harness's own phrases for it. <see cref="VoiceBecame.Quiet"/> and
    /// <see cref="VoiceBecame.Speak"/> are commands of a session that names phrases for them, and of no other: they are the client's to carry out, which has the voice.
    /// A phrase that cannot be matched is passed over, and a name the harness does not know is.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>>? Words { get; set; }
}

/// <summary>
/// The timings a client that sends segments follows, in <see cref="VoiceSession.Endpointing"/>. They are the harness's settings,
/// handed to the client with the session.
/// </summary>
public sealed record VoiceEndpointingSettings
{
    /// <summary>How long the voice must stop for the client to cut a segment and send it, in milliseconds.</summary>
    public int StopMs { get; set; }

    /// <summary>
    /// How long the person stays quiet after a segment the harness held (<see cref="VoiceBecame.Pending"/>) or a provisional turn
    /// before the client sends a settle, in milliseconds.
    /// </summary>
    public int FallbackMs { get; set; }
}

/// <summary>An open session, as its opening answers it, a client that begins to follow the person reads it and <c>voice.opened</c> carries it.</summary>
public sealed record VoiceSession
{
    public string SessionId { get; set; } = "";

    public string ConversationId { get; set; } = "";

    /// <summary>One of <see cref="VoiceOpeners"/>.</summary>
    public string Opener { get; set; } = "";

    public DateTimeOffset OpenedAt { get; set; }

    public bool Speak { get; set; }

    /// <summary>One of <see cref="SpeechFormats"/>.</summary>
    public string SpeechFormat { get; set; } = SpeechFormats.Wav;

    /// <summary>What the person may say beside requests: the harness's common set, then the agent's, so a surface can show them.</summary>
    public IReadOnlyList<VoiceCommand> Commands { get; set; } = [];

    /// <summary>
    /// Present only when the harness judges where a turn ends: the client asked (<see cref="VoiceOpen.Endpointing"/>), and either
    /// the speech daemon gives a verdict (<c>harness</c>) or the client gives it
    /// (<c>client-verdict</c>). Absent, every utterance the client sends is a whole one.
    /// </summary>
    public VoiceEndpointingSettings? Endpointing { get; set; }
}

/// <summary>
/// The parameters of <see cref="AcpExtensions.VoiceHear"/>: something said in the session, as its recording or as text from an on-device
/// recogniser or a client that already holds a transcript. Text with no <c>endOfTurn</c> is typed, and
/// always a complete utterance; text with one is a spoken segment the client judged, in a session opened with
/// <c>client-verdict</c>; <c>unheard</c> with no text is speech the client's recogniser put into no words.
/// </summary>
public sealed record VoiceUtterance
{
    /// <summary>
    /// What was said. Absent with a recording is what the recording says; with <see cref="Continues"/> alone a settle; with
    /// <c>unheard</c> unheard speech; absent otherwise is refused; empty is an utterance that became <see cref="VoiceBecame.Empty"/>.
    /// </summary>
    public string? Text { get; set; }

    /// <summary>The recording, as the protocol's own audio content; given without <c>text</c>.</summary>
    public SpokenAudio? Audio { get; set; }

    /// <summary>Names and words the recogniser is to expect in the recording.</summary>
    public IReadOnlyList<string>? Vocabulary { get; set; }

    /// <summary>The language the person spoke, when the client knows it; the harness reads every language it has phrases for.</summary>
    public string? Language { get; set; }

    /// <summary>
    /// The <see cref="VoiceOutcome.UtteranceId"/> this utterance carries on, the newest the client holds of the utterance still
    /// open. One that names no utterance of the session is refused. With no text and no recording it is a settle: the client has
    /// been quiet for <see cref="VoiceEndpointingSettings.FallbackMs"/>, and what the harness holds of the utterance is final.
    /// </summary>
    public string? Continues { get; set; }

    /// <summary>
    /// The client's end-of-turn probability, 0 to 1, for the whole utterance's audio so far: every segment from the one that began
    /// the utterance to this one, joined by the client, since the harness holds no audio of a text utterance. <c>text</c> is
    /// this segment's words alone; the harness joins them to what it holds. Given only in a session opened with
    /// <c>client-verdict</c>, always with <c>audioMs</c>, and never on a settle.
    /// </summary>
    public double? EndOfTurn { get; set; }

    /// <summary>
    /// How long the audio <c>endOfTurn</c> judged is, in milliseconds: the joined audio of the utterance so far. The harness
    /// routes the utterance as complete and final once it reaches the ceiling. Given with <c>endOfTurn</c> and only with it.
    /// </summary>
    public int? AudioMs { get; set; }

    /// <summary>
    /// True when the client heard speech and its recogniser returned no words: the person said something that was not
    /// understood. Where an answer is awaited (an ask waits, or the conversation's last turn ended with a question) it becomes
    /// <see cref="VoiceBecame.Unclear"/> and the person is asked again; otherwise <see cref="VoiceBecame.Empty"/>. It is whole
    /// and final, in a session of any endpointing, and changes nothing the session holds. It carries no <c>text</c>,
    /// <c>endOfTurn</c>, <c>audioMs</c> or <c>continues</c>, or is refused. Absent: false.
    /// </summary>
    public bool? Unheard { get; set; }

    /// <summary>
    /// True when the client is muted by voice (<see cref="VoiceBecame.Mute"/>). The words are read for <c>unmute</c> before every
    /// other rule and become <see cref="VoiceBecame.Unmute"/> or <see cref="VoiceBecame.Muted"/>; nothing the session holds
    /// changes. It carries <c>text</c> or a recording, and no <c>endOfTurn</c>, <c>audioMs</c>, <c>continues</c> or <c>unheard</c>,
    /// or is refused. Absent: false.
    /// </summary>
    public bool? Muted { get; set; }
}

/// <summary>A recording of what was said: the protocol's audio content block.</summary>
public sealed record SpokenAudio
{
    /// <summary>The only kind taken: 16 kHz mono signed 16-bit PCM, little-endian.</summary>
    public const string Pcm = "audio/L16; rate=16000";

    public string Type { get; set; } = "audio";

    /// <summary>The samples, base64.</summary>
    public byte[] Data { get; set; } = [];

    /// <summary><see cref="Pcm"/>.</summary>
    public string MimeType { get; set; } = "";
}

/// <summary>
/// One argument of a command, as the slot it fills reads it: a number as a JSON number, a text as a JSON string.
/// </summary>
[JsonConverter(typeof(VoiceArgumentConverter))]
public sealed record VoiceArgument
{
    /// <summary>The number a <see cref="VoiceSlotKinds.Number"/> slot read; absent for a text.</summary>
    public double? Number { get; set; }

    /// <summary>The words a <see cref="VoiceSlotKinds.Text"/> slot read; absent for a number.</summary>
    public string? Text { get; set; }

    public static VoiceArgument OfNumber(double number) => new() { Number = number };

    public static VoiceArgument OfText(string text) => new() { Text = text };
}

/// <summary>Reads and writes a <see cref="VoiceArgument"/> as the bare JSON number or string it stands for.</summary>
public sealed class VoiceArgumentConverter : JsonConverter<VoiceArgument>
{
    public override VoiceArgument? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType switch
        {
            JsonTokenType.Number => VoiceArgument.OfNumber(reader.GetDouble()),
            JsonTokenType.String => VoiceArgument.OfText(reader.GetString() ?? ""),
            JsonTokenType.Null => null,
            _ => throw new JsonException("A voice argument is a number or a string."),
        };

    public override void Write(Utf8JsonWriter writer, VoiceArgument value, JsonSerializerOptions options)
    {
        if (value.Number is { } number)
            writer.WriteNumberValue(number);
        else
            writer.WriteStringValue(value.Text ?? string.Empty);
    }

    /// <summary>Gives the argument as text, for a line of a log or a word to say.</summary>
    public static string Show(VoiceArgument argument) =>
        argument.Number is { } n ? n.ToString(CultureInfo.InvariantCulture) : argument.Text ?? "";
}

/// <summary>A command of the agent's that an utterance matched, for the page to carry out.</summary>
public sealed record VoiceCommandCall
{
    public string Name { get; set; } = "";

    /// <summary>The slots' values by name; empty for a phrase with none.</summary>
    public IReadOnlyDictionary<string, VoiceArgument> Args { get; set; } = new Dictionary<string, VoiceArgument>();
}

/// <summary>What an utterance became: the answer of <see cref="AcpExtensions.VoiceHear"/>.</summary>
public sealed record VoiceOutcome
{
    /// <summary>Names the utterance; a later one may continue it.</summary>
    public string UtteranceId { get; set; } = "";

    /// <summary>The transcript, or the text as it was sent.</summary>
    public string Heard { get; set; } = "";

    /// <summary>One of <see cref="VoiceBecame"/>.</summary>
    public string Became { get; set; } = "";

    /// <summary>The turn opened or steered into, the one stopped, or the one <see cref="VoiceBecame.Repeat"/> names; absent when none.</summary>
    public string? TurnId { get; set; }

    /// <summary>The inbox row a steer was held as, or the message a cancel withdrew; absent otherwise.</summary>
    public string? InputId { get; set; }

    /// <summary>The ask a yes or no answered, or the one that waits; absent otherwise.</summary>
    public string? RequestId { get; set; }

    /// <summary>The command to carry out, for <see cref="VoiceBecame.Command"/>.</summary>
    public VoiceCommandCall? Command { get; set; }

    /// <summary>A short line for the client to say: a re-ask, a close's confirmation; absent otherwise.</summary>
    public string? Say { get; set; }

    /// <summary>
    /// Whether the utterance is still open: a settle, or a segment that continues it, is expected. True for <see cref="VoiceBecame.Pending"/>,
    /// for a turn opened on the verdict, and for a segment that went into a provisional turn; false for everything final, a settle's
    /// answer included. Omitted when false.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Provisional { get; set; }
}

/// <summary><c>voice.opened</c> — of a person: a session opened, or moved here.</summary>
public sealed record VoiceOpenedEvent : PersonEvent
{
    public VoiceSession Session { get; set; } = new();
}

/// <summary><c>voice.closed</c> — of a person: a session ended.</summary>
public sealed record VoiceClosedEvent : PersonEvent
{
    public string SessionId { get; set; } = "";

    public string ConversationId { get; set; } = "";

    /// <summary>One of <see cref="VoiceCloseReasons"/>.</summary>
    public string Reason { get; set; } = "";
}

/// <summary>
/// <c>voice.heard</c> — of a person: an utterance was heard and what it became, so every open surface shows
/// the exchange. The outcome carries no <see cref="VoiceOutcome.Say"/>, which is for the client that sent the utterance.
/// </summary>
public sealed record VoiceHeardEvent : PersonEvent
{
    public string SessionId { get; set; } = "";

    public string ConversationId { get; set; } = "";

    public VoiceOutcome Outcome { get; set; } = new();
}
