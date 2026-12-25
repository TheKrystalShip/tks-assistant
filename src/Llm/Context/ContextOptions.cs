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
    /// The least of the window a request may leave for the reply. <see cref="ReserveFraction"/> is the room a request is asked to
    /// leave; one that leaves less than this cannot be answered at all, so room is made for it out of what is otherwise kept: the
    /// protected tail's results, then the running turn's own.
    /// </summary>
    public double LeastReplyFraction { get; set; } = 0.05;

    /// <summary>
    /// How far a request over its budget is cleared, as a share of the budget. Down to a mark well under it, one clearing makes
    /// room for many steps, and what it took out stays out of every request after it
    /// (<see cref="Interfaces.IConversationStore.AppendClearedAsync"/>), so those begin as the one before them did and the model
    /// server reads only what is new. At 1 a request is cleared only as far as it must be and nothing is kept: every turn starts
    /// from the whole history and clears it again.
    /// </summary>
    public double ClearToFraction { get; set; } = 0.6;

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
    /// How many of the request's newest messages keep their tool results whole when results are cleared to
    /// fit. Hermes Agent's <c>protect_last_n</c>.
    /// </summary>
    public int ProtectLastMessages { get; set; } = 20;

    /// <summary>
    /// The shortest tool result the duplicate pass replaces with a reference to its newer copy. Hermes Agent's
    /// <c>_PRUNE_MIN_CHARS</c>.
    /// </summary>
    public int DuplicateMinChars { get; set; } = 200;

    /// <summary>
    /// How far ahead of the budget a summary is prepared in the background, as a share of the window: when a
    /// finished turn leaves the conversation within this of the budget, the summary is written while the
    /// conversation is idle and swapped in when it is needed. OpenCode's <c>PRECOMPUTE_LEAD</c>, a share here
    /// because windows differ by slot.
    /// </summary>
    public double PrepareLeadFraction { get; set; } = 0.2;

    /// <summary>
    /// Whether a summary is prepared in the background at all (<see cref="PrepareLeadFraction"/>). Off, a summary is
    /// written when a request needs it, inside that turn. A backend that holds one conversation (LiteRT-LM in an app)
    /// turns it off: a background request would replace the conversation it holds, and the next turn would read the
    /// whole history again.
    /// </summary>
    public bool PrepareAhead { get; set; } = true;

    /// <summary>
    /// The most of the window a prepared summary keeps verbatim behind it when it is swapped in; a longer tail
    /// has the summary written afresh. OpenCode's <c>PRECOMPUTED_TAIL_SHARE</c>.
    /// </summary>
    public double PreparedTailFraction { get; set; } = 0.4;
}
