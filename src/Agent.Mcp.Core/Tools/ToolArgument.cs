namespace TheKrystalShip.Agent.Mcp;

/// <summary>What an argument of a <see cref="DescribedTool"/> is. Arguments are flat: a small model loses its way in nested ones.</summary>
public enum ToolArgumentKind
{
    /// <summary>A text, or one of <see cref="ToolArgument.Choices"/>.</summary>
    Text,

    /// <summary>A number, with decimals or without.</summary>
    Number,

    /// <summary>Yes or no.</summary>
    YesNo,

    /// <summary>A list of texts, in order.</summary>
    Texts,
}

/// <summary>One argument of a tool whose arguments are known when the server starts, and not when it is built.</summary>
public sealed record ToolArgument
{
    /// <summary>What the model writes it as: letters, digits and underscores, starting with a small letter.</summary>
    public required string Name { get; init; }

    /// <summary>What it is, in the words the model reads.</summary>
    public required string Description { get; init; }

    public ToolArgumentKind Kind { get; init; }

    /// <summary>Whether a call without it is answered with what is missing.</summary>
    public bool Required { get; init; }

    /// <summary>The values a text may have; empty for any.</summary>
    public IReadOnlyList<string> Choices { get; init; } = [];
}
