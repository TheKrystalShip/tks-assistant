namespace TheKrystalShip.Llm.Profiles;

/// <summary>
/// A model family's registration: what its variants share, and what each variant sets for itself. Every variant names
/// its own base prompt, measured on that exact model; the family has none of its own.
/// </summary>
/// <param name="Family">The family's id, as <c>Llm:Family</c> names it.</param>
/// <param name="Shared">What every variant of the family takes unless it sets its own.</param>
/// <param name="Variants">The variants, by the id <c>Llm:Variant</c> names them with.</param>
public sealed record ModelFamily(string Family, ModelProfileSettings Shared, IReadOnlyDictionary<string, ModelProfileSettings> Variants);

/// <summary>The registered model families, and the generic profile every value falls back to.</summary>
public static class ModelFamilies
{
    /// <summary>The id of the profile a model runs on when no registered family is declared for it.</summary>
    public const string GenericId = "generic";

    /// <summary>
    /// The values every family falls back to, and the whole profile of a model no family is declared for. Nothing here
    /// belongs to one family: tool schemas go out as declared, reasoning is switched through the common template variable,
    /// and nothing is barred.
    /// </summary>
    public static ModelProfileSettings Generic { get; } = new()
    {
        BasePrompt = "base.generic.md",
        // Low, so tool routing stays steady while replies stay natural.
        Temperature = 0.3,
        LlamaCpp = new DialectSettings
        {
            SchemaProjection = PassthroughSchemaProjection.ProjectionName,
            ThinkingTemplateKwarg = "enable_thinking",
            BarredTokensWithoutThinking = [],
            BarredTokensWithoutTools = [],
            ProbeMarkers = [],
        },
        Ollama = new DialectSettings { SchemaProjection = PassthroughSchemaProjection.ProjectionName, BarredTokensWithoutThinking = [], BarredTokensWithoutTools = [], ProbeMarkers = [] },
        LiteRtLm = new DialectSettings { SchemaProjection = PassthroughSchemaProjection.ProjectionName, BarredTokensWithoutThinking = [], BarredTokensWithoutTools = [], ProbeMarkers = [] },
    };

    /// <summary>
    /// Gemma 4. With reasoning off its template ends a prompt that ends on the person's message on an empty reasoning
    /// channel, and the model sometimes opens another and another until the generation cap: measured against a recorded
    /// request, 9 of 40 closing messages ran to the cap, and none with <c>&lt;|channel&gt;</c> barred. A prompt that ends
    /// on a tool result carries no such channel and the model opens one there itself, so nothing is barred then. Sampling is
    /// the publisher's, for every use (gemma.ai, "Best practices").
    /// </summary>
    public static ModelFamily Gemma4 { get; } = new(
        "gemma4",
        new ModelProfileSettings
        {
            Temperature = 1.0,
            TopP = 0.95,
            TopK = 64,
            LlamaCpp = new DialectSettings
            {
                BarredTokensWithoutThinking = ["<|channel>"],
                // Asked to answer with its tools off, the model still opened a call, and the call's markup became the
                // reply: llama.cpp parses no call on a request without tools, so the text went to the person as written.
                BarredTokensWithoutTools = ["<|tool_call>"],
                ProbeMarkers = ["<|turn>system", "<|tool>declaration:"],
                // One system turn holds the instructions, what is known of the person and the tools (gemma.ai, "Prompt formatting").
                LaterSystemMessages = LaterSystemMessages.JoinFirst,
                // Within one turn the thoughts between tool calls stay (gemma.ai, "Prompt formatting").
                ReasoningReplay = ReasoningReplay.ReasoningContent,
                KeepThinkingTemplateKwarg = "preserve_thinking",
                // The highest of the budgets the family is trained on (70, 140, 280, 560, 1120), for the small text of
                // screenshots and documents (gemma.ai, "Best practices"). A picture at any other size is misplaced.
                PictureTile = 48,
                PictureTokens = 1120,
            },
            LiteRtLm = new DialectSettings(),
        },
        new Dictionary<string, ModelProfileSettings>(StringComparer.OrdinalIgnoreCase)
        {
            // Measured with the behavioural suites, three runs each across KGSM, Cinema and Galley: 251 of 306 cases
            // with the projection against 246 of 306 without it.
            ["12b"] = new()
            {
                Title = "Gemma 4 12B",
                BasePrompt = "base.gemma4-12b.md",
                LlamaCpp = new DialectSettings { SchemaProjection = Gemma4NativeSchemaProjection.ProjectionName },
            },
            // The 12B's bigger sibling, with experts of which each token uses a few. Its prompt and dialect are
            // the 12B's; no suite has measured them on it.
            ["26b"] = new()
            {
                Title = "Gemma 4 26B",
                BasePrompt = "base.gemma4-26b.md",
                LlamaCpp = new DialectSettings { SchemaProjection = Gemma4NativeSchemaProjection.ProjectionName },
            },
            // Between the phone's model and the 12B, on the 12B's prompt and dialect; no suite has measured them on it.
            ["e4b"] = new()
            {
                Title = "Gemma 4 E4B",
                BasePrompt = "base.gemma4-e4b.md",
                LlamaCpp = new DialectSettings { SchemaProjection = Gemma4NativeSchemaProjection.ProjectionName },
            },
            // The phone's model: the 12B's rules cost it suite cases its own short prompt passes.
            // It takes the likeliest token, as Google's own app has it do with tools (AI Edge Gallery, Agent Chat), and not the
            // family's top-k: measured over Pocket's 262 cases, 186 pass at 1 and 164 at 64, where replies to English also
            // came in other languages.
            ["e2b"] = new() { Title = "Gemma 4 E2B", BasePrompt = "base.gemma4-e2b.md", TopK = 1 },
        });

    /// <summary>
    /// Qwen 3.5. Its template writes the tools as their JSON schemas, so they go out as declared, and turns reasoning on
    /// through <c>enable_thinking</c>. It raises an error on a system message anywhere but first ("System message must be
    /// at the beginning"), so the harness's later ones, what it knows of the person among them, go as reminders. Sampling
    /// is the publisher's for instruct use with reasoning off.
    /// </summary>
    public static ModelFamily Qwen35 { get; } = new(
        "qwen3.5",
        new ModelProfileSettings
        {
            Temperature = 0.7,
            TopP = 0.8,
            TopK = 20,
            LlamaCpp = new DialectSettings
            {
                LaterSystemMessages = LaterSystemMessages.Reminder,
                ProbeMarkers = ["<|im_start|>system", "<tools>", "<function=example_function_name>"],
            },
        },
        new Dictionary<string, ModelProfileSettings>(StringComparer.OrdinalIgnoreCase)
        {
            ["9b"] = new() { Title = "Qwen 3.5 9B", BasePrompt = "base.qwen3.5-9b.md" },
        });

    /// <summary>Every registered family.</summary>
    public static IReadOnlyList<ModelFamily> All { get; } = [Gemma4, Qwen35];

    /// <summary>The family registered as <paramref name="id"/>, compared without regard to case; null when none is.</summary>
    public static ModelFamily? Find(string? id) =>
        string.IsNullOrWhiteSpace(id) ? null : All.FirstOrDefault(f => string.Equals(f.Family, id.Trim(), StringComparison.OrdinalIgnoreCase));
}
