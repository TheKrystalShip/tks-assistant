using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace TheKrystalShip.Agent.Prompts;

/// <summary>
/// The directory an assistant's prompt text lives in, read again every time it is asked.
/// </summary>
/// <remarks>
/// <para>
/// A prompt is tuned by editing a file and asking again, so every read hits the filesystem. The files
/// are small and a turn is human-paced, and a <see cref="FileSystemWatcher"/> double-fires and trips
/// over the rename an editor saves through.
/// </para>
/// <para>
/// <b>A variant is a subdirectory that answers first.</b> One assistant can serve several surfaces
/// that each word a line differently; a surface's own file wins where it has one and the file at the
/// root answers for everything it does not override, so a surface restates only what differs for it.
/// </para>
/// <para>
/// <b>Blank counts as absent.</b> A file caught mid-save reads empty, and treating that as the text
/// would blank the prompt for a turn. A blank variant file falls through to the root for the same
/// reason.
/// </para>
/// </remarks>
public sealed class PromptDirectory
{
    /// <summary>The longest variant name accepted.</summary>
    public const int MaxVariantLength = 32;

    private readonly ILogger _logger;

    /// <param name="root">The directory, or null when none is configured — every read is then absent.</param>
    /// <param name="logger">Where an unreadable file is reported.</param>
    public PromptDirectory(string? root, ILogger? logger = null)
    {
        Root = string.IsNullOrWhiteSpace(root) ? null : root;
        _logger = logger ?? NullLogger.Instance;
    }

    /// <summary>The directory read from, or null when none is configured.</summary>
    public string? Root { get; }

    /// <summary>
    /// The trimmed text of <paramref name="fileName"/>: the variant's own file when it has a non-blank
    /// one, otherwise the root's. Null when there is no directory, no such file, or only a blank or
    /// unreadable one, so the caller decides what absent means.
    /// </summary>
    public string? ReadText(string fileName, string? variant = null)
    {
        if (Root is null)
            return null;

        foreach (var path in CandidatePaths(fileName, variant))
        {
            try
            {
                if (!File.Exists(path))
                    continue;

                var text = File.ReadAllText(path).Trim();
                if (text.Length > 0)
                    return text;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not read prompt text {File}", path);
            }
        }

        return null;
    }

    /// <summary>
    /// The text of <paramref name="fileName"/>, or <see cref="AssistantTextUnavailableException"/> naming
    /// where it was looked for. For text an assistant cannot run without.
    /// </summary>
    public string Require(string fileName, string? variant = null)
    {
        if (Root is null)
            throw new AssistantTextUnavailableException(
                "No prompt directory is configured. The assistant's prompts and tool definitions live on "
                + "disk; point it at the directory they were installed into.");

        return ReadText(fileName, variant)
               ?? throw new AssistantTextUnavailableException(
                   $"{Path.Combine(Root, fileName)} is missing or blank. It is part of the assistant's "
                   + "instructions; reinstall it from the deploy.");
    }

    /// <summary>
    /// <paramref name="raw"/> when it is a usable variant name — lowercase ASCII letters, digits and
    /// hyphens, not starting with a hyphen — and null for anything else.
    /// </summary>
    /// <remarks>
    /// A variant usually arrives from a caller and becomes a path segment, so this rejects rather than
    /// repairs. A sanitiser that strips illegal characters turns <c>kgsm/bot</c> into a lookup against
    /// <c>kgsmbot</c>, a silent misread; refusing falls through to the root, which is what a surface
    /// with no text of its own reads anyway. No accepted name can hold a dot or a separator, so a
    /// traversal cannot be assembled from parts that each pass.
    /// </remarks>
    public static string? ValidVariant(string? raw)
    {
        if (string.IsNullOrEmpty(raw) || raw.Length > MaxVariantLength)
            return null;

        for (var i = 0; i < raw.Length; i++)
        {
            var c = raw[i];
            var ok = char.IsAsciiDigit(c) || c is >= 'a' and <= 'z' || (c == '-' && i > 0);
            if (!ok)
                return null;
        }

        return raw;
    }

    private IEnumerable<string> CandidatePaths(string fileName, string? variant)
    {
        if (ValidVariant(variant) is { } valid)
            yield return Path.Combine(Root!, valid, fileName);

        yield return Path.Combine(Root!, fileName);
    }
}
