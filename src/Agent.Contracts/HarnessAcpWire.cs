namespace TheKrystalShip.Agent.Contracts;

/// <summary>
/// For whom a connection of the Agent Client Protocol is, as whoever opens it says. The harness takes it as it is told; the
/// client at the other end has no way to say any of it. Said again, it replaces what stood, from the client's next message on.
/// </summary>
public sealed record AcpOpening
{
    /// <summary>The person who writes, by the subject the harness knows them by.</summary>
    public string Subject { get; set; } = "";

    /// <summary>What the person is called.</summary>
    public string DisplayName { get; set; } = "";

    /// <summary>
    /// Whether the client is a surface of ours, which reads a conversation's history from the harness's other routes and is told a
    /// turn whole, with what the protocol has no word for in <c>_meta</c>. Any other client is told what the protocol says alone.
    /// It is decided as the connection opens, as the person is.
    /// </summary>
    public bool Surface { get; init; }

    /// <summary>The IANA zone the person is in.</summary>
    public string? TimeZone { get; init; }

    /// <summary>Where an answer to an ask says it was given (<see cref="PermissionReplyPost.Source"/>).</summary>
    public string? Source { get; init; }

    /// <summary>Whether they may have pictures drawn.</summary>
    public bool MayDraw { get; init; }

    /// <summary>Whether they may change what the agent knows.</summary>
    public bool MayManageKnowledge { get; init; }

    /// <summary>
    /// Whether an open connection says nothing of the person being there: an app's stands for as long as its process does. The
    /// harness then owes them a notice when an answer ends, and the app tells it or, with the conversation on its screen, does not.
    /// </summary>
    public bool Watches { get; init; }

    /// <summary>For a client that is no surface: the folder a conversation is listed under that it opened in none.</summary>
    public string? Folder { get; init; }
}
