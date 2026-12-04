namespace TheKrystalShip.Agent.Contracts;

/// <summary>
/// The names an agent's skill may not take: the skills the harness offers every agent beside its own, so adding one
/// never collides with an agent already served. The harness refuses a definition that uses one, and the agent
/// package's build fails on a skill directory named with one.
/// </summary>
public static class ReservedSkillNames
{
    /// <summary>The harness's skill of the assistant's own scheduled jobs and the events it follows.</summary>
    public const string Cron = "cron";

    /// <summary>Every reserved name.</summary>
    public static readonly System.Collections.Generic.IReadOnlyList<string> All = [Cron];

    /// <summary>Whether <paramref name="name"/> is reserved.</summary>
    public static bool Contains(string name)
    {
        foreach (var reserved in All)
            if (string.Equals(reserved, name, System.StringComparison.Ordinal))
                return true;

        return false;
    }
}
