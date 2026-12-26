using System.Text;
using System.Text.RegularExpressions;

using TheKrystalShip.Agent.Contracts;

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

    // The most of an output one request is answered with.
    private const int MostOfAPart = 64 * 1024;

    /// <summary>
    /// The lines of the output in <paramref name="path"/> from byte <paramref name="after"/> on, terminal codes left out and the values
    /// of <paramref name="secrets"/> marked: the last of them when there are more than one part holds, and only whole ones while the
    /// command <paramref name="runs"/>.
    /// </summary>
    public static ShellOutputPart Part(string path, long after, bool runs, SecretSet secrets)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var length = file.Length;
        // The file is written anew when a value is marked in it, and may be shorter then.
        after = Math.Clamp(after, 0, length);
        var from = Math.Max(after, length - MostOfAPart);
        var bytes = new byte[length - from];
        file.Seek(from, SeekOrigin.Begin);
        var part = bytes.AsSpan(0, file.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false));
        if (runs)
            part = part[..(part.LastIndexOf((byte)'\n') + 1)];
        var next = from + part.Length;
        long skipped = 0;
        if (from > after)
        {
            // The first line is the rest of one that was cut.
            var first = part.IndexOf((byte)'\n') + 1;
            part = part[first..];
            skipped = CountBetween(file, after, from + first);
        }

        return new ShellOutputPart { Text = secrets.Hide(Clean(Encoding.UTF8.GetString(part))), Skipped = skipped, Next = next, Running = runs };
    }

    private static long CountBetween(FileStream file, long from, long to)
    {
        file.Seek(from, SeekOrigin.Begin);
        var buffer = new byte[64 * 1024];
        long lines = 0;
        for (var left = to - from; left > 0;)
        {
            var read = file.Read(buffer.AsSpan(0, (int)Math.Min(buffer.Length, left)));
            if (read == 0)
                break;
            lines += buffer.AsSpan(0, read).Count((byte)'\n');
            left -= read;
        }

        return lines;
    }

    /// <summary>All of the output in <paramref name="path"/>, terminal codes left out.</summary>
    public static async Task<string> WholeAsync(string path, CancellationToken cancellationToken)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(file, Encoding.UTF8);
        return Clean(await reader.ReadToEndAsync(cancellationToken));
    }

    /// <summary>
    /// The last line with anything on it in <paramref name="end"/>, the end of an output, short enough for a progress line.
    /// </summary>
    public static string LastLineOf(ReadOnlySpan<byte> end, SecretSet secrets)
    {
        var text = secrets.Hide(Clean(Encoding.UTF8.GetString(end))).TrimEnd();
        var line = text[(text.LastIndexOf('\n') + 1)..].Trim();
        return line.Length <= 200 ? line : line[..SecretSet.Beside(line, 197, end: false)] + "...";
    }

    /// <summary>Marks in the file at <paramref name="path"/> what of <paramref name="secrets"/> it holds.</summary>
    public static void Hide(string path, SecretSet secrets)
    {
        var beside = path + ".hiding";
        using (var from = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var to = new FileStream(beside, FileMode.Create, FileAccess.Write))
        {
            var hiding = new SecretStream(() => secrets);
            var buffer = new byte[64 * 1024];
            int read;
            while ((read = from.Read(buffer)) > 0)
                to.Write(hiding.Take(buffer.AsSpan(0, read)));
            to.Write(hiding.End());
        }

        File.Move(beside, path, overwrite: true);
    }

    private static string Join(string head, string tail, long lines, int limit, string path)
    {
        var half = limit / 2;
        head = head.Length <= half ? head : head[..SecretSet.Beside(head, half, end: false)];
        if (head.LastIndexOf('\n') is > 0 and var last)
            head = head[..last];
        tail = tail.Length <= half ? tail : tail[SecretSet.Beside(tail, tail.Length - half, end: true)..];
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
