using System.Text.Json;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>What a tool answers.</summary>
public sealed record ToolResult
{
    /// <summary>What the model reads.</summary>
    public string Text { get; init; } = "";

    /// <summary>
    /// A typed card for the person's surface to draw, never shown to the model. A record registered with
    /// <see cref="IAssistantPluginBuilder.Cards"/>, or a <see cref="JsonElement"/> already written.
    /// </summary>
    public object? Card { get; init; }

    /// <summary>
    /// One line the person's surface shows beside the call for what came of it ("3 matches", "stopped
    /// since 14:02"), never shown to the model. Null shows none.
    /// </summary>
    public string? Outcome { get; init; }

    /// <summary>Whether the call failed. The model reads <see cref="Text"/> either way.</summary>
    public bool IsError { get; init; }

    /// <summary>Whether the turn ends after the round this call belongs to.</summary>
    public bool Terminate { get; init; }

    internal PendingConfirmation? Pending { get; init; }

    internal ToolAsk? Asking { get; init; }

    /// <summary>A result the model reads as <paramref name="text"/>, with an optional card.</summary>
    public static ToolResult Ok(string text, object? card = null) => new() { Text = text, Card = card };

    /// <summary>A result the model reads as the facts written in <paramref name="facts"/>, with an optional card.</summary>
    public static ToolResult Ok(Facts facts, object? card = null) => new() { Text = facts.ToString(), Card = card };

    /// <summary>A failure the model reads as <paramref name="text"/>. State what went wrong and, where it helps, what to do instead.</summary>
    public static ToolResult Error(string text) => new() { Text = text, IsError = true };

    /// <summary>This result, ending the turn after its round.</summary>
    public ToolResult Ending() => this with { Terminate = true };

    /// <summary>This result, with <paramref name="outcome"/> as the line the person's surface shows beside the call.</summary>
    public ToolResult Showing(string? outcome) => this with { Outcome = outcome };

    /// <summary>
    /// This result, showing a count as <see cref="Outcomes.Count"/> words it: <c>no films</c>, <c>1 film</c>,
    /// <c>3 films</c>.
    /// </summary>
    public ToolResult Showing(int count, string one, string? many = null) => Showing(Outcomes.Count(count, one, many));

    internal PluginToolResult ToWire(CardSerializer? cards) => new()
    {
        Text = Text,
        Outcome = Outcome,
        IsError = IsError,
        Terminate = Terminate,
        Pending = Pending,
        Ask = Asking,
        Card = Card switch
        {
            null => null,
            JsonElement element => element,
            var card => (cards ?? throw new InvalidOperationException(
                $"The result carries a {card.GetType().Name} card and no JSON context is registered for cards; call Cards(...) on the plugin builder."))
                .Serialize(card),
        },
    };
}

/// <summary>The words of the one line a surface shows beside a call, for what a call counted.</summary>
public static class Outcomes
{
    /// <summary>
    /// <c>no films</c>, <c>1 film</c>, <c>3 films</c>. <paramref name="many"/> is the plural when it is not
    /// <paramref name="one"/> and an <c>s</c>.
    /// </summary>
    public static string Count(int count, string one, string? many = null) => count switch
    {
        0 => "no " + (many ?? one + "s"),
        1 => "1 " + one,
        _ => $"{count} {many ?? one + "s"}",
    };

    /// <summary>A count that is shown even when it is zero: <c>0 minutes</c>, <c>1 minute</c>, <c>3 minutes</c>.</summary>
    public static string Number(int count, string one, string? many = null) =>
        count == 1 ? "1 " + one : $"{count} {many ?? one + "s"}";
}
