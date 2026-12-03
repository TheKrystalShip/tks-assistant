namespace TheKrystalShip.Llm.Files;

/// <summary>How an edit came out.</summary>
public enum FileEditOutcome
{
    /// <summary>The text was replaced.</summary>
    Applied,

    /// <summary><c>old_string</c> is empty.</summary>
    NoAnchor,

    /// <summary><c>old_string</c> and <c>new_string</c> are the same.</summary>
    NoChange,

    /// <summary><c>old_string</c> is not in the file.</summary>
    NoMatch,

    /// <summary><c>old_string</c> is in the file more than once and <c>replace_all</c> is not set.</summary>
    Ambiguous,
}

/// <summary>What an edit came to: the outcome, the file's new text when applied, and how many places <c>old_string</c> was found.</summary>
public sealed record FileEditResult(FileEditOutcome Outcome, string? Content, int Matches);

/// <summary>The edit's rule: <c>old_string</c> is replaced where it appears once, or everywhere with <c>replace_all</c>.</summary>
public static class FileEdit
{
    /// <summary>
    /// Replaces <paramref name="oldText"/> with <paramref name="newText"/> in <paramref name="content"/>: the one place it
    /// appears, or every place with <paramref name="replaceAll"/>. A file written with Windows line ends is matched with
    /// the model's text written the same way, and keeps them.
    /// </summary>
    public static FileEditResult Apply(string content, string oldText, string newText, bool replaceAll = false)
    {
        if (oldText.Length == 0)
            return new FileEditResult(FileEditOutcome.NoAnchor, null, 0);
        if (string.Equals(oldText, newText, StringComparison.Ordinal))
            return new FileEditResult(FileEditOutcome.NoChange, null, 0);

        var matches = Count(content, oldText);
        if (matches == 0 && content.Contains("\r\n", StringComparison.Ordinal) && !oldText.Contains('\r'))
        {
            var crlf = oldText.Replace("\n", "\r\n", StringComparison.Ordinal);
            if (Count(content, crlf) > 0)
                return Apply(content, crlf, newText.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal), replaceAll);
        }

        if (matches == 0)
            return new FileEditResult(FileEditOutcome.NoMatch, null, 0);
        if (matches > 1 && !replaceAll)
            return new FileEditResult(FileEditOutcome.Ambiguous, null, matches);

        return new FileEditResult(FileEditOutcome.Applied, content.Replace(oldText, newText, StringComparison.Ordinal), matches);
    }

    /// <summary>How many times <paramref name="oldText"/> appears, without overlapping, as a replacement finds it.</summary>
    private static int Count(string content, string oldText)
    {
        var found = 0;
        var from = 0;
        while (from <= content.Length - oldText.Length)
        {
            var at = content.IndexOf(oldText, from, StringComparison.Ordinal);
            if (at < 0)
                break;
            found++;
            from = at + oldText.Length;
        }

        return found;
    }
}
