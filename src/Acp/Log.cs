namespace TheKrystalShip.Acp;

/// <summary>
/// What was done, on standard error unless the host has a log of its own: standard output carries the protocol alone. No line holds
/// what was said.
/// </summary>
internal static class Log
{
    public static Action<string> Write { get; set; } = line => Console.Error.WriteLine($"tks-acp: {line}");
}
