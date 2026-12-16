using System.Text.Json;
using System.Text.Json.Serialization;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Knowledge;

/// <summary>
/// <c>write_knowledge</c>: the model's way of writing a source up as sections of the agent's reference notes, one section
/// a call. It is a deferred tool, listed by the agent's skill that needs it, so the tools every turn declares do not
/// change. It writes drafts only: kept, listed for the people who manage the knowledge, and searched by nobody until
/// they confirm the write-up.
/// </summary>
internal sealed class WriteKnowledgeTool(KnowledgeBook book, bool mayManageKnowledge, string? origin)
{
    public const string Name = ReservedToolNames.WriteKnowledge;

    /// <summary>The permission's refusal, which names what the person lacks and says nothing was written.</summary>
    public const string Refused =
        "Nothing was written: writing to this assistant's reference notes is for the host's operators, "
        + "and this person is not one. Tell them so; what they want kept they can keep in their own memory instead.";

    // One section a call: a small model fills a flat call reliably and garbles a list of objects in one, writing a key
    // where a value goes. The calls of one source in one conversation are one write-up.
    private const string Schema =
        """
        {
          "type": "object",
          "properties": {
            "source_title": { "type": "string", "description": "The title of the source, the same in every call for it." },
            "subject": { "type": "string", "description": "What the section is about; for a game, the game's name." },
            "heading": { "type": "string", "description": "The trouble or question as people ask it, naming the subject." },
            "text": { "type": "string", "description": "The section, at most 300 words." },
            "source_address": { "type": "string", "description": "The address the text came from." },
            "licence": { "type": "string", "description": "The source's licence." },
            "attribution": { "type": "string", "description": "The line that credits the source." },
            "left_out": { "type": "string", "description": "What you left out of the source, in a sentence." },
            "differs_from": { "type": "string", "description": "The key of the existing note this section disagrees with." }
          },
          "required": ["source_title", "subject", "heading", "text"]
        }
        """;

    /// <summary>The tool as the model reads it.</summary>
    public static LlmToolDefinition Definition { get; } = LlmToolDefinition.FromSchema(
        new Tool(Name),
        "Writes one section into this assistant's reference notes as a draft, which someone who manages the notes reads "
        + "and confirms before any conversation uses it. One call per section; the sections of one source, with the same "
        + "source_title, are confirmed together. The heading names the subject and says the trouble or the question the "
        + "way people ask it (\"Valheim: friends cannot join\"); the text is at most "
        + $"{KnowledgeLimits.MaxWords} words. Set differs_from to the key of an existing note the section disagrees with.",
        Schema)
        with { Title = "Write \"{heading}\" into the knowledge", Kind = ToolClasses.Write };

    public async Task<ToolOutput> RunAsync(LlmToolCall call, CancellationToken cancellationToken)
    {
        if (!mayManageKnowledge)
            return ToolOutput.Failure(Refused) with { Refused = true };

        WriteKnowledgeArgs? args;
        try
        {
            args = call.Arguments.ValueKind == JsonValueKind.Object
                ? call.Arguments.Deserialize(KnowledgeJson.Default.WriteKnowledgeArgs)
                : null;
        }
        catch (JsonException)
        {
            args = null;
        }

        if (args is null)
            return ToolOutput.Failure("write_knowledge needs source_title, subject, heading and text.");

        var source = new DraftSource(args.SourceTitle, args.Subject, args.SourceAddress, args.Licence, args.Attribution, args.LeftOut);
        var written = await book.WriteDraftsAsync(source, [new DraftSection(args.Heading, args.Text, args.DiffersFrom)], origin, cancellationToken);
        if (written.Refusal is { } refusal)
            return ToolOutput.Failure("Nothing was written: " + (refusal.Message ?? "the section was refused."));

        var count = written.Value!.Sections.Count;
        return new ToolOutput(
            $"Wrote the draft \"{args.Heading!.Trim()}\" into \"{written.Value.Title}\", which holds {count} "
            + (count == 1 ? "draft" : "drafts") + ". No conversation uses them until someone who manages the notes confirms them.",
            Outcome: "Wrote a draft into the knowledge");
    }
}

/// <summary>The arguments of <c>write_knowledge</c>, as the model writes them.</summary>
internal sealed record WriteKnowledgeArgs
{
    public string? SourceTitle { get; init; }
    public string? Subject { get; init; }
    public string? Heading { get; init; }
    public string? Text { get; init; }
    public string? SourceAddress { get; init; }
    public string? Licence { get; init; }
    public string? Attribution { get; init; }
    public string? LeftOut { get; init; }
    public string? DiffersFrom { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(WriteKnowledgeArgs))]
internal sealed partial class KnowledgeJson : JsonSerializerContext;
