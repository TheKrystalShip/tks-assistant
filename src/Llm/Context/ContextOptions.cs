namespace TheKrystalShip.Llm.Context;

/// <summary>
/// How a request is kept inside the window of the slot it runs on. Bound from <c>Llm:Context</c>.
/// </summary>
public sealed class ContextOptions
{
    public const string Section = "Llm:Context";

    /// <summary>
    /// Switches the pre-flight budget off. A request is then sent as built and an overflow ends the
    /// turn; manual compaction still works.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// The most bytes of pictures one request carries. llama-server refuses a request body past about
    /// 100 MiB, and a picture goes as base64, a third larger: this keeps a request of a window full of
    /// pictures under that. Over it, the history's pictures give way oldest first as they do for tokens;
    /// the running turn's stay. Held whatever <see cref="Enabled"/> says, since the server's limit is.
    /// </summary>
    public long MaxImageBytes { get; set; } = 48L * 1024 * 1024;

    /// <summary>
    /// The share of the window held back for the model's reply. A request is budgeted at the window
    /// minus this.
    /// </summary>
    public double ReserveFraction { get; set; } = 0.15;

    /// <summary>
    /// The most one model step may write, as a share of the window, reasoning included. A step that
    /// never stops ends at this many tokens rather than at a full context.
    /// </summary>
    public double StepFraction { get; set; } = 0.25;

    /// <summary>
    /// The most a compaction keeps verbatim behind the summary, as a share of the window. Whole turns
    /// are kept, so a tool call is never separated from its result.
    /// </summary>
    public double TailFraction { get; set; } = 0.2;

    /// <summary>
    /// Characters per token assumed for a prompt family until the backend has reported a prompt size
    /// for it. Low on purpose: an estimate that errs high compacts early rather than overflowing.
    /// </summary>
    public double CharsPerToken { get; set; } = 3.0;

    /// <summary>The lowest ratio calibration will settle on.</summary>
    public double MinCharsPerToken { get; set; } = 1.5;

    /// <summary>The highest ratio calibration will settle on.</summary>
    public double MaxCharsPerToken { get; set; } = 6.0;

    /// <summary>
    /// How much a new measurement moves a family's ratio, from 0 (never) to 1 (replace). The first
    /// measurement for a family replaces the default outright.
    /// </summary>
    public double CalibrationWeight { get; set; } = 0.3;

    /// <summary>The longest reply a summarizer request may write, as a share of the window.</summary>
    public double SummaryFraction { get; set; } = 0.06;

    /// <summary>
    /// The share of the window the person's own messages may take inside a summary, verbatim. Older
    /// messages are dropped first when they do not fit.
    /// </summary>
    public double UserMessagesFraction { get; set; } = 0.08;

    /// <summary>What a cleared tool output reads as.</summary>
    public string ClearedOutput { get; set; } = "(output cleared to save context)";
}
