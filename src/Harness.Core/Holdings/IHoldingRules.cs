namespace TheKrystalShip.Harness.Holdings;

/// <summary>What an agent does with what it keeps of people, as its host set it.</summary>
public interface IHoldingRules
{
    /// <summary>Whether a conversation a person deletes is erased. Otherwise it leaves their list and stays for review.</summary>
    bool Erases(string agent);

    /// <summary>The most bytes one person's files may take under the agent; null when there is no limit.</summary>
    long? LimitOf(string agent);
}

/// <summary>A host that set nothing: what is deleted stays for review, and nothing is limited.</summary>
public sealed class NoHoldingRules : IHoldingRules
{
    public bool Erases(string agent) => false;

    public long? LimitOf(string agent) => null;
}
