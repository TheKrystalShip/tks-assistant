using System.Text.Json;

namespace TheKrystalShip.Agent.Mcp;

/// <summary>
/// What a tool call came to: the text the model reads, whether it is a failure the model corrects, and what only
/// the person's surface reads (a card, a line of outcome, the end of the turn, a change).
/// </summary>
public sealed record ToolOutcome
{
    private ToolOutcome()
    {
    }

    /// <summary>The text of the result, the model's.</summary>
    public string Content { get; private init; } = "";

    /// <summary>Whether the call failed in a way the model reads and corrects.</summary>
    public bool IsError { get; private init; }

    /// <summary>A typed result beside the text, for a tool whose answer is a record.</summary>
    public JsonElement? Structured { get; private init; }

    /// <summary>A structured result the person's surface draws.</summary>
    public JsonElement? Card { get; private init; }

    /// <summary>One line the surface shows beside the call.</summary>
    public string? Outcome { get; private init; }

    /// <summary>Whether the turn ends after this call's round.</summary>
    public bool Terminate { get; private init; }

    /// <summary>The change the call made.</summary>
    public Change? Change { get; private init; }

    /// <summary>A result the model reads as text.</summary>
    public static ToolOutcome Text(string text) => new() { Content = text };

    /// <summary>A failure the model reads and corrects.</summary>
    public static ToolOutcome Error(string text) => new() { Content = text, IsError = true };

    /// <summary>A result with a card the person's surface draws.</summary>
    public ToolOutcome WithCard(JsonElement card) => this with { Card = card };

    /// <summary>A result with one line the surface shows beside the call.</summary>
    public ToolOutcome WithOutcome(string line) => this with { Outcome = line };

    /// <summary>A result after whose round the turn ends.</summary>
    public ToolOutcome Terminating() => this with { Terminate = true };

    internal ToolOutcome WithStructured(JsonElement structured) => this with { Structured = structured };

    internal ToolOutcome WithChange(Change change) => this with { Change = change };

    internal ResultMeta? ToMeta() =>
        Card is null && Outcome is null && !Terminate && Change is null
            ? null
            : new ResultMeta { Card = Card, Outcome = Outcome, Terminate = Terminate ? true : null, Change = Change };
}
