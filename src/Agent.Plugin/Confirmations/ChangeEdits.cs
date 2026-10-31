using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>Fits a change's edits to what the wire carries.</summary>
internal static class ChangeEdits
{
    /// <summary>The unchanged lines kept around a changed region cut from a long text.</summary>
    private const int Context = 3;

    /// <summary>
    /// <paramref name="edit"/> as sent: whole when both texts are within <see cref="ChangeEdit.MaxText"/>,
    /// otherwise the changed region with <see cref="Context"/> lines around it and the number of its first
    /// line, so a surface still draws the diff with the file's own line numbers.
    /// </summary>
    public static ChangeEdit Fit(ChangeEdit edit)
    {
        var before = edit.Before ?? "";
        var after = edit.After ?? "";
        if (before.Length <= ChangeEdit.MaxText && after.Length <= ChangeEdit.MaxText)
            return edit with { Before = before, After = after };

        var a = before.Split('\n');
        var b = after.Split('\n');
        var head = 0;
        while (head < a.Length && head < b.Length && a[head] == b[head])
            head++;
        var tail = 0;
        while (tail < a.Length - head && tail < b.Length - head && a[^(tail + 1)] == b[^(tail + 1)])
            tail++;

        var start = Math.Max(0, head - Context);
        var keep = Math.Max(0, tail - Context);
        return edit with
        {
            Before = Clip(string.Join('\n', a[start..(a.Length - keep)])),
            After = Clip(string.Join('\n', b[start..(b.Length - keep)])),
            StartLine = (edit.StartLine ?? 1) + start,
        };
    }

    // A changed region that is itself too long keeps its whole lines up to the limit.
    private static string Clip(string text)
    {
        if (text.Length <= ChangeEdit.MaxText)
            return text;
        var cut = text.LastIndexOf('\n', ChangeEdit.MaxText - 1);
        return text[..(cut > 0 ? cut : ChangeEdit.MaxText)];
    }
}
