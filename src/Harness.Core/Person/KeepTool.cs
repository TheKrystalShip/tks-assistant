using System.Text.Json;
using System.Text.Json.Serialization;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Agent.Memory;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Person;

/// <summary>
/// <c>keep</c>: puts a paper, or what the person said of a thing of theirs, on a page of their memory whole, with its file. It is a
/// deferred tool, listed by the agent's skill that needs it, so the tools of an agent without such a skill do not change.
/// <c>remember</c> stays the tool for a fact in one line.
/// </summary>
/// <remarks>
/// A picture is read as it is kept, before the result: what its numbers are in doubt about reaches the person while they still hold
/// the paper, and can photograph it again.
/// </remarks>
/// <param name="files">The files of the conversation, newest first.</param>
/// <param name="read">Reads what waits to be read on the page of a key, and answers the page; null when it could not.</param>
internal sealed class KeepTool(
    PageBook book, PageScope scope, Func<CancellationToken, Task<IReadOnlyList<ConversationFile>>> files,
    Func<string, CancellationToken, Task<MemoryRecord?>> read)
{
    public const string Name = ReservedToolNames.Keep;

    private const string Schema =
        """
        {
          "type": "object",
          "properties": {
            "title": { "type": "string", "description": "What the thing or the paper is, as they would look for it: \"Bosch dishwasher\", \"Rent letter 2026\"." },
            "text": { "type": "string", "description": "The facts, each on a line: the shop, the day bought, the price, the model and serial numbers, what a letter asks and by when." },
            "attachment": { "type": "string", "description": "Which attached file goes with it, by name; \"all\" for every one of the message. Leave out when there is one: it is kept with it." },
            "add_to": { "type": "string", "description": "The key of the page this belongs to. Leave out to start a new page." },
            "covered_until": { "type": "string", "description": "When a warranty or cover ends: a day, \"2028-03-14\", or a length from one, \"3 years after 2025-03-14\"." }
          },
          "required": ["title", "text"]
        }
        """;

    /// <summary>The tool as the model reads it.</summary>
    public static LlmToolDefinition Definition { get; } = LlmToolDefinition.FromSchema(
        new Tool(Name),
        "Keeps a paper, or what they told you about a thing they own, in their memory with its file, to be found years later.\n"
        + "- One page for each thing: its receipt, its label, its warranty and its repairs go on the same page, with add_to.\n"
        + "- The attached file is kept whole and read again, so the text is only the facts, copied exactly.\n"
        + "- For one fact about the person, use remember.",
        Schema)
        with { Title = "Keep \"{title}\"", Kind = ToolClasses.Write };

    public async Task<ToolOutput> RunAsync(LlmToolCall call, CancellationToken cancellationToken)
    {
        KeepArgs? args;
        try
        {
            args = call.Arguments.ValueKind == JsonValueKind.Object ? call.Arguments.Deserialize(KeepJson.Default.KeepArgs) : null;
        }
        catch (JsonException)
        {
            args = null;
        }

        if (args is null)
            return ToolOutput.Failure("keep needs title and text.");

        var kept = await book.KeepAsync(
            scope, new PageAddition(args.Title, args.Text, args.Attachment, args.AddTo, args.CoveredUntil), await files(cancellationToken), cancellationToken);
        if (kept.Refusal is { } refusal)
            return ToolOutput.Failure("Nothing was kept: " + refusal.Message);

        var (page, isNew, added, notes) = kept.Value!;
        var text = $"{(isNew ? "Kept as" : "Added to")} \"{page.Summary}\" (key {page.Key}){(added.Count == 0 ? "" : $", with {string.Join(", ", added.Select(f => f.Name))}")}.";
        if (added.Any(f => f.IsPicture) && await read(page.Key, cancellationToken) is { } told)
            foreach (var doubt in added.Select(f => PageBook.DoubtOn(told.Body, f.Name)).OfType<string>())
                text += "\n" + doubt
                    + " Do not give these numbers as right: tell them which you could not read for sure, and ask for a closer, sharper photo.";
        if (notes.Count > 0)
            text += "\n" + string.Join('\n', notes);
        return MemoryCard.Result(text, isNew ? MemoryCard.Remembered : MemoryCard.Added, page.Key, page.Summary)
            with { Outcome = isNew ? "Kept" : $"Added to {page.Summary}" };
    }
}

/// <summary>The arguments of <c>keep</c>, as the model writes them.</summary>
internal sealed record KeepArgs
{
    public string? Title { get; init; }
    public string? Text { get; init; }
    public string? Attachment { get; init; }
    public string? AddTo { get; init; }
    public string? CoveredUntil { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(KeepArgs))]
internal sealed partial class KeepJson : JsonSerializerContext;
