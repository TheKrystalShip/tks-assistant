namespace TheKrystalShip.Agent.Service;

/// <summary>
/// Which consumer this host is. Every conversation the routes list, read, rate, compact or clear is
/// filed under it, and every memory they write records it as the consumer that made it.
/// </summary>
public sealed class AssistantConsumerOptions
{
    public const string Section = "Assistant";

    /// <summary>The consumer name this host's conversations and memories are filed under.</summary>
    public string Consumer { get; set; } = "assistant";
}
