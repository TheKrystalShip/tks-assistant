namespace TheKrystalShip.Agent.Contracts;

/// <summary>
/// The answer to <c>GET /outside</c>: how another company's agent stands that answers in place of the language model, on the account the
/// person has with it.
/// </summary>
public sealed record OutsideStatus
{
    /// <summary>The vendor's id, as the host's settings name it.</summary>
    public string Vendor { get; set; } = "";

    /// <summary>What people call it.</summary>
    public string Name { get; set; } = "";

    /// <summary>One of <see cref="OutsideStates"/>.</summary>
    public string State { get; set; } = OutsideStates.Ready;

    /// <summary>With <see cref="OutsideStates.Spent"/>, when there is something to use again; absent when the vendor does not say.</summary>
    public DateTimeOffset? Until { get; set; }

    /// <summary>The kind of account, in the vendor's words; absent when nobody is signed in or it does not say.</summary>
    public string? Account { get; set; }

    /// <summary>Whose account it is.</summary>
    public string? Email { get; set; }

    /// <summary>What it lets be set, as it says itself and with what holds now: which of its models answers, and what else there is with that one.</summary>
    public IReadOnlyList<OutsideOption> Options { get; set; } = [];

    /// <summary>How much of the account's allowance is used, a window of time each; empty while the vendor does not say.</summary>
    public IReadOnlyList<OutsideUse> Used { get; set; } = [];
}

/// <summary>How the agent of <see cref="OutsideStatus"/> stands.</summary>
public static class OutsideStates
{
    /// <summary>It answers.</summary>
    public const string Ready = "ready";

    /// <summary>Nobody is signed in to it.</summary>
    public const string SignedOut = "signed-out";

    /// <summary>The account has nothing left to use for now.</summary>
    public const string Spent = "spent";

    /// <summary>Its servers are not reached from this computer.</summary>
    public const string Unreachable = "unreachable";

    /// <summary>Its program does not run.</summary>
    public const string Down = "down";

    /// <summary>It runs and opens no conversation: a part of it is too old for another, or it does not take what it is given. The log has its reason.</summary>
    public const string Refused = "refused";
}

/// <summary>One thing that may be set.</summary>
public sealed record OutsideOption
{
    /// <summary>What <c>Harness:Outside:Options</c> names it by.</summary>
    public string Id { get; set; } = "";

    /// <summary>The kind of thing it is, by the Agent Client Protocol: <c>model</c>, <c>thought_level</c> or another word.</summary>
    public string? Category { get; set; }

    /// <summary>What the vendor calls it.</summary>
    public string Name { get; set; } = "";

    /// <summary>What holds: the id of a choice, or <c>true</c> or <c>false</c> for a switch.</summary>
    public string Value { get; set; } = "";

    /// <summary>What there is to choose from; empty for a switch.</summary>
    public IReadOnlyList<OutsideChoice> Choices { get; set; } = [];
}

/// <summary>A choice of an <see cref="OutsideOption"/>.</summary>
public sealed record OutsideChoice
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
}

/// <summary>How much of an allowance is used.</summary>
public sealed record OutsideUse
{
    /// <summary>The window of time the allowance is for, as ISO 8601 writes a duration: <c>PT5H</c>, <c>P7D</c>.</summary>
    public string Window { get; set; } = "";

    /// <summary>How much of it is used, 0 to 100.</summary>
    public double Percent { get; set; }

    /// <summary>When it begins anew.</summary>
    public DateTimeOffset? Until { get; set; }
}
