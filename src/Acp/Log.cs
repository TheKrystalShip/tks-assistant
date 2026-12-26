namespace TheKrystalShip.Acp;

/// <summary>What the program did, on standard error: standard output carries the protocol alone. No line holds what was said.</summary>
internal static class Log
{
    public static void Write(string line) => Console.Error.WriteLine($"tks-acp: {line}");
}
