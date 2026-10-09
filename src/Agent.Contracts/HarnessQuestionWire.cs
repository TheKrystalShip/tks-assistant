namespace TheKrystalShip.Agent.Contracts;

// The frame and the request field of the harness's ask_question tool. The model asks, the harness sends
// the questions on the turn's stream and ends the turn, and the person's answer is their next message:
// a TurnRequest whose Answers hold what they picked or wrote. Nothing is held open while they think.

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
/// <c>question</c> — the model asked the person one to four questions. The turn ends after the call's
/// <c>tool.success</c> with its normal <c>turn.final</c>, which holds no reply text; the answer is the
/// person's next message.
/// </summary>
public sealed record QuestionFrame : HarnessFrame
{
    public override string Type => FrameTypes.Question;

    /// <summary>The <c>ask_question</c> call that asked them.</summary>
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
