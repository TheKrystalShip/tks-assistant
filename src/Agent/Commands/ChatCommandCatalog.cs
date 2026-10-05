namespace TheKrystalShip.Agent.Commands;

/// <summary>
/// The commands an assistant answers to when they are typed at it, in the order a surface shows them.
/// </summary>
/// <remarks>
/// <para>
/// One catalog per deployment, and the single source every surface of it reads: a host serves it
/// filtered to what the caller may run, writes it to whatever manifest documents it, and dispatches a
/// typed command from it. A command is declared once, in the catalog.
/// </para>
/// <para>
/// Arguments are bare verbs or a fixed value list, so a command means the same thing on every surface
/// that offers it.
/// </para>
/// </remarks>
public sealed class ChatCommandCatalog
{
    /// <summary>The value list an on/off switch offers, and the spelling every surface accepts.</summary>
    public const string On = "on";

    /// <summary>The "off" half of <see cref="On"/>.</summary>
    public const string Off = "off";

    /// <summary>Builds a catalog of <paramref name="commands"/>, refusing two that share a name.</summary>
    public ChatCommandCatalog(IEnumerable<ChatCommand> commands)
    {
        ArgumentNullException.ThrowIfNull(commands);
        All = [.. commands];

        var duplicate = All.GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
            throw new ArgumentException($"Two commands are called /{duplicate.Key}.", nameof(commands));
    }

    /// <summary>The command list, in the order a surface shows them.</summary>
    public IReadOnlyList<ChatCommand> All { get; }

    /// <summary>
    /// The commands a caller holding the actions <paramref name="allows"/> accepts may run. A command a
    /// caller cannot run is absent rather than listed and refused — a surface should not offer what it
    /// would then reject.
    /// </summary>
    public IReadOnlyList<ChatCommand> For(Func<string, bool> allows) =>
        [.. All.Where(c => allows(c.Action))];

    /// <summary>
    /// The command <paramref name="name"/> names, or null when the catalog has none. Case-insensitive:
    /// a person typing <c>/Compact</c> means the command, and refusing it would be pedantry.
    /// </summary>
    public ChatCommand? Find(string? name) =>
        string.IsNullOrWhiteSpace(name)
            ? null
            : All.FirstOrDefault(c => string.Equals(c.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Reads a switch's argument: <see cref="On"/>/<see cref="Off"/> give that state, an absent or
    /// blank argument gives null meaning "toggle", and anything else is rejected so a typo does not
    /// silently pick a state the person did not ask for.
    /// </summary>
    public static bool TryReadState(string? argument, out bool? state)
    {
        state = null;
        if (string.IsNullOrWhiteSpace(argument))
            return true;

        switch (argument.Trim().ToLowerInvariant())
        {
            case On: state = true; return true;
            case Off: state = false; return true;
            default: return false;
        }
    }

    /// <summary>
    /// The option a switch command takes. Left bare it toggles, which is what a composer's buttons do;
    /// naming the state is for saying it out loud.
    /// </summary>
    public static ChatCommandOption StateOption(string what) => new(
        Name: "state",
        Description: $"Whether {what} is on. Leave it out to toggle.",
        Type: "string",
        Required: false,
        Autocomplete: true,
        Values: [On, Off]);
}
