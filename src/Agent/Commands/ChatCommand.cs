namespace TheKrystalShip.Agent.Commands;

/// <summary>
/// One parameter of a chat command. <see cref="Values"/> is the fixed set an
/// <see cref="Autocomplete"/> option offers; null means the option takes free text.
/// </summary>
public sealed record ChatCommandOption(
    string Name,
    string? Description,
    string Type,
    bool Required,
    bool Autocomplete,
    IReadOnlyList<string>? Values = null);

/// <summary>
/// One command a person can type at an assistant, in the assistant's own words.
/// <para>
/// <see cref="Action"/> is the action whoever runs it must hold, named by the host exactly as its
/// authority grants it — so a surface prints the same id that decides the answer everywhere else.
/// <see cref="Mutates"/> marks a command that changes stored state rather than reading it.
/// </para>
/// </summary>
public sealed record ChatCommand(
    string Name,
    string Description,
    string Action,
    bool Mutates,
    IReadOnlyList<ChatCommandOption> Options);
