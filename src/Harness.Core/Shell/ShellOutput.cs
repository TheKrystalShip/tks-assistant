using System.Text;
using System.Text.RegularExpressions;

namespace TheKrystalShip.Harness.Shell;

/// <summary>What the model is shown of a command's output file: all of it, or its start and its end.</summary>
internal static partial class ShellOutput
{
    /// <summary>
    /// The output in <paramref name="path"/> as text, terminal codes left out and the values of <paramref name="secrets"/> marked,
    /// which a code within one had kept from being found as it was written. Longer than <paramref name="limit"/> characters,
    /// its first lines and its last, with how many lie between and where they are.
    /// </summary>
    public static string Read(string path, int limit, SecretSet secrets)
    {
        if (!File.Exists(path))
            return "";

        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        // Four bytes is the longest character, so a file within this is read whole.
        if (file.Length <= limit * 4L)
        {
            var whole = secrets.Hide(Clean(ReadAt(file, 0, (int)file.Length)));
            if (whole.Length <= limit)
                return whole;
            return Join(whole, whole, Lines(whole), limit, path);
        }

        var part = limit * 4;
        var head = secrets.Hide(Clean(ReadAt(file, 0, part)));
        var tail = secrets.Hide(Clean(ReadAt(file, file.Length - part, part)));
        return Join(head, tail, CountLines(file), limit, path);
    }

    /// <summary>All of the output in <paramref name="path"/>, terminal codes left out.</summary>
    public static async Task<string> WholeAsync(string path, CancellationToken cancellationToken)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(file, Encoding.UTF8);
        return Clean(await reader.ReadToEndAsync(cancellationToken));
    }

    /// <summary>The last line with anything on it in a piece of output, short enough for a progress line.</summary>
    public static string LastLineOf(ReadOnlySpan<byte> piece, SecretSet secrets)
    {
        var text = secrets.Hide(Clean(Encoding.UTF8.GetString(piece[^Math.Min(piece.Length, 2048)..]))).TrimEnd();
        var line = text[(text.LastIndexOf('\n') + 1)..].Trim();
        return line.Length <= 200 ? line : line[..197] + "...";
    }

    private static string Join(string head, string tail, long lines, int limit, string path)
    {
        var half = limit / 2;
        head = head.Length <= half ? head : head[..half];
        if (head.LastIndexOf('\n') is > 0 and var last)
            head = head[..last];
        tail = tail.Length <= half ? tail : tail[^half..];
        // A tail cut inside its first line starts at the next, unless that line is all there is.
        if (tail.IndexOf('\n') is >= 0 and var first && first < tail.Length - 1)
            tail = tail[(first + 1)..];

        var left = lines - Lines(head) - Lines(tail);
        var between = left > 0 ? $"{left} of {lines} lines left out" : "the middle left out";
        return $"{head}\n\n[... {between}. All of it is in {path}: open it with read, or search it with grep ...]\n\n{tail}";
    }

    private static string ReadAt(FileStream file, long offset, int count)
    {
        file.Seek(offset, SeekOrigin.Begin);
        var bytes = new byte[count];
        var read = file.ReadAtLeast(bytes, count, throwOnEndOfStream: false);
        return Encoding.UTF8.GetString(bytes, 0, read);
    }

    private static long CountLines(FileStream file)
    {
        file.Seek(0, SeekOrigin.Begin);
        var buffer = new byte[64 * 1024];
        long lines = 0;
        int read;
        byte last = (byte)'\n';
        while ((read = file.Read(buffer)) > 0)
        {
            lines += buffer.AsSpan(0, read).Count((byte)'\n');
            last = buffer[read - 1];
        }
        return last == (byte)'\n' ? lines : lines + 1;
    }

    private static long Lines(string text) =>
        text.Length == 0 ? 0 : text.AsSpan().Count('\n') + (text[^1] == '\n' ? 0 : 1);

    // What a line looked like once a progress bar had rewritten it, without colours and other terminal codes.
    private static string Clean(string text)
    {
        text = TerminalCode().Replace(text, "").Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\0", "", StringComparison.Ordinal);
        return text.Contains('\r', StringComparison.Ordinal) ? Rewritten().Replace(text, "") : text;
    }

    [GeneratedRegex(@"\x1B(?:\[[0-?]*[ -/]*[@-~]|\][^\x07\x1B]*(?:\x07|\x1B\\)|[@-Z\\-_])")]
    private static partial Regex TerminalCode();

    [GeneratedRegex(@"[^\n]*\r(?=[^\n])")]
    private static partial Regex Rewritten();
}
