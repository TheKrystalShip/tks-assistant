namespace TheKrystalShip.Agent.Contracts;

// The frame and the request field of the harness's ask_question tool, and the question a plugin's tool
// puts itself. The model or the tool asks, the harness sends the questions on the turn's stream and ends
// the turn, and the person's answer is their next message: a TurnRequest whose Answers hold what they
// picked or wrote. Nothing is held open while they think.

/// <summary>One choice of a question.</summary>
public sealed record QuestionOption
{
    /// <summary>The choice, a few words. It is also what the answer names it by.</summary>
    public string Label { get; set; } = "";

    /// <summary>What picking it means; absent when the label says it.</summary>
    public string? Description { get; set; }
}

/// <summary>One question the model put to the person.</summary>
public sealed record AskedQuestion
{
    /// <summary>The question, complete and specific.</summary>
    public string Question { get; set; } = "";

    /// <summary>A short label for the question, for a tab or a chip and for the rendered answer; absent when the question is short enough to stand in for it.</summary>
    public string? Header { get; set; }

    /// <summary>The choices, two to six, the recommended one first.</summary>
    public IReadOnlyList<QuestionOption> Options { get; set; } = [];

    /// <summary>Whether the person may pick more than one option.</summary>
    public bool Multiple { get; set; }

    /// <summary>Whether the person may answer in their own words instead of, or as well as, picking.</summary>
    public bool Custom { get; set; } = true;
}

/// <summary>
/// <c>question</c> — the model, or one of the plugin's tools, asked the person one to four questions. The
/// turn ends after the call's <c>tool.success</c> with its normal <c>turn.final</c>, which holds no reply
/// text; the answer is the person's next message. Answers to a tool's question go to that tool
/// (<see cref="ToolCalledFrame.Answers"/>), not through the model.
/// </summary>
public sealed record QuestionFrame : HarnessFrame
{
    public override string Type => FrameTypes.Question;

    /// <summary>The <c>ask_question</c> call, or the plugin tool's call, that asked them.</summary>
    public string CallId { get; set; } = "";

    public IReadOnlyList<AskedQuestion> Questions { get; set; } = [];
}

/// <summary>The person's answer to one question, in the next turn's request.</summary>
public sealed record QuestionAnswer
{
    /// <summary>The question's header; absent when it had none.</summary>
    public string? Header { get; set; }

    /// <summary>The question's text. The answer is named by <see cref="Header"/> when there is one, else by this.</summary>
    public string Question { get; set; } = "";

    /// <summary>The labels of the options they picked, in the order the options were shown.</summary>
    public IReadOnlyList<string> Labels { get; set; } = [];

    /// <summary>What they wrote in their own words; absent when they wrote nothing.</summary>
    public string? Text { get; set; }
}

/// <summary>
/// A question a plugin's tool puts to the person instead of a result, sent in
/// <see cref="ToolResultPost.Ask"/>. The harness sends <see cref="Questions"/> as a <c>question</c> frame,
/// ends the turn, and keeps <see cref="Resume"/> with the call in the conversation. The person's answers
/// reach the tool in the next turn as a <c>tool.called</c> frame carrying both.
/// </summary>
public sealed record ToolAsk
{
    /// <summary>The questions, within the bounds of <c>ask_question</c>: one to four, each with two to six options.</summary>
    public IReadOnlyList<AskedQuestion> Questions { get; set; } = [];

    /// <summary>What the tool needs to finish once answered: opaque JSON the plugin wrote and reads back, never shown to the model.</summary>
    public System.Text.Json.JsonElement? Resume { get; set; }
}
