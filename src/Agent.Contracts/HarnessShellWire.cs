namespace TheKrystalShip.Agent.Contracts;

/// <summary>A command of the <c>shell</c> tool that runs in a conversation, or ran in its background and has ended.</summary>
public sealed record ShellCommandInfo
{
    public string Id { get; set; } = "";

    /// <summary>The command as the assistant wrote it.</summary>
    public string Command { get; set; } = "";

    /// <summary>The turn and the call that started it.</summary>
    public string? TurnId { get; set; }

    public string? CallId { get; set; }

    /// <summary>Whether it goes on after its call was answered.</summary>
    public bool Background { get; set; }

    public DateTimeOffset StartedAt { get; set; }

    /// <summary>When it ended; absent while it runs.</summary>
    public DateTimeOffset? EndedAt { get; set; }

    /// <summary>How it ended, one of <see cref="ShellEnds"/>; absent while it runs.</summary>
    public string? End { get; set; }

    /// <summary>What it answered, when it ended by itself.</summary>
    public int? ExitCode { get; set; }
}

/// <summary>How a command ended.</summary>
public static class ShellEnds
{
    public const string Exited = "exited";

    /// <summary>The assistant stopped it, or its turn was stopped.</summary>
    public const string Stopped = "stopped";

    public const string StoppedByThePerson = "stopped-by-person";
    public const string TimedOut = "timed-out";
    public const string TooMuchOutput = "too-much-output";
}

/// <summary>
/// The answer of <c>GET /people/{subject}/conversations/{id}/shell</c>: the commands that run, oldest first, then those of the
/// background that ended while this harness runs.
/// </summary>
public sealed record ShellCommandList
{
    public IReadOnlyList<ShellCommandInfo> Commands { get; set; } = [];
}

/// <summary>What a command printed from a point on: whole lines while it runs, and all there is once it has ended.</summary>
public sealed record ShellOutputPart
{
    public string Text { get; set; } = "";

    /// <summary>How many lines between the point asked for and <see cref="Text"/> are left out, because there were too many.</summary>
    public long Skipped { get; set; }

    /// <summary>Where the next part begins: the <c>after</c> of the next request.</summary>
    public long Next { get; set; }

    /// <summary>Whether it still runs, so there may be more.</summary>
    public bool Running { get; set; }
}

/// <summary><c>shell.updated</c> — on a person's event stream: a command that takes longer than a moment started in a conversation, went to the background or ended.</summary>
public sealed record ShellUpdatedEvent : HarnessFrame
{
    public override string Type => FrameTypes.ShellUpdated;

    public string ConversationId { get; set; } = "";

    /// <summary>The conversation's commands as <c>GET .../shell</c> answers them, and one the assistant waited for once more as it ended.</summary>
    public IReadOnlyList<ShellCommandInfo> Commands { get; set; } = [];
}

/// <summary>The body of <c>PATCH /people/{subject}/conversations/{id}</c>.</summary>
public sealed record ConversationPatch
{
    /// <summary>The name the person gives it; blank gives it back the one it has of its first message.</summary>
    public string? Title { get; set; }
}
