namespace TheKrystalShip.Llm.Backends.Scheduling;

/// <summary>
/// How the scheduler admits requests. Bound from <c>Llm:Scheduler</c>.
/// </summary>
public class SchedulerOptions
{
    public const string Section = "Llm:Scheduler";

    /// <summary>
    /// How many requests may wait for one slot. A request that finds the queue full is refused at
    /// once rather than left to time out behind a long generation. 0 refuses whatever finds the slot busy.
    /// </summary>
    public int MaxQueuePerSlot { get; set; } = 8;

    /// <summary>
    /// How many requests a backend without slots (Ollama) serves at once. Requests beyond it wait in
    /// one queue bounded by <see cref="MaxQueuePerSlot"/>.
    /// </summary>
    public int Concurrency { get; set; } = 1;

    /// <summary>
    /// The user message a warm-up carries after the system prompt. A chat template needs a turn to
    /// render a prompt from; the text is short, and the prefix being warmed is everything before it.
    /// </summary>
    public string WarmupMessage { get; set; } = "Ready?";

    /// <summary>
    /// Whether a conversation's prefix is read ahead of the person's next message: when the host asks (the person
    /// started writing) and after each turn. Off, only a profile's prefix is warmed.
    /// </summary>
    public bool WarmConversations { get; set; }

    /// <summary>
    /// Whether the harness keeps to the server's last slot alone. For a server that another harness talks to as well: each
    /// fills the slots from the first on, and two that both sat in the first would read their prompts anew at every turn.
    /// </summary>
    public bool LastSlotAlone { get; set; }
}
