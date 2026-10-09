namespace TheKrystalShip.Agent.Contracts;

// The speech half of the harness contract: the formats audio travels in, the bodies of the speech routes
// and the profile's speech settings. Speech is always an enhancement, so every shape here can say "not
// available" without a failure. The compatibility rule of PluginProfile holds for these types.

/// <summary>The formats audio is requested in (<see cref="TurnRequest.SpeechFormat"/>, <see cref="SpeechSayRequest.Format"/>).</summary>
public static class SpeechFormats
{
    /// <summary>24 kHz mono 16-bit samples behind a RIFF header: what a browser decodes as it is.</summary>
    public const string Wav = "wav";

    /// <summary>24 kHz mono signed 16-bit little-endian samples with no header: what a voice channel plays.</summary>
    public const string Pcm = "pcm";

    /// <summary>Whether <paramref name="format"/> is one of the formats.</summary>
    public static bool IsKnown(string? format) =>
        string.Equals(format, Wav, StringComparison.Ordinal) || string.Equals(format, Pcm, StringComparison.Ordinal);
}

/// <summary>The media types speech audio is labelled with.</summary>
public static class SpeechMimeTypes
{
    public const string Wav = "audio/wav";

    public const string Pcm = "audio/pcm;rate=24000;channels=1";

    /// <summary>The media type of audio in <paramref name="format"/>.</summary>
    public static string Of(string? format) =>
        string.Equals(format, SpeechFormats.Pcm, StringComparison.Ordinal) ? Pcm : Wav;
}

/// <summary>The outcomes of a scan (<see cref="SpeechScanResult.Outcome"/>).</summary>
public static class SpeechOutcomes
{
    /// <summary>The window was scanned; the text and tokens are what it held.</summary>
    public const string Ok = "ok";

    /// <summary>The recogniser was reading something else; offer the window again a moment later.</summary>
    public const string Busy = "busy";

    /// <summary>There is no daemon, model or scan lane to ask.</summary>
    public const string Unavailable = "unavailable";
}

/// <summary>The bounds the speech routes hold audio to.</summary>
public static class SpeechLimits
{
    /// <summary>Bytes in a second of 16 kHz mono 16-bit audio, the format recordings and windows arrive in.</summary>
    public const int BytesPerSecond = 16_000 * 2;

    /// <summary>The longest recording a transcription takes, in seconds.</summary>
    public const int MaxTranscribeSeconds = 3 * 60;

    /// <summary>The longest recording a transcription takes, in bytes.</summary>
    public const int MaxTranscribeBytes = MaxTranscribeSeconds * BytesPerSecond;

    /// <summary>The longest window a scan takes, in seconds. A scan reads a few seconds of a voice channel.</summary>
    public const int MaxScanSeconds = 10;

    /// <summary>The longest window a scan takes, in bytes.</summary>
    public const int MaxScanBytes = MaxScanSeconds * BytesPerSecond;

    /// <summary>The most characters one line to say may hold.</summary>
    public const int MaxSayCharacters = 4000;

    /// <summary>The most characters the vocabulary header may carry.</summary>
    public const int MaxVocabularyHeaderCharacters = 16 * 1024;
}

/// <summary>
/// The live vocabulary of a transcription as it travels in <see cref="HarnessRoutes.SpeechVocabularyHeader"/>:
/// the base64url, with no padding, of a UTF-8 JSON array of strings.
/// </summary>
public static class SpeechVocabularyHeader
{
    /// <summary>
    /// The header value for <paramref name="terms"/>, or null when there is nothing to carry. Blank terms are
    /// left out, and terms are dropped from the end until the value fits the bound a harness reads.
    /// </summary>
    public static string? Encode(IEnumerable<string> terms)
    {
        var kept = terms.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        while (kept.Count > 0)
        {
            var value = System.Buffers.Text.Base64Url.EncodeToString(
                System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(kept.ToArray(), AgentContractsJsonContext.Default.StringArray));
            if (value.Length <= SpeechLimits.MaxVocabularyHeaderCharacters)
                return value;
            kept.RemoveAt(kept.Count - 1);
        }

        return null;
    }

    /// <summary>
    /// Reads a header value. An absent value carries no terms and is read; a value that is not the base64url
    /// of a JSON array of strings, or is longer than <see cref="SpeechLimits.MaxVocabularyHeaderCharacters"/>, is not.
    /// </summary>
    public static bool TryDecode(string? header, out IReadOnlyList<string> terms)
    {
        terms = [];
        if (string.IsNullOrWhiteSpace(header))
            return true;
        if (header.Length > SpeechLimits.MaxVocabularyHeaderCharacters)
            return false;

        try
        {
            var bytes = System.Buffers.Text.Base64Url.DecodeFromChars(header.TrimEnd('='));
            var read = System.Text.Json.JsonSerializer.Deserialize(bytes, AgentContractsJsonContext.Default.StringArray);
            terms = [.. (read ?? []).Where(t => !string.IsNullOrWhiteSpace(t))];
            return true;
        }
        catch (Exception ex) when (ex is FormatException or System.Text.Json.JsonException or ArgumentException)
        {
            return false;
        }
    }
}

/// <summary>What a plugin's profile says about its speech.</summary>
public sealed record ProfileSpeech
{
    /// <summary>
    /// The Kokoro voice the plugin's replies and lines are spoken in; absent speaks in the daemon's own
    /// voice. A name the daemon does not list is refused at registration while the list is readable.
    /// </summary>
    public string? Voice { get; set; }

    /// <summary>
    /// Terms the plugin's people say that a recogniser would otherwise spell as ordinary words: product
    /// names, a trigger phrase. A transcription adds the live ones.
    /// </summary>
    public IReadOnlyList<string> Vocabulary { get; set; } = [];
}

/// <summary>The answer to <c>GET /speech</c>: what can be done now, measured without loading anything.</summary>
public sealed record SpeechCapabilities
{
    /// <summary>Whether a recording can be transcribed.</summary>
    public bool Hear { get; set; }

    /// <summary>Whether a line can be spoken.</summary>
    public bool Speak { get; set; }

    /// <summary>Whether a window can be scanned for a trigger word.</summary>
    public bool Scan { get; set; }

    /// <summary>Whether the models are in memory now; absent when the daemon was not read.</summary>
    public bool? Loaded { get; set; }

    /// <summary>The voice replies are spoken in when a profile names none; absent when the daemon was not read.</summary>
    public string? Voice { get; set; }
}

/// <summary>The answer to <c>POST /speech/transcribe</c>.</summary>
public sealed record SpeechTranscript
{
    /// <summary>
    /// The words heard. Empty is a pass that ran and heard nothing recognisable, which a quiet room
    /// is; a pass that did not happen is a refusal, never an empty transcript.
    /// </summary>
    public string Text { get; set; } = "";
}

/// <summary>One token of a scan and where in the audio it was placed.</summary>
public sealed record SpeechScanToken
{
    /// <summary>The token as the recogniser wrote it, leading space included.</summary>
    public string Text { get; set; } = "";

    /// <summary>Milliseconds from the start of the scanned audio.</summary>
    public int StartMs { get; set; }

    /// <summary>Milliseconds from the start of the scanned audio.</summary>
    public int EndMs { get; set; }
}

/// <summary>The answer to <c>POST /speech/scan</c>.</summary>
public sealed record SpeechScanResult
{
    /// <summary>One of <see cref="SpeechOutcomes"/>.</summary>
    public string Outcome { get; set; } = SpeechOutcomes.Unavailable;

    /// <summary>The tokens joined; empty unless the outcome is <see cref="SpeechOutcomes.Ok"/>.</summary>
    public string Text { get; set; } = "";

    /// <summary>The tokens the text is made of, with their times.</summary>
    public IReadOnlyList<SpeechScanToken> Tokens { get; set; } = [];

    /// <summary>
    /// The time from which the audio holds the words starting at <paramref name="charIndex"/> in
    /// <see cref="Text"/>: the end of the last token before them, or the start of the audio when they
    /// are the first thing said. A token's own start is not a reliable place to cut, because a
    /// recogniser places the first word of a window at the window's start.
    /// </summary>
    public int StartOf(int charIndex)
    {
        var at = 0;
        var start = 0;
        foreach (var token in Tokens)
        {
            at += token.Text.Length;
            if (at > charIndex)
                break;
            start = Math.Max(start, token.EndMs);
        }

        return start;
    }
}

/// <summary>The body of <c>POST /speech/say</c>.</summary>
public sealed record SpeechSayRequest
{
    /// <summary>What to say. Plain text: markup is read out as the characters it is.</summary>
    public string Text { get; set; } = "";

    /// <summary>One of <see cref="SpeechFormats"/>.</summary>
    public string Format { get; set; } = SpeechFormats.Wav;
}

/// <summary>
/// The speech block of <c>GET /status</c>: the daemon as the harness last read it. Every measured field
/// is absent until a read has happened, and <see cref="ReadAt"/> says when that was.
/// </summary>
public sealed record StatusSpeech
{
    /// <summary>Whether the harness is configured to use speech at all.</summary>
    public bool Enabled { get; set; }

    /// <summary>Whether the daemon's socket exists now.</summary>
    public bool Provisioned { get; set; }

    /// <summary>When the daemon was last read; absent until it has been.</summary>
    public DateTimeOffset? ReadAt { get; set; }

    /// <summary>Whether the models were in memory at <see cref="ReadAt"/>.</summary>
    public bool? Loaded { get; set; }

    /// <summary>When the models were loaded; absent while they are not.</summary>
    public DateTimeOffset? LoadedAt { get; set; }

    /// <summary>When the models are unloaded if nothing else is asked; absent when the daemon stays loaded.</summary>
    public DateTimeOffset? UnloadsAt { get; set; }

    /// <summary>The voice the daemon was speaking in at <see cref="ReadAt"/>.</summary>
    public string? Voice { get; set; }

    /// <summary>Whether recordings can be transcribed, as read.</summary>
    public bool? Hearing { get; set; }

    /// <summary>Whether windows can be scanned, as read.</summary>
    public bool? Scanning { get; set; }

    /// <summary>Whether lines can be spoken, as read.</summary>
    public bool? Speaking { get; set; }
}
