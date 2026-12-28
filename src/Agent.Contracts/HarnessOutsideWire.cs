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

    /// <summary>The model that answers, by its id.</summary>
    public string Model { get; set; } = "";

    /// <summary>The models the account may use, in the vendor's order; empty when it does not say.</summary>
    public IReadOnlyList<OutsideModel> Models { get; set; } = [];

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
}

/// <summary>A model of the vendor's.</summary>
public sealed record OutsideModel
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
