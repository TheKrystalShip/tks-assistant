using System.Text.Json;

namespace TheKrystalShip.Llm.Models;

/// <summary>
/// A question a tool put to the person, or the delivery of their answers to it. The conversation keeps it
/// with the recorded call, so a question waits across a restart of the host that runs the tool.
/// </summary>
/// <param name="Resume">
/// What the tool needs to finish once the question is answered: the host's own record, never shown to the
/// model. Null on a call that delivered answers and asked nothing more.
/// </param>
/// <param name="Asks">Whether the call put a question to the person and the turn ended on it.</param>
/// <param name="Answers">Whether the call delivered the person's answers to its tool.</param>
/// <param name="Questions">The questions the call put to the person, as they were shown; null on a call that put none.</param>
public sealed record ToolQuestion(
    JsonElement? Resume = null, bool Asks = false, bool Answers = false, IReadOnlyList<AskedPrompt>? Questions = null)
{
    /// <summary>
    /// What the model reads of a call that asked, now and wherever the turn is replayed: the question was
    /// put and nothing has happened. <paramref name="questions"/> is the question list as the person saw it.
    /// </summary>
    public static string AskedText(string tool, string questions) =>
        $"Asked the person; nothing has happened yet. Their answers go to the {tool} tool, not to you, and the turn ends here.\n{questions}";

    /// <summary>What a replay adds to <see cref="AskedText"/> when the person's next message carried no answers.</summary>
    public const string Unanswered = "\nThe person did not answer these questions, so nothing was done.";

    /// <summary>What the model reads of a call that delivered the person's answers to its tool.</summary>
    public static string AnsweredText(string tool, string answers, string result) =>
        $"{answers}\nThe {tool} tool took these answers and returned:\n{result}";
}

/// <summary>One question a tool put to the person, as the question card shows it.</summary>
/// <param name="Question">The question.</param>
/// <param name="Header">A short label; null when the question stands in for it.</param>
/// <param name="Options">The choices.</param>
/// <param name="Multiple">Whether the person may pick more than one.</param>
/// <param name="Custom">Whether the person may answer in their own words.</param>
public sealed record AskedPrompt(string Question, string? Header, IReadOnlyList<AskedChoice> Options, bool Multiple, bool Custom);

/// <summary>One choice of an <see cref="AskedPrompt"/>.</summary>
/// <param name="Label">The choice, a few words.</param>
/// <param name="Description">What picking it means; null when the label says it.</param>
public sealed record AskedChoice(string Label, string? Description);
