using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TheKrystalShip.Agent.Contracts;

// A hands-free voice session: one open session per person and agent, on one conversation. The client owns the microphone,
// voice activity, the end of a turn and playback; the harness decides what each utterance means (a quick command, an answer
// to an ask, a new turn, a steer, a cancel, a close) and says what it did. docs/harness-protocol.md is the prose. These types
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
    /// <summary>No words: a quiet room, or what the recogniser writes for one.</summary>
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

    /// <summary>An ask waits and the utterance was neither a yes nor a no.</summary>
    public const string Unclear = "unclear";

    /// <summary>The conversation's last turn ended with a question, and the utterance answered it.</summary>
    public const string Question = "question";

    /// <summary>A turn runs, and the utterance went into it.</summary>
    public const string Steer = "steer";

    /// <summary>The utterance opened a turn.</summary>
    public const string Turn = "turn";

    /// <summary>
    /// What was heard so far is not a finished turn: nothing opened, and the harness holds the audio for the segment that
    /// continues it. <see cref="VoiceOutcome.Heard"/> is the words so far.
    /// </summary>
    public const string Pending = "pending";

    /// <summary>A settle made the provisional turn of the utterance it names final; what waited on it ran.</summary>
    public const string Settled = "settled";
}

/// <summary>Who decides where a turn ends, in <see cref="VoiceOpen.Endpointing"/>.</summary>
public static class VoiceEndpointing
{
    /// <summary>The harness judges: the client sends segments and settles, and never says whether a turn is over.</summary>
    public const string Harness = "harness";

    /// <summary>Whether <paramref name="endpointing"/> is one of the choices.</summary>
    public static bool IsKnown(string? endpointing) => endpointing is Harness;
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

    /// <summary>The client stopped calling: a host session no call reached for the keep-alive window.</summary>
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

/// <summary>The body of <c>PUT /people/{subject}/voice</c>: the session to open or move.</summary>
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

    /// <summary>Whether a turn the session starts is answered with a short line to say while it works; absent: no.</summary>
    public bool? Acknowledge { get; set; }

    /// <summary>
    /// Set by the front from the person's tokens, as for a typed turn (<see cref="TurnRequest.MayDraw"/>), and applied to every turn
    /// the session opens; whatever a browser sent is overwritten. Absent: no.
    /// </summary>
    public bool? MayDraw { get; set; }

    /// <summary>Set by the front like <see cref="MayDraw"/> (<see cref="TurnRequest.MayManageKnowledge"/>). Absent: no.</summary>
    public bool? MayManageKnowledge { get; set; }

    /// <summary>The person's name, set by the front like <see cref="TurnPerson.DisplayName"/>; absent: the conversation's last, else the subject.</summary>
    public string? DisplayName { get; set; }

    /// <summary>
    /// One of <see cref="VoiceEndpointing"/>: the client sends segments and settles, and the harness judges where a turn ends.
    /// Absent: the client cuts whole utterances. The session answers <see cref="VoiceSession.Endpointing"/> when the harness
    /// does judge.
    /// </summary>
    public string? Endpointing { get; set; }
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

/// <summary>An open session, as <c>PUT</c> and <c>GET /people/{subject}/voice</c> answer it and <c>voice.opened</c> carries it.</summary>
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

    public bool Acknowledge { get; set; }

    /// <summary>What the person may say beside requests: the harness's common set, then the agent's, so a surface can show them.</summary>
    public IReadOnlyList<VoiceCommand> Commands { get; set; } = [];

    /// <summary>
    /// Present only when the harness judges where a turn ends: the client asked (<see cref="VoiceOpen.Endpointing"/>) and the speech
    /// daemon gives a verdict. Absent, every utterance the client sends is a whole one.
    /// </summary>
    public VoiceEndpointingSettings? Endpointing { get; set; }
}

/// <summary>
/// The body of <c>POST /people/{subject}/voice/utterances</c> when the utterance is text: from an on-device recogniser, or a
/// client that already holds a transcript. The same route takes the recording itself as <c>audio/L16; rate=16000</c>, with the
/// utterance it carries on in <see cref="HarnessRoutes.VoiceContinuesHeader"/>. Typed text is always a complete utterance.
/// </summary>
public sealed record VoiceUtterance
{
    /// <summary>
    /// What was said. Absent with <see cref="Continues"/> set is a settle; absent otherwise is <c>400 bad-request</c>; empty is an
    /// utterance that became <see cref="VoiceBecame.Empty"/>.
    /// </summary>
    public string? Text { get; set; }

    /// <summary>The language the person spoke, when the client knows it; the harness reads every language it has phrases for.</summary>
    public string? Language { get; set; }

    /// <summary>
    /// The <see cref="VoiceOutcome.UtteranceId"/> this utterance carries on, the newest the client holds of the utterance still
    /// open. One that names no utterance of the session is <c>400 bad-request</c>. With no text it is a settle: the client has
    /// been quiet for <see cref="VoiceEndpointingSettings.FallbackMs"/>, and what the harness holds of the utterance is final.
    /// </summary>
    public string? Continues { get; set; }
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

/// <summary>What an utterance became: the answer of <c>POST /people/{subject}/voice/utterances</c>.</summary>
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

    /// <summary>A short line for the client to say: an acknowledgement, a re-ask, a close's confirmation; absent otherwise.</summary>
    public string? Say { get; set; }

    /// <summary>
    /// Whether the utterance is still open: a settle, or a segment that continues it, is expected. True for <see cref="VoiceBecame.Pending"/>,
    /// for a turn opened on the verdict, and for a segment that went into a provisional turn; false for everything final, a settle's
    /// answer included. Omitted when false.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Provisional { get; set; }
}

/// <summary><c>voice.opened</c> — on a person's event stream: a session opened, or moved here.</summary>
public sealed record VoiceOpenedEvent : HarnessFrame
{
    public override string Type => FrameTypes.VoiceOpened;

    public VoiceSession Session { get; set; } = new();
}

/// <summary><c>voice.closed</c> — on a person's event stream: a session ended.</summary>
public sealed record VoiceClosedEvent : HarnessFrame
{
    public override string Type => FrameTypes.VoiceClosed;

    public string SessionId { get; set; } = "";

    public string ConversationId { get; set; } = "";

    /// <summary>One of <see cref="VoiceCloseReasons"/>.</summary>
    public string Reason { get; set; } = "";
}

/// <summary>
/// <c>voice.heard</c> — on a person's event stream: an utterance was heard and what it became, so every open surface shows
/// the exchange. The outcome carries no <see cref="VoiceOutcome.Say"/>, which is for the client that sent the utterance.
/// </summary>
public sealed record VoiceHeardEvent : HarnessFrame
{
    public override string Type => FrameTypes.VoiceHeard;

    public string SessionId { get; set; } = "";

    public string ConversationId { get; set; } = "";

    public VoiceOutcome Outcome { get; set; } = new();
}
