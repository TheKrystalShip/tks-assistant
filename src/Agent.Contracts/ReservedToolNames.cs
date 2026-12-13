namespace TheKrystalShip.Agent.Contracts;

/// <summary>
/// The names an agent's tool may not take: the tools the harness offers and the ones it keeps for itself,
/// so adding a base tool never collides with an agent already served. The harness refuses a definition
/// that uses one, and the agent package's build fails on a tool declared with one.
/// </summary>
public static class ReservedToolNames
{
    /// <summary>
    /// The harness's tool that writes drafts into an agent's knowledge. An agent's skill lists it among its allowed
    /// tools to bring it in.
    /// </summary>
    public const string WriteKnowledge = "write_knowledge";

    /// <summary>Every reserved name.</summary>
    public static readonly System.Collections.Generic.IReadOnlyList<string> All =
    [
        "skill",
        "remember",
        "forget",
        "recall",
        "webfetch",
        "web_search",
        "question",
        "tool_search",
        "tool_call",
        "generate_image",
        "view_image",
        "read",
        "write",
        "edit",
        "grep",
        "glob",
        "todowrite",
        "cron_create",
        "cron_list",
        "cron_delete",
        "event_subscribe",
        "event_list",
        "event_remove",
        "subagent",
        "monitor",
        WriteKnowledge,
    ];

    /// <summary>Whether <paramref name="name"/> is reserved.</summary>
    public static bool Contains(string name)
    {
        foreach (var reserved in All)
            if (string.Equals(reserved, name, System.StringComparison.Ordinal))
                return true;

        return false;
    }
}
