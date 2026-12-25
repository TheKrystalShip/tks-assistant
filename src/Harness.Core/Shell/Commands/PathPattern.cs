namespace TheKrystalShip.Harness.Shell.Commands;

/// <summary>Patterns of paths and names, whose acting characters are those of <see cref="BashMarks"/>.</summary>
internal static class PathPattern
{
    /// <summary>Stands for everything in a folder, however deep.</summary>
    public static readonly string Deep = $"{BashMarks.Star}{BashMarks.Star}/{BashMarks.Star}";

    public static bool Is(string text) => text.AsSpan().IndexOfAny(BashMarks.Star, BashMarks.Any, BashMarks.Bracket) >= 0;

    public static string[] Parts(string path) => path.Split('/', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Whether one path may be what both mean.</summary>
    public static bool MayMeet(string one, string other) => MayMeet(Parts(one), Parts(other), NamesMayMeet);

    /// <summary>Whether one path may be what both mean, in parts. One that is "**" stands for any number of folders.</summary>
    public static bool MayMeet(string[] one, string[] other, Func<string, string, bool> names) =>
        Meet(one, other, p => p.Length > 1 && p.All(c => c == BashMarks.Star), names);

    /// <summary>Whether one name may be what both patterns mean.</summary>
    public static bool NamesMayMeet(string one, string other)
    {
        if (one == other)
            return true;
        if (!Is(one) && !Is(other))
            return false;
        return Meet(Letters(one), Letters(other), l => l == BashMarks.Star, (a, b) => a == b || a is BashMarks.Any || b is BashMarks.Any);

        // Which letters a bracket holds is not looked at.
        static char[] Letters(string pattern)
        {
            var letters = new List<char>();
            for (var i = 0; i < pattern.Length; i++)
            {
                if (pattern[i] == BashMarks.Bracket && pattern.IndexOf(']', i) is > 0 and var close)
                    pattern = pattern[..i] + BashMarks.Any + pattern[(close + 1)..];
                letters.Add(pattern[i]);
            }

            return [.. letters];
        }
    }

    private static bool Meet<T>(T[] one, T[] other, Func<T, bool> many, Func<T, T, bool> same)
    {
        // Whether what is left of the one from here on can meet what is left of the other, from the ends to the starts.
        var next = new bool[other.Length + 1];
        for (var i = one.Length; i >= 0; i--)
        {
            var now = new bool[other.Length + 1];
            for (var j = other.Length; j >= 0; j--)
            {
                now[j] = (i == one.Length && j == other.Length)
                    || (i < one.Length && many(one[i]) && (next[j] || (j < other.Length && now[j + 1])))
                    || (j < other.Length && many(other[j]) && (now[j + 1] || (i < one.Length && next[j])))
                    || (i < one.Length && j < other.Length && !many(one[i]) && !many(other[j]) && same(one[i], other[j]) && next[j + 1]);
            }

            next = now;
        }

        return next[0];
    }
}
